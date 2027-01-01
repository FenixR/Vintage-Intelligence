using VSModToolkit.Core.InstallRegistry;
using VSModToolkit.Core.Shared;

namespace VSModToolkit.Tests;

public sealed class CrossProcessGuardsTests : IDisposable
{
    private readonly string _tempDir;

    public CrossProcessGuardsTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"vsmod_guards_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch { }
    }

    [Fact]
    public void CrossProcessFileLock_SerializesConcurrentAccess_AndTimesOutWhenHeld()
    {
        var lockPath = Path.Combine(_tempDir, "build.lock");
        using var held = CrossProcessFileLock.Acquire(lockPath, TimeSpan.FromSeconds(5));

        var ex = Assert.Throws<TimeoutException>(() =>
            CrossProcessFileLock.Acquire(lockPath, TimeSpan.FromMilliseconds(150)));
        Assert.Contains("Timed out", ex.Message);
    }

    [Fact]
    public async Task ClientProfileQueue_QueuesSecondCaller_NotifiesWaiter_AndReportsWaitNote()
    {
        var locksDir = Path.Combine(_tempDir, "client-locks");
        var notices = new List<string>();
        var queue = new ClientProfileQueue(locksDir, isProcessAlive: _ => true, notify: notices.Add);

        var lease1 = await queue.AcquireAsync("debug-session", "client", "dbg_1", "mymod", TimeSpan.FromMinutes(2), ownerPid: 100);
        Assert.Equal(string.Empty, lease1.FormatWaitNote());

        var waiterTask = queue.AcquireAsync("smoke-test", "client", "run_2", "othermod", TimeSpan.FromMinutes(2), TimeSpan.FromSeconds(10), ownerPid: 200);
        await Task.Delay(350);

        Assert.False(waiterTask.IsCompleted);
        Assert.Contains(notices, n => n.Contains("position 1") && n.Contains("dbg_1") && n.Contains("Do not abort testing"));

        lease1.Dispose();
        using var lease2 = await waiterTask;

        Assert.Contains("queued", lease2.FormatWaitNote());
        Assert.Contains("dbg_1", lease2.FormatWaitNote());
    }

    [Fact]
    public async Task ClientProfileQueue_AutoRecoversFromDeadPid_AndExpiredLease()
    {
        var locksDir = Path.Combine(_tempDir, "client-locks");
        var deadAlive = true;
        var queue = new ClientProfileQueue(locksDir, isProcessAlive: pid => pid == 100 ? deadAlive : true);

        using (var first = await queue.AcquireAsync("debug-session", "client", "dbg_dead", "m1", TimeSpan.FromMinutes(5), ownerPid: 100))
        {
            deadAlive = false;

            using var second = await queue.AcquireAsync("smoke-test", "client", "run_next", "m2", TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(2), ownerPid: 200);
            Assert.Equal(string.Empty, second.FormatWaitNote());
        }

        var now = DateTime.UtcNow;
        var expQueue = new ClientProfileQueue(locksDir, isProcessAlive: _ => true, utcNow: () => now);
        using var third = await expQueue.AcquireAsync("export", "client", "exp_1", null, TimeSpan.FromSeconds(10), ownerPid: 300);
        now = now.AddSeconds(20);

        using var fourth = await expQueue.AcquireAsync("smoke-test", "client", "run_after_exp", null, TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(2), ownerPid: 400);
        Assert.Equal(string.Empty, fourth.FormatWaitNote());
    }

    [Fact]
    public async Task ClientProfileQueue_TransferOwnership_KeepsLeaseHeldUntilReleaseBySessionId()
    {
        var locksDir = Path.Combine(_tempDir, "client-locks");
        var queue = new ClientProfileQueue(locksDir, isProcessAlive: _ => true);

        var lease = await queue.AcquireAsync("debug-session", "multiplayer", "dbg_mp", "mpmod", TimeSpan.FromMinutes(5), ownerPid: 10);
        lease.TransferOwnership(newOwnerPid: 999, newCompanionPid: 1000, DateTime.UtcNow.AddMinutes(5));
        lease.Dispose();

        var ex = await Assert.ThrowsAsync<TimeoutException>(() =>
            queue.AcquireAsync("smoke-test", "client", "run_blocked", null, TimeSpan.FromMinutes(1), TimeSpan.FromMilliseconds(350), ownerPid: 20));
        Assert.Contains("dbg_mp", ex.Message);
        Assert.Contains("pid=999", ex.Message);
        Assert.Contains("Do not abandon testing", ex.Message);

        queue.ReleaseBySessionId("dbg_mp");

        using var acquired = await queue.AcquireAsync("smoke-test", "client", "run_free", null, TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(2), ownerPid: 20);
        Assert.Equal(string.Empty, acquired.FormatWaitNote());
    }

    [Fact]
    public void StorageHygiene_ProtectsClientLocksDirectory()
    {
        var paths = new ToolkitPaths(_tempDir);
        Directory.CreateDirectory(paths.SandboxClientLocksDirectory);
        var activeFile = Path.Combine(paths.SandboxClientLocksDirectory, "active.json");
        File.WriteAllText(activeFile, "{}");

        var dummyRun = Path.Combine(paths.SandboxRunsDirectory, "old_run");
        Directory.CreateDirectory(dummyRun);
        File.WriteAllBytes(Path.Combine(dummyRun, "blob.bin"), new byte[1024]);

        var hygiene = new StorageHygieneService(paths);
        hygiene.PruneIfNeeded(maxBytesOverride: 100);

        Assert.True(File.Exists(activeFile));
        Assert.False(Directory.Exists(dummyRun));
    }

    [Fact]
    public void ResolveDefaultWaitTimeout_ValidatesEnvVar()
    {
        var orig = Environment.GetEnvironmentVariable("VSMOD_CLIENT_QUEUE_WAIT_SECONDS");
        try
        {
            Environment.SetEnvironmentVariable("VSMOD_CLIENT_QUEUE_WAIT_SECONDS", "1");
            Assert.Equal(TimeSpan.FromSeconds(1), ClientProfileQueue.ResolveDefaultWaitTimeout());

            Environment.SetEnvironmentVariable("VSMOD_CLIENT_QUEUE_WAIT_SECONDS", "0");
            Assert.Equal(TimeSpan.FromSeconds(ClientProfileQueue.DefaultQueueWaitSeconds), ClientProfileQueue.ResolveDefaultWaitTimeout());

            Environment.SetEnvironmentVariable("VSMOD_CLIENT_QUEUE_WAIT_SECONDS", "abc");
            Assert.Equal(TimeSpan.FromSeconds(ClientProfileQueue.DefaultQueueWaitSeconds), ClientProfileQueue.ResolveDefaultWaitTimeout());
        }
        finally
        {
            Environment.SetEnvironmentVariable("VSMOD_CLIENT_QUEUE_WAIT_SECONDS", orig);
        }
    }

    [Fact]
    public void ClientLeaseInfo_Describe_And_FormatWaitNote_Boundaries()
    {
        var now = new DateTime(2026, 12, 27, 12, 0, 0, DateTimeKind.Utc);
        var noPid = new ClientLeaseInfo("l1", 0, null, "smoke-test", "client", null, null, now, now.AddMinutes(1));
        Assert.DoesNotContain("pid=", noPid.Describe());

        var pidOne = noPid with { OwnerPid = 1 };
        Assert.Contains("pid=1", pidOne.Describe());

        var dummyQueue = new ClientProfileQueue(Path.Combine(_tempDir, "q_note"));
        Assert.Equal(string.Empty, new ClientQueueLease(dummyQueue, "a", 0.04, "holder").FormatWaitNote());
        Assert.Contains("queued 0.1s behind holder", new ClientQueueLease(dummyQueue, "a", 0.05, "holder").FormatWaitNote());
        Assert.Equal(string.Empty, new ClientQueueLease(dummyQueue, "a", 1.0, "").FormatWaitNote());
    }

    [Fact]
    public async Task ClientProfileQueue_CompanionPid_And_MismatchedOwnerRelease()
    {
        var locksDir = Path.Combine(_tempDir, "client-locks-mp");
        var now = DateTime.UtcNow;
        var queue = new ClientProfileQueue(
            locksDir,
            isProcessAlive: pid => pid == 2001,
            utcNow: () => now);

        var lease = await queue.AcquireAsync("debug-session", "multiplayer", "dbg_keep", null, TimeSpan.FromSeconds(30), ownerPid: 2001);
        lease.TransferOwnership(newOwnerPid: 2000, newCompanionPid: 2001, now.AddSeconds(30));
        lease.Dispose();

        // Calling ReleaseBySessionId with another session ID must not evict dbg_keep.
        queue.ReleaseBySessionId("dbg_other");
        // Calling UpdateLeaseOwner with another lease ID must not overwrite dbg_keep.
        queue.UpdateLeaseOwner("other_lease", 1, null, now.AddMinutes(5));

        var ex = await Assert.ThrowsAsync<TimeoutException>(() =>
            queue.AcquireAsync("smoke-test", "client", "run_blocked", null, TimeSpan.FromMinutes(1), TimeSpan.FromMilliseconds(350), ownerPid: 2001));
        Assert.Contains("dbg_keep", ex.Message);

        // Exact expiry boundary frees the lease.
        now = now.AddSeconds(30);
        using var after = await queue.AcquireAsync("smoke-test", "client", "run_ok", null, TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(2), ownerPid: 2001);
        Assert.Equal(string.Empty, after.FormatWaitNote());
    }

    [Fact]
    public void CrossProcessFileLock_RespectsCancellation_WhileWaiting()
    {
        var lockPath = Path.Combine(_tempDir, "cancel.lock");
        using var held = CrossProcessFileLock.Acquire(lockPath, TimeSpan.FromSeconds(5));
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(80));

        Assert.ThrowsAny<OperationCanceledException>(() =>
            CrossProcessFileLock.Acquire(lockPath, TimeSpan.FromSeconds(5), cts.Token));
    }

    [Fact]
    public async Task ClientQueueLease_Dispose_BlocksSubsequentTransfer()
    {
        var locksDir = Path.Combine(_tempDir, "client-locks-disp");
        var queue = new ClientProfileQueue(locksDir, isProcessAlive: _ => true);
        var lease = await queue.AcquireAsync("smoke-test", "client", "run_d", null, TimeSpan.FromMinutes(1), ownerPid: 100);
        lease.Dispose();

        Assert.Throws<ObjectDisposedException>(() =>
            lease.TransferOwnership(200, null, DateTime.UtcNow.AddMinutes(2)));
    }

    [Fact]
    public async Task ClientProfileQueue_CleansCorruptTicket_AndRespectsEarlierTicketOrder()
    {
        var locksDir = Path.Combine(_tempDir, "client-locks-fifo");
        var queueDir = Path.Combine(locksDir, "queue");
        Directory.CreateDirectory(queueDir);

        // Corrupt ticket must be deleted without crashing.
        var corruptTicket = Path.Combine(queueDir, "0000000000000000001_bad.json");
        File.WriteAllText(corruptTicket, "{not valid json");

        // Earlier valid ticket ahead of us with no active.json yet.
        var now = DateTime.UtcNow;
        var earlierTicket = Path.Combine(queueDir, "0000000000000000002_first.json");
        var earlierJson = Newtonsoft.Json.JsonConvert.SerializeObject(
            new ClientLeaseInfo("first", 500, null, "export", "client", "exp_first", "modA", now, now.AddMinutes(2)));
        File.WriteAllText(earlierTicket, earlierJson);

        var notices = new List<string>();
        var queue = new ClientProfileQueue(locksDir, isProcessAlive: _ => true, notify: notices.Add);

        var waiter = queue.AcquireAsync("smoke-test", "client", "run_second", null, TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(2), ownerPid: 501);
        await Task.Delay(350);

        Assert.False(File.Exists(corruptTicket));
        Assert.False(waiter.IsCompleted);
        Assert.Contains(notices, n => n.Contains("position 2") && n.Contains("exp_first"));

        // Clear earlier ticket under the queue lock so waiter polls cannot race File.Delete on Windows.
        using (CrossProcessFileLock.Acquire(Path.Combine(locksDir, ".queue.lock"), TimeSpan.FromSeconds(5)))
        {
            File.Delete(earlierTicket);
        }
        using var acquired = await waiter;
        Assert.Contains("exp_first", acquired.FormatWaitNote());
    }

    [Fact]
    public async Task ClientProfileQueue_IsAlive_IgnoresNonPositivePids_EvenWhenCallbackReturnsTrue()
    {
        var locksDir = Path.Combine(_tempDir, "client-locks-pid0");
        var queue = new ClientProfileQueue(locksDir, isProcessAlive: _ => true);

        // Write active.json with OwnerPid=0 and CompanionPid=0; must be treated as dead.
        Directory.CreateDirectory(locksDir);
        var now = DateTime.UtcNow;
        var deadActive = new ClientLeaseInfo("zero", 0, 0, "debug-session", "client", "dbg_zero", null, now, now.AddMinutes(5));
        File.WriteAllText(Path.Combine(locksDir, "active.json"), Newtonsoft.Json.JsonConvert.SerializeObject(deadActive));

        using var acquired = await queue.AcquireAsync("smoke-test", "client", "run_after_zero", null, TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(2), ownerPid: 1);
        Assert.Equal(string.Empty, acquired.FormatWaitNote());

        // CompanionPid=1 must keep the lease alive even when OwnerPid=0.
        var compActive = new ClientLeaseInfo("comp1", 0, 1, "debug-session", "multiplayer", "dbg_comp1", null, now, now.AddMinutes(5));
        File.WriteAllText(Path.Combine(locksDir, "active.json"), Newtonsoft.Json.JsonConvert.SerializeObject(compActive));
        var ex = await Assert.ThrowsAsync<TimeoutException>(() =>
            queue.AcquireAsync("smoke-test", "client", "run_blocked_comp1", null, TimeSpan.FromMinutes(1), TimeSpan.FromMilliseconds(350), ownerPid: 2));
        Assert.Contains("dbg_comp1", ex.Message);
    }

    [Fact]
    public void ClientProfileQueue_NotifyQueueWaitIfDue_RespectsExactRepeatBoundary()
    {
        var notices = new List<string>();
        var queue = new ClientProfileQueue(Path.Combine(_tempDir, "client-locks-notify"), notify: notices.Add);
        var t0 = new DateTime(2026, 12, 27, 12, 0, 0, DateTimeKind.Utc);

        var last = queue.NotifyQueueWaitIfDue(null, t0, 1, "holder");
        Assert.Equal(t0, last);
        Assert.Single(notices);

        // At 29s: suppressed.
        Assert.Equal(t0, queue.NotifyQueueWaitIfDue(last, t0.AddSeconds(29), 1, "holder"));
        Assert.Single(notices);

        // At exact 30s boundary: notifies again.
        var t30 = t0.AddSeconds(30);
        Assert.Equal(t30, queue.NotifyQueueWaitIfDue(last, t30, 1, "holder"));
        Assert.Equal(2, notices.Count);
    }
}
