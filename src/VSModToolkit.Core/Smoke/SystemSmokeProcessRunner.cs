using System.Diagnostics;
using System.Text;

namespace VSModToolkit.Core.Smoke;

public sealed class SystemSmokeProcessRunner : ISmokeProcessRunner
{
    private const int MaxCapturedChars = 262_144;

    public SmokeProcessResult Run(SmokeProcessSpec spec, Func<SmokeMonitorContext, SmokeSignal> monitor)
    {
        using var proc = StartProcess(spec);

        var stdoutSb = new StringBuilder();
        var stderrSb = new StringBuilder();
        var sync = new object();
        string? latestLine = null;
        var lineSignal = new SemaphoreSlim(0);
        int signalDisposed = 0;

        var stdoutTask = StartStreamReader(proc.StandardOutput, stdoutSb, sync, line =>
        {
            latestLine = line;
            if (Volatile.Read(ref signalDisposed) == 0 && lineSignal.CurrentCount == 0)
            {
                try { lineSignal.Release(); } catch (ObjectDisposedException) { }
            }
        });
        var stderrTask = StartStreamReader(proc.StandardError, stderrSb, sync, null);

        var state = new RunLoopState(
            DateTime.UtcNow.AddSeconds(Math.Clamp(spec.TimeoutSeconds, 10, 600)),
            Path.Combine(spec.LogDirectory, spec.PrimaryLogFileName));

        try
        {
            while (!proc.HasExited)
            {
                lineSignal.Wait(250);
                if (proc.HasExited) break;

                if (ShouldStopLoop(proc, spec, monitor, sync, ref latestLine, state)) break;
            }

            try { proc.WaitForExit(3000); } catch { }
        }
        finally
        {
            CleanupProcess(proc, stdoutTask, stderrTask, lineSignal, ref signalDisposed);
        }

        lock (sync)
        {
            return new SmokeProcessResult(TryGetExitCode(proc), state.TimedOut, state.StopSent, stdoutSb.ToString(), stderrSb.ToString());
        }
    }

    private static bool ShouldStopLoop(
        Process proc,
        SmokeProcessSpec spec,
        Func<SmokeMonitorContext, SmokeSignal> monitor,
        object sync,
        ref string? latestLine,
        RunLoopState state)
    {
        if (!state.StopSent)
            PollAndHandleMonitor(proc, spec, monitor, sync, ref latestLine, state);
        else if (state.TerminatingClient)
            TryCloseMainWindow(proc);
        return ShouldBreakForDeadline(proc, spec, state);
    }

    private sealed class RunLoopState(DateTime timeoutDeadline, string primaryLogPath)
    {
        public DateTime TimeoutDeadline { get; } = timeoutDeadline;
        public string PrimaryLogPath { get; } = primaryLogPath;
        public DateTime? GracefulDeadline { get; set; }
        public bool StopSent { get; set; }
        public bool TerminatingClient { get; set; }
        public bool TimedOut { get; set; }
        public long LogOffset;
        public DateTime LastLogPollUtc { get; set; } = DateTime.MinValue;
    }

    private static Process StartProcess(SmokeProcessSpec spec)
    {
        var psi = new ProcessStartInfo
        {
            FileName = spec.FileName,
            WorkingDirectory = spec.WorkingDirectory,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = spec.IsHeadlessServer
        };

        foreach (var arg in spec.Arguments)
        {
            psi.ArgumentList.Add(arg);
        }

        return Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to start process '{spec.FileName}'.");
    }

    private static Task StartStreamReader(StreamReader reader, StringBuilder buffer, object sync, Action<string>? onLine) =>
        Task.Run(async () =>
        {
            try
            {
                string? line;
                while ((line = await reader.ReadLineAsync().ConfigureAwait(false)) is not null)
                {
                    lock (sync)
                    {
                        if (buffer.Length < MaxCapturedChars)
                        {
                            buffer.AppendLine(line);
                        }
                        onLine?.Invoke(line);
                    }
                }
            }
            catch { }
        });

    private static void PollAndHandleMonitor(
        Process proc,
        SmokeProcessSpec spec,
        Func<SmokeMonitorContext, SmokeSignal> monitor,
        object sync,
        ref string? latestLine,
        RunLoopState state)
    {
        string? currentLine;
        lock (sync)
        {
            currentLine = latestLine;
            latestLine = null;
        }

        string logChunk = "";
        var pollNow = DateTime.UtcNow;
        if ((pollNow - state.LastLogPollUtc).TotalMilliseconds >= 150)
        {
            state.LastLogPollUtc = pollNow;
            logChunk = ReadIncrementalLogChunkSafe(state.PrimaryLogPath, ref state.LogOffset);
        }

        var signal = monitor(new SmokeMonitorContext(
            currentLine,
            logChunk,
            spec.IsHeadlessServer ? line => TrySendAtomicStdinLine(proc, line) : null));

        ApplyMonitorSignal(proc, spec, signal, state);
    }

