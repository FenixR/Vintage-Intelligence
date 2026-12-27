using System.Diagnostics;
using System.Globalization;
using Newtonsoft.Json;
using VSModToolkit.Core.DebugBridge;

namespace VSModToolkit.Core.Shared;

public static class CrossProcessFileLock
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(5);

    public static IDisposable Acquire(
        string lockFilePath,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        var fullPath = Path.GetFullPath(lockFilePath);
        var dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var effectiveTimeout = timeout ?? DefaultTimeout;
        var deadline = DateTime.UtcNow + effectiveTimeout;
        var delayMs = 50;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(fullPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (DateTime.UtcNow >= deadline)
                {
                    throw new TimeoutException($"Timed out after {effectiveTimeout.TotalSeconds:F0}s waiting for cross-process lock '{fullPath}'.");
                }
            }

            WaitRetryDelay(delayMs, cancellationToken);
            delayMs = Math.Min(200, delayMs + 25);
        }
    }

    private static void WaitRetryDelay(int delayMs, CancellationToken cancellationToken)
    {
        if (cancellationToken.CanBeCanceled && cancellationToken.WaitHandle.WaitOne(delayMs))
        {
            cancellationToken.ThrowIfCancellationRequested();
        }
        else if (!cancellationToken.CanBeCanceled)
        {
            Thread.Sleep(delayMs);
        }
    }
}

public sealed record ClientLeaseInfo(
    string LeaseId,
    int OwnerPid,
    int? CompanionPid,
    string Kind,
    string Mode,
    string? SessionId,
    string? ModId,
    DateTime AcquiredUtc,
    DateTime ExpiresUtc)
{
    public string Describe()
    {
        var parts = new List<string> { Mode };
        if (!string.IsNullOrWhiteSpace(ModId)) parts.Add($"mod={ModId}");
        if (!string.IsNullOrWhiteSpace(SessionId)) parts.Add($"session={SessionId}");
        if (OwnerPid > 0) parts.Add($"pid={OwnerPid}");
        parts.Add($"expires={ExpiresUtc:HH:mm:ss} UTC");
        return $"{Kind} ({string.Join(", ", parts)})";
    }
}

public sealed class ClientQueueLease : IDisposable
{
    private readonly ClientProfileQueue _queue;
    private bool _disposed;
    private bool _transferred;

    internal ClientQueueLease(
        ClientProfileQueue queue,
        string leaseId,
        double waitedSeconds,
        string? waitedBehindSummary)
    {
        _queue = queue;
        LeaseId = leaseId;
        WaitedSeconds = waitedSeconds;
        WaitedBehindSummary = waitedBehindSummary;
    }

    public string LeaseId { get; }
    public double WaitedSeconds { get; }
    public string? WaitedBehindSummary { get; }

    public string FormatWaitNote() =>
        WaitedSeconds >= 0.05 && !string.IsNullOrWhiteSpace(WaitedBehindSummary)
            ? $" (queued {WaitedSeconds.ToString("F1", CultureInfo.InvariantCulture)}s behind {WaitedBehindSummary})"
            : string.Empty;

    public void TransferOwnership(int newOwnerPid, int? newCompanionPid, DateTime newExpiresUtc)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _queue.UpdateLeaseOwner(LeaseId, newOwnerPid, newCompanionPid, newExpiresUtc);
        _transferred = true;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (!_transferred)
        {
            _queue.ReleaseLease(LeaseId);
        }
    }
}

public sealed class ClientProfileQueue
{
    public const int DefaultQueueWaitSeconds = 600;
    private const string QueueWaitEnvVar = "VSMOD_CLIENT_QUEUE_WAIT_SECONDS";
    private const int PollIntervalMs = 250;
    private const double NotifyRepeatSeconds = 30.0;

    private readonly string _locksDir;
    private readonly string _queueDir;
    private readonly string _activeFile;
    private readonly string _mutexFile;
    private readonly Func<int, bool> _isProcessAlive;
    private readonly Action<string> _notify;
    private readonly Func<DateTime> _utcNow;

    public ClientProfileQueue(
        string locksDirectory,
        Func<int, bool>? isProcessAlive = null,
        Action<string>? notify = null,
        Func<DateTime>? utcNow = null)
    {
        _locksDir = Path.GetFullPath(locksDirectory);
        _queueDir = Path.Combine(_locksDir, "queue");
        _activeFile = Path.Combine(_locksDir, "active.json");
        _mutexFile = Path.Combine(_locksDir, ".queue.lock");
        _isProcessAlive = isProcessAlive ?? SystemDebugProcessLauncher.IsProcessAliveById;
        _notify = notify ?? (msg => Console.Error.WriteLine(msg));
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
    }

