using System.Diagnostics;
using System.Text;

namespace VSModToolkit.Core.Smoke;

public sealed class SystemSmokeProcessRunner : ISmokeProcessRunner
{
    private const int MaxCapturedChars = 262_144;

    public SmokeProcessResult Run(SmokeProcessSpec spec, Func<SmokeMonitorContext, SmokeSignal> monitor)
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

        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to start process '{spec.FileName}'.");

        var stdoutSb = new StringBuilder();
        var stderrSb = new StringBuilder();
        var sync = new object();
        string? latestLine = null;
        var lineSignal = new SemaphoreSlim(0);
        int signalDisposed = 0;

        var stdoutTask = Task.Run(async () =>
        {
            try
            {
                string? line;
                while ((line = await proc.StandardOutput.ReadLineAsync().ConfigureAwait(false)) is not null)
                {
                    lock (sync)
                    {
                        if (stdoutSb.Length < MaxCapturedChars)
                        {
                            stdoutSb.AppendLine(line);
                        }
                        latestLine = line;
                    }
                    if (Volatile.Read(ref signalDisposed) == 0 && lineSignal.CurrentCount == 0)
                    {
                        try { lineSignal.Release(); } catch (ObjectDisposedException) { }
                    }
                }
            }
            catch { }
        });

        var stderrTask = Task.Run(async () =>
        {
            try
            {
                string? line;
                while ((line = await proc.StandardError.ReadLineAsync().ConfigureAwait(false)) is not null)
                {
                    lock (sync)
                    {
                        if (stderrSb.Length < MaxCapturedChars)
                        {
                            stderrSb.AppendLine(line);
                        }
                    }
                }
            }
            catch { }
        });

        var timeoutDeadline = DateTime.UtcNow.AddSeconds(Math.Clamp(spec.TimeoutSeconds, 10, 600));
        DateTime? gracefulDeadline = null;
        bool stopSent = false;
        bool terminatingClient = false;
        bool timedOut = false;
        var primaryLogPath = Path.Combine(spec.LogDirectory, spec.PrimaryLogFileName);
        long logOffset = 0;
        var lastLogPollUtc = DateTime.MinValue;

        try
        {
            while (!proc.HasExited)
            {
                lineSignal.Wait(250);
                if (proc.HasExited)
                {
                    break;
                }

                if (!stopSent)
                {
                    string? currentLine;
                    lock (sync)
                    {
                        currentLine = latestLine;
                        latestLine = null;
                    }

                    string logChunk = "";
                    var pollNow = DateTime.UtcNow;
                    if ((pollNow - lastLogPollUtc).TotalMilliseconds >= 150)
                    {
                        lastLogPollUtc = pollNow;
                        logChunk = ReadIncrementalLogChunkSafe(primaryLogPath, ref logOffset);
                    }

                    var signal = monitor(new SmokeMonitorContext(
                        currentLine,
                        logChunk,
                        spec.IsHeadlessServer ? line => TrySendAtomicStdinLine(proc, line) : null));

                    if (signal == SmokeSignal.SendServerStop)
                    {
                        stopSent = true;
                        Thread.Sleep(250);
                        TrySendAtomicServerStop(proc);
                        gracefulDeadline = DateTime.UtcNow.AddSeconds(Math.Clamp(spec.GracefulShutdownSeconds, 5, 60));
                    }
                    else if (signal == SmokeSignal.TerminateClientWindow)
                    {
                        stopSent = true;
                        terminatingClient = true;
                        Thread.Sleep(500);
                        TryCloseMainWindow(proc);
                        gracefulDeadline = DateTime.UtcNow.AddSeconds(Math.Clamp(Math.Min(5, spec.GracefulShutdownSeconds), 2, 15));
                    }
                }
                else if (terminatingClient)
                {
                    TryCloseMainWindow(proc);
                }

                var now = DateTime.UtcNow;
                if (gracefulDeadline.HasValue)
                {
                    if (now >= gracefulDeadline.Value)
                    {
                        TryKillTree(proc);
                        break;
                    }
                }
                else if (now >= timeoutDeadline)
                {
                    timedOut = true;
                    if (spec.GracefulStopOnTimeout && !stopSent)
                    {
                        stopSent = true;
                        if (spec.IsHeadlessServer)
                        {
                            TrySendAtomicServerStop(proc);
                            gracefulDeadline = DateTime.UtcNow.AddSeconds(Math.Clamp(spec.GracefulShutdownSeconds, 5, 60));
                        }
                        else
                        {
                            terminatingClient = true;
                            TryCloseMainWindow(proc);
                            gracefulDeadline = DateTime.UtcNow.AddSeconds(Math.Clamp(Math.Min(5, spec.GracefulShutdownSeconds), 2, 15));
                        }
                    }
                    else
                    {
                        TryKillTree(proc);
                        break;
                    }
                }
            }

            try
            {
                proc.WaitForExit(3000);
            }
            catch { }
        }
        finally
        {
            if (!proc.HasExited)
            {
                TryKillTree(proc);
            }

            bool readersFinished = false;
            try
            {
                readersFinished = Task.WhenAll(stdoutTask, stderrTask).Wait(2000);
            }
            catch { }

            Interlocked.Exchange(ref signalDisposed, 1);
            if (readersFinished)
            {
                lineSignal.Dispose();
            }
        }

        int? exitCode = null;
        try
        {
            if (proc.HasExited)
            {
                exitCode = proc.ExitCode;
            }
        }
        catch { }

        lock (sync)
        {
            return new SmokeProcessResult(exitCode, timedOut, stopSent, stdoutSb.ToString(), stderrSb.ToString());
        }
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

    private static void TryCloseMainWindow(Process proc)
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