    private static void ApplyMonitorSignal(Process proc, SmokeProcessSpec spec, SmokeSignal signal, RunLoopState state)
    {
        if (signal == SmokeSignal.SendServerStop)
        {
            state.StopSent = true;
            Thread.Sleep(250);
            TrySendAtomicServerStop(proc);
            state.GracefulDeadline = DateTime.UtcNow.AddSeconds(Math.Clamp(spec.GracefulShutdownSeconds, 5, 60));
        }
        else if (signal == SmokeSignal.TerminateClientWindow)
        {
            state.StopSent = true;
            state.TerminatingClient = true;
            Thread.Sleep(500);
            TryCloseMainWindow(proc);
            state.GracefulDeadline = DateTime.UtcNow.AddSeconds(Math.Clamp(Math.Min(5, spec.GracefulShutdownSeconds), 2, 15));
        }
    }

    private static bool ShouldBreakForDeadline(Process proc, SmokeProcessSpec spec, RunLoopState state)
    {
        var now = DateTime.UtcNow;
        if (state.GracefulDeadline.HasValue)
        {
            if (now >= state.GracefulDeadline.Value)
            {
                TryKillTree(proc);
                return true;
            }
            return false;
        }

        if (now < state.TimeoutDeadline) return false;

        state.TimedOut = true;
        if (spec.GracefulStopOnTimeout && !state.StopSent)
        {
            InitiateGracefulTimeoutStop(proc, spec, state);
            return false;
        }

        TryKillTree(proc);
        return true;
    }

    private static void InitiateGracefulTimeoutStop(Process proc, SmokeProcessSpec spec, RunLoopState state)
    {
        state.StopSent = true;
        if (spec.IsHeadlessServer)
        {
            TrySendAtomicServerStop(proc);
            state.GracefulDeadline = DateTime.UtcNow.AddSeconds(Math.Clamp(spec.GracefulShutdownSeconds, 5, 60));
            return;
        }

        state.TerminatingClient = true;
        TryCloseMainWindow(proc);
        state.GracefulDeadline = DateTime.UtcNow.AddSeconds(Math.Clamp(Math.Min(5, spec.GracefulShutdownSeconds), 2, 15));
    }

    private static void CleanupProcess(Process proc, Task stdoutTask, Task stderrTask, SemaphoreSlim lineSignal, ref int signalDisposed)
    {
        if (!proc.HasExited)
        {
            TryKillTree(proc);
        }

        bool readersFinished = false;
        try { readersFinished = Task.WhenAll(stdoutTask, stderrTask).Wait(2000); } catch { }

        Interlocked.Exchange(ref signalDisposed, 1);
        if (readersFinished)
        {
            lineSignal.Dispose();
        }
    }

    private static int? TryGetExitCode(Process proc)
    {
        try { return proc.HasExited ? proc.ExitCode : null; }
        catch { return null; }
    }

    private static void TrySendAtomicServerStop(Process proc) =>
        TrySendAtomicStdinLine(proc, "/stop");

    internal static bool TrySendAtomicStdinLine(Process proc, string line)
    {
        try
        {
            var sanitized = line.Replace("\r", "", StringComparison.Ordinal).Replace("\n", "", StringComparison.Ordinal);
            if (string.IsNullOrWhiteSpace(sanitized) || proc.HasExited)
            {
                return false;
            }
            // VS ServerConsole.readAsync() breaks if a single read chunk does not end with Environment.NewLine.
            var bytes = Encoding.UTF8.GetBytes(sanitized + Environment.NewLine);
            proc.StandardInput.BaseStream.Write(bytes, 0, bytes.Length);
            proc.StandardInput.BaseStream.Flush();
            return true;
        }
        catch
        {
            return false;
        }
    }

    internal static void TryCloseMainWindow(Process proc)
    {
        try
        {
            proc.Refresh();
            if (!proc.HasExited && proc.MainWindowHandle != IntPtr.Zero)
            {
                proc.CloseMainWindow();
            }
        }
        catch { }
    }

    private static void TryKillTree(Process proc)
    {
        try
        {
            if (!proc.HasExited)
            {
                proc.Kill(entireProcessTree: true);
            }
        }
        catch { }
    }

    internal static string ReadIncrementalLogChunkSafe(string path, ref long offset)
    {
        if (!File.Exists(path))
        {
            return "";
        }

        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (fs.Length < offset)
            {
                offset = 0;
            }
            if (fs.Length == offset)
            {
                return "";
            }

            fs.Seek(offset, SeekOrigin.Begin);
            using var sr = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
            var chunk = sr.ReadToEnd();
            offset = fs.Position;
            return chunk;
        }
        catch
        {
            return "";
        }
    }
}