    public static TimeSpan ResolveDefaultWaitTimeout()
    {
        var raw = Environment.GetEnvironmentVariable(QueueWaitEnvVar);
        return int.TryParse(raw, out var seconds) && seconds >= 1
            ? TimeSpan.FromSeconds(seconds)
            : TimeSpan.FromSeconds(DefaultQueueWaitSeconds);
    }

    public ClientQueueLease Acquire(
        string kind,
        string mode,
        string? sessionId,
        string? modId,
        TimeSpan leaseDuration,
        TimeSpan? maxWait = null,
        int? ownerPid = null,
        CancellationToken cancellationToken = default) =>
        AcquireAsync(kind, mode, sessionId, modId, leaseDuration, maxWait, ownerPid, cancellationToken)
            .GetAwaiter()
            .GetResult();

    public async Task<ClientQueueLease> AcquireAsync(
        string kind,
        string mode,
        string? sessionId,
        string? modId,
        TimeSpan leaseDuration,
        TimeSpan? maxWait = null,
        int? ownerPid = null,
        CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(_queueDir);

        var pid = ownerPid ?? Environment.ProcessId;
        var effectiveWait = maxWait ?? ResolveDefaultWaitTimeout();
        var leaseId = Guid.NewGuid().ToString("N")[..12];
        var startUtc = _utcNow();
        var ticketPath = Path.Combine(_queueDir, $"{startUtc.Ticks:D19}_{leaseId}.json");
        var ticketInfo = new ClientLeaseInfo(
            leaseId, pid, null, kind, mode, sessionId, modId, startUtc, startUtc + leaseDuration + effectiveWait);

        using (CrossProcessFileLock.Acquire(_mutexFile, TimeSpan.FromSeconds(30), cancellationToken))
        {
            WriteJsonAtomic(ticketPath, ticketInfo);
        }

        string? waitedBehind = null;
        DateTime? lastNotifyUtc = null;
        var sw = Stopwatch.StartNew();

        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (acquired, activeHolder, queuePosition) = TryAcquireTurn(
                    ticketPath, ticketInfo, leaseId, pid, kind, mode, sessionId, modId, leaseDuration, effectiveWait, ref waitedBehind, cancellationToken);

                if (acquired)
                {
                    sw.Stop();
                    return new ClientQueueLease(this, leaseId, sw.Elapsed.TotalSeconds, waitedBehind);
                }

                var currentNow = _utcNow();
                var holderDesc = activeHolder?.Describe() ?? waitedBehind ?? "another client session";
                if (sw.Elapsed >= effectiveWait)
                {
                    throw new TimeoutException(
                        $"Client sandbox profile (sandbox/client-data) is busy with {holderDesc}. " +
                        $"Waited {effectiveWait.TotalSeconds:F0}s in queue at position {queuePosition}. " +
                        $"Do not abandon testing — wait for that session to finish (or stop it) and re-run this tool.");
                }

                lastNotifyUtc = NotifyQueueWaitIfDue(lastNotifyUtc, currentNow, queuePosition, holderDesc);
                await Task.Delay(PollIntervalMs, cancellationToken).ConfigureAwait(false);
            }
        }
        catch
        {
            RemoveTicketSafe(ticketPath);
            throw;
        }
    }

    internal DateTime NotifyQueueWaitIfDue(DateTime? lastNotifyUtc, DateTime nowUtc, int queuePosition, string holderDesc)
    {
        if (lastNotifyUtc.HasValue && (nowUtc - lastNotifyUtc.Value).TotalSeconds < NotifyRepeatSeconds)
        {
            return lastNotifyUtc.Value;
        }

        _notify(
            $"[VSModToolkit] Waiting in client-data queue (position {queuePosition}) — active session: {holderDesc}. " +
            "Do not abort testing; waiting until it finishes.");
        return nowUtc;
    }

    private (bool Acquired, ClientLeaseInfo? ActiveHolder, int QueuePosition) TryAcquireTurn(
        string ticketPath,
        ClientLeaseInfo ticketInfo,
        string leaseId,
        int pid,
        string kind,
        string mode,
        string? sessionId,
        string? modId,
        TimeSpan leaseDuration,
        TimeSpan effectiveWait,
        ref string? waitedBehind,
        CancellationToken cancellationToken)
    {
        using (CrossProcessFileLock.Acquire(_mutexFile, TimeSpan.FromSeconds(30), cancellationToken))
        {
            var now = _utcNow();
            var activeHolder = ReadAndCleanActive(now);
            var liveTickets = ReadAndCleanTickets(now);
            var myIndex = liveTickets.FindIndex(t => string.Equals(t.Info.LeaseId, leaseId, StringComparison.Ordinal));

            if (myIndex < 0)
            {
                WriteJsonAtomic(ticketPath, ticketInfo with { ExpiresUtc = now + leaseDuration + effectiveWait });
                liveTickets = ReadAndCleanTickets(now);
                myIndex = liveTickets.FindIndex(t => string.Equals(t.Info.LeaseId, leaseId, StringComparison.Ordinal));
            }

            var queuePosition = myIndex >= 0 ? myIndex + 1 : 1;
            if (activeHolder is null && myIndex == 0)
            {
                var newLease = new ClientLeaseInfo(
                    leaseId, pid, null, kind, mode, sessionId, modId, now, now + leaseDuration);
                WriteJsonAtomic(_activeFile, newLease);
                FileSystemHelpers.TryDeleteFile(ticketPath);
                return (true, null, queuePosition);
            }

            waitedBehind ??= activeHolder?.Describe() ?? (myIndex > 0 ? liveTickets[0].Info.Describe() : null);
            return (false, activeHolder, queuePosition);
        }
    }

    internal void UpdateLeaseOwner(string leaseId, int newOwnerPid, int? newCompanionPid, DateTime newExpiresUtc)
    {
        using (CrossProcessFileLock.Acquire(_mutexFile, TimeSpan.FromSeconds(30)))
        {
            var current = TryReadJson<ClientLeaseInfo>(_activeFile);
            if (current is null || !string.Equals(current.LeaseId, leaseId, StringComparison.Ordinal))
            {
                return;
            }

            var updated = current with
            {
                OwnerPid = newOwnerPid,
                CompanionPid = newCompanionPid,
                ExpiresUtc = newExpiresUtc
            };
            WriteJsonAtomic(_activeFile, updated);
        }
    }

    internal void ReleaseLease(string leaseId) =>
        ReleaseIfMatches(current => string.Equals(current.LeaseId, leaseId, StringComparison.Ordinal));

    public void ReleaseBySessionId(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return;
        ReleaseIfMatches(current => string.Equals(current.SessionId, sessionId, StringComparison.Ordinal));
    }

    private void ReleaseIfMatches(Func<ClientLeaseInfo, bool> matches)
    {
        try
        {
            using (CrossProcessFileLock.Acquire(_mutexFile, TimeSpan.FromSeconds(15)))
            {
                var current = TryReadJson<ClientLeaseInfo>(_activeFile);
                if (current is not null && matches(current))
                {
                    FileSystemHelpers.TryDeleteFile(_activeFile);
                }
            }
        }
        catch
        {
            // Best-effort release; dead-PID/expiry cleanup protects recovery.
        }
    }

    private ClientLeaseInfo? ReadAndCleanActive(DateTime nowUtc)
    {
        if (!File.Exists(_activeFile)) return null;
        var active = TryReadJson<ClientLeaseInfo>(_activeFile);
        if (active is null || !IsAlive(active, nowUtc))
        {
            FileSystemHelpers.TryDeleteFile(_activeFile);
            return null;
        }
        return active;
    }

    private List<(string Path, ClientLeaseInfo Info)> ReadAndCleanTickets(DateTime nowUtc)
    {
        var live = new List<(string Path, ClientLeaseInfo Info)>();
        if (!Directory.Exists(_queueDir)) return live;

        var files = Directory.EnumerateFiles(_queueDir, "*.json", SearchOption.TopDirectoryOnly)
            .OrderBy(Path.GetFileName, StringComparer.Ordinal)
            .ToList();

        foreach (var file in files)
        {
            var info = TryReadJson<ClientLeaseInfo>(file);
            if (info is null || !IsAlive(info, nowUtc))
            {
                FileSystemHelpers.TryDeleteFile(file);
                continue;
            }
            live.Add((file, info));
        }
        return live;
    }

    private bool IsAlive(ClientLeaseInfo info, DateTime nowUtc)
    {
        if (nowUtc >= info.ExpiresUtc) return false;
        if (info.OwnerPid > 0 && _isProcessAlive(info.OwnerPid)) return true;
        if (info.CompanionPid.HasValue && info.CompanionPid.Value > 0 && _isProcessAlive(info.CompanionPid.Value)) return true;
        return false;
    }

    private void RemoveTicketSafe(string ticketPath)
    {
        try
        {
            using (CrossProcessFileLock.Acquire(_mutexFile, TimeSpan.FromSeconds(10)))
            {
                FileSystemHelpers.TryDeleteFile(ticketPath);
            }
        }
        catch
        {
            FileSystemHelpers.TryDeleteFile(ticketPath);
        }
    }

    private static void WriteJsonAtomic<T>(string path, T value)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonConvert.SerializeObject(value, Formatting.Indented));
        File.Move(tmp, path, overwrite: true);
    }

    private static T? TryReadJson<T>(string path) where T : class
    {
        try
        {
            if (!File.Exists(path)) return null;
            return JsonConvert.DeserializeObject<T>(File.ReadAllText(path));
        }
        catch
        {
            return null;
        }
    }
}
