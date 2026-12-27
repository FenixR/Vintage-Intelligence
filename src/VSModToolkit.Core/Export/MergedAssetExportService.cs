using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VSModToolkit.Core.InstallRegistry;
using VSModToolkit.Core.Patches;
using VSModToolkit.Core.Smoke;

using VSModToolkit.Core.Shared;

namespace VSModToolkit.Core.Export;

public sealed record MergedAssetExportRequest(
    string? ModPath = null,
    string? Version = null,
    string Mode = "server",
    string WorldKey = "default",
    string? OutputDir = null,
    bool IncludeUntouchedVanilla = false,
    bool IncludeInstalledModpack = false,
    IReadOnlyList<string>? ExtraModPaths = null,
    IReadOnlyList<string>? EnabledModIds = null,
    string? WorldConfigJson = null,
    int TimeoutSeconds = 180,
    string? CompareDir = null);

public sealed record MergedAssetExportReport(
    bool IsSuccess,
    string Mode,
    string TargetVersion,
    string WorldKey,
    string OutputDirectory,
    int JsonAssetsWritten,
    int BlocksCount,
    int ItemsCount,
    int EntitiesCount,
    int RecipesCount,
    bool IncludesRuntimeCSharpMutations,
    double DurationSeconds,
    string SummaryMessage);

public sealed class MergedAssetExportService(
    InstallRegistryService _registry,
    JsonPatchSimulatorService _simulator,
    StorageHygieneService _hygiene)
{
    public const string ManifestFileName = "_manifest.json";
    private const string DumperStatusFileName = "_dumper_status.json";

    public MergedAssetExportReport ExportMergedAssets(MergedAssetExportRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var sw = Stopwatch.StartNew();

        var mode = (request.Mode ?? "server").Trim().ToLowerInvariant();
        if (mode is not ("static" or "server" or "client" or "diff"))
        {
            throw new InvalidOperationException($"Invalid export mode '{request.Mode}'. Expected 'server', 'client', 'static', or 'diff'.");
        }

        if (mode == "diff")
        {
            return DiffExports(request, sw);
        }

        var profile = _registry.ResolveInstall(request.Version);
        var worldKey = SanitizeWorldKey(request.WorldKey);
        var outputDir = ResolveAndValidateOutputDirectory(request.OutputDir, worldKey, profile);

        ResetOutputDirectory(outputDir);

        return mode == "static"
            ? ExportStatic(request, profile, worldKey, outputDir, sw)
            : ExportRuntime(request, profile, mode, worldKey, outputDir, sw);
    }

    private MergedAssetExportReport ExportStatic(
        MergedAssetExportRequest request,
        VsInstallProfile profile,
        string worldKey,
        string outputDir,
        Stopwatch sw)
    {
        if (string.IsNullOrWhiteSpace(request.ModPath))
        {
            throw new InvalidOperationException("modPath is required when mode='static'.");
        }

        var run = _simulator.SimulatePatchesInternal(
            request.ModPath,
            request.Version,
            side: "Universal",
            includeInstalledModpack: request.IncludeInstalledModpack,
            extraModPaths: request.ExtraModPaths,
            enabledModIds: request.EnabledModIds,
            worldConfigJson: request.WorldConfigJson);

        var assetsRoot = Path.Combine(outputDir, "assets");
        Directory.CreateDirectory(assetsRoot);
        var utf8NoBom = new UTF8Encoding(false);
        var writtenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int written = 0;

        // 1. Write patched docs (post-patch LiveDocs)
        foreach (var (assetKey, doc) in run.LiveDocs)
        {
            WriteAssetFile(assetsRoot, assetKey, doc.ToString(Formatting.Indented), utf8NoBom);
            writtenKeys.Add(assetKey);
            written++;
        }

        // 2. Write mod-added / overridden JSON assets that were not patched further
        foreach (var (assetKey, rawJson) in run.OverlayJsonAssets)
        {
            if (writtenKeys.Contains(assetKey)) continue;
            WriteAssetFile(assetsRoot, assetKey, rawJson, utf8NoBom);
            writtenKeys.Add(assetKey);
            written++;
        }

        // 3. Optionally dump untouched vanilla JSON assets from disk
        if (request.IncludeUntouchedVanilla)
        {
            written += CopyUntouchedVanillaAssets(profile, assetsRoot, writtenKeys);
        }

        sw.Stop();
        var manifest = new
        {
            tool = "vs_export_merged_assets",
            mode = "static",
            includesRuntimeCSharpMutations = false,
            targetVersion = profile.VersionId,
            targetFramework = profile.Tfm,
            worldKey,
            includeUntouchedVanilla = request.IncludeUntouchedVanilla,
            loadOrder = run.Report.LoadOrder,
            appliedPatches = run.Report.AppliedCount,
            skippedPatches = run.Report.SkippedCount,
            notFoundPatches = run.Report.NotFoundCount,
            errorPatches = run.Report.ErrorCount,
            jsonAssetsWritten = written,
            modifiedByMods = run.ModifiedByMods,
            timestampUtc = DateTimeOffset.UtcNow.ToString("O")
        };
        File.WriteAllText(Path.Combine(outputDir, ManifestFileName), JsonConvert.SerializeObject(manifest, Formatting.Indented), utf8NoBom);

        return new MergedAssetExportReport(
            IsSuccess: run.Report.ErrorCount == 0,
            Mode: "static",
            TargetVersion: profile.VersionId,
            WorldKey: worldKey,
            OutputDirectory: outputDir,
            JsonAssetsWritten: written,
            BlocksCount: 0,
            ItemsCount: 0,
            EntitiesCount: 0,
            RecipesCount: 0,
            IncludesRuntimeCSharpMutations: false,
            DurationSeconds: Math.Round(sw.Elapsed.TotalSeconds, 2),
            SummaryMessage: $"Exported {written} static merged JSON assets (JSON patches only; no C# AssetsLoaded/AssetsFinalize) to '{outputDir}'.");
    }

    private static readonly string[] RegistrySnapshotFiles =
        ["blocks.json", "items.json", "entities.json", "grid-recipes.json"];

    private static MergedAssetExportReport DiffExports(MergedAssetExportRequest request, Stopwatch sw)
    {
        if (string.IsNullOrWhiteSpace(request.OutputDir) || string.IsNullOrWhiteSpace(request.CompareDir))
        {
            throw new InvalidOperationException("Both outputDir and compareDir are required when mode='diff'.");
        }

        var leftDir = Path.GetFullPath(request.OutputDir.Trim());
        var rightDir = Path.GetFullPath(request.CompareDir.Trim());
        if (!Directory.Exists(leftDir))
        {
            throw new InvalidOperationException($"Left export directory '{leftDir}' does not exist.");
        }
        if (!Directory.Exists(rightDir))
        {
            throw new InvalidOperationException($"Right export directory '{rightDir}' does not exist.");
        }

        var table = new StringBuilder();
        table.AppendLine("| Area | Left | Right | Only Left | Only Right | Modified |");
        table.AppendLine("| :--- | ---: | ---: | ---: | ---: | ---: |");

        int totalMismatches = 0;
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var details = new List<string>();

        foreach (var fileName in RegistrySnapshotFiles)
        {
            var leftCodes = ReadRegistryCodes(Path.Combine(leftDir, "registry", fileName));
            var rightCodes = ReadRegistryCodes(Path.Combine(rightDir, "registry", fileName));
            var onlyLeft = leftCodes.Except(rightCodes, StringComparer.OrdinalIgnoreCase).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
            var onlyRight = rightCodes.Except(leftCodes, StringComparer.OrdinalIgnoreCase).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
            totalMismatches += onlyLeft.Count + onlyRight.Count;
            counts[fileName] = onlyLeft.Count + onlyRight.Count;

            table.AppendLine($"| `registry/{fileName}` | {leftCodes.Count} | {rightCodes.Count} | {onlyLeft.Count} | {onlyRight.Count} | - |");
            AppendSampleDetails(details, $"registry/{fileName} only-left", onlyLeft, 10);
            AppendSampleDetails(details, $"registry/{fileName} only-right", onlyRight, 10);
        }

        var leftAssets = HashJsonAssets(Path.Combine(leftDir, "assets"));
        var rightAssets = HashJsonAssets(Path.Combine(rightDir, "assets"));
        var assetsOnlyLeft = leftAssets.Keys.Except(rightAssets.Keys, StringComparer.OrdinalIgnoreCase).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
        var assetsOnlyRight = rightAssets.Keys.Except(leftAssets.Keys, StringComparer.OrdinalIgnoreCase).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
        var assetsModified = leftAssets.Keys
            .Intersect(rightAssets.Keys, StringComparer.OrdinalIgnoreCase)
            .Where(k => !string.Equals(leftAssets[k], rightAssets[k], StringComparison.Ordinal))
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
            .ToList();

        int assetMismatches = assetsOnlyLeft.Count + assetsOnlyRight.Count + assetsModified.Count;
        totalMismatches += assetMismatches;
        table.AppendLine($"| `assets/**/*.json` | {leftAssets.Count} | {rightAssets.Count} | {assetsOnlyLeft.Count} | {assetsOnlyRight.Count} | {assetsModified.Count} |");
        AppendSampleDetails(details, "assets only-left", assetsOnlyLeft, 10);
        AppendSampleDetails(details, "assets only-right", assetsOnlyRight, 10);
        AppendSampleDetails(details, "assets modified", assetsModified, 10);

        if (details.Count > 0)
        {
            table.AppendLine();
            table.AppendLine("Samples:");
            foreach (var line in details)
            {
                table.AppendLine($"- {line}");
            }
        }

        sw.Stop();
        var header = totalMismatches == 0
            ? $"Exports match with 0 mismatches ('{leftDir}' vs '{rightDir}')."
            : $"Found {totalMismatches} mismatch(es) ('{leftDir}' vs '{rightDir}').";

        return new MergedAssetExportReport(
            IsSuccess: totalMismatches == 0,
            Mode: "diff",
            TargetVersion: "diff",
            WorldKey: SanitizeWorldKey(request.WorldKey),
            OutputDirectory: leftDir,
            JsonAssetsWritten: assetMismatches,
            BlocksCount: counts["blocks.json"],
            ItemsCount: counts["items.json"],
            EntitiesCount: counts["entities.json"],
            RecipesCount: counts["grid-recipes.json"],
            IncludesRuntimeCSharpMutations: false,
            DurationSeconds: Math.Round(sw.Elapsed.TotalSeconds, 2),
            SummaryMessage: $"{header}\n\n{table.ToString().TrimEnd()}");
    }

    private static HashSet<string> ReadRegistryCodes(string filePath)
    {
        var codes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(filePath)) return codes;

        var token = VSModToolkit.Core.Assets.RelaxedJsonParser.Parse(File.ReadAllText(filePath));
        if (token is not JArray arr) return codes;

        foreach (var item in arr)
        {
            var code = item switch
            {
                JValue val => val.ToString(),
                JObject obj => obj.Property("code", StringComparison.OrdinalIgnoreCase)?.Value?.ToString()
                    ?? FormatRecipeKey(obj),
                _ => null
            };
            if (!string.IsNullOrWhiteSpace(code))
            {
                codes.Add(code);
            }
        }
        return codes;
    }

    private static string? FormatRecipeKey(JObject obj)
    {
        var name = obj.Property("name", StringComparison.OrdinalIgnoreCase)?.Value?.ToString();
        var output = obj.Property("output", StringComparison.OrdinalIgnoreCase)?.Value?.ToString();
        if (string.IsNullOrWhiteSpace(name) && string.IsNullOrWhiteSpace(output)) return null;
        return $"{name ?? ""}->{output ?? ""}";
    }

    private static Dictionary<string, string> HashJsonAssets(string assetsRoot)
    {
        var hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!Directory.Exists(assetsRoot)) return hashes;

        foreach (var file in Directory.EnumerateFiles(assetsRoot, "*.json", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(assetsRoot, file).Replace('\\', '/');
            var raw = File.ReadAllText(file);
            string normalized;
            try
            {
                normalized = VSModToolkit.Core.Assets.RelaxedJsonParser.Parse(raw).ToString(Formatting.None);
            }
            catch
            {
                normalized = raw.Trim();
            }

            var digest = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
            hashes[rel] = Convert.ToHexStringLower(digest);
        }
        return hashes;
    }

    private static void AppendSampleDetails(List<string> details, string label, List<string> items, int maxSamples)
    {
        if (items.Count == 0) return;
        var sample = string.Join(", ", items.Take(maxSamples));
        var suffix = items.Count > maxSamples ? $" (+{items.Count - maxSamples} more)" : "";
        details.Add($"{label} ({items.Count}): {sample}{suffix}");
    }

    internal static int CopyUntouchedVanillaAssets(VsInstallProfile profile, string assetsRoot, HashSet<string> writtenKeys)
    {
        var vanillaAssets = Path.Combine(profile.GamePath, "assets");
        if (!Directory.Exists(vanillaAssets)) return 0;

        int copied = 0;
        foreach (var file in Directory.EnumerateFiles(vanillaAssets, "*.json", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(vanillaAssets, file).Replace('\\', '/');
            var slash = rel.IndexOf('/');
            if (slash <= 0) continue;
            var key = $"{rel[..slash]}:{rel[(slash + 1)..]}";
            if (writtenKeys.Contains(key)) continue;

            var dest = Path.Combine(assetsRoot, rel.Replace('/', Path.DirectorySeparatorChar));
            var parent = Path.GetDirectoryName(dest);
            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
            File.Copy(file, dest, overwrite: true);
            copied++;
        }
        return copied;
    }

    private MergedAssetExportReport ExportRuntime(
        MergedAssetExportRequest request,
        VsInstallProfile profile,
        string mode,
        string worldKey,
        string outputDir,
        Stopwatch sw)
    {
        var exePath = ResolveRuntimeExecutable(profile, mode);
        if (mode == "client" && !SandboxSmokeRunnerService.HasClientSessionFile(_registry.Paths.SandboxClientDataDirectory))
        {
            sw.Stop();
            return new MergedAssetExportReport(
                IsSuccess: false,
                Mode: mode,
                TargetVersion: profile.VersionId,
                WorldKey: worldKey,
                OutputDirectory: outputDir,
                JsonAssetsWritten: 0,
                BlocksCount: 0,
                ItemsCount: 0,
                EntitiesCount: 0,
                RecipesCount: 0,
                IncludesRuntimeCSharpMutations: true,
                DurationSeconds: Math.Round(sw.Elapsed.TotalSeconds, 2),
                SummaryMessage: SandboxSmokeRunnerService.BuildClientAuthRequiredMessage(
                    _registry.Paths.SandboxClientDataDirectory,
                    "client export"));
        }

        var dumperModsRoot = EnsureDumperModBuilt(profile);
        var runId = $"export_{DateTime.UtcNow:yyyyMMdd_HHmmss}_{Guid.NewGuid():N}"[..28];
        var runDir = Path.Combine(_registry.Paths.SandboxRunsDirectory, runId);
        var dataPath = mode == "client"
            ? _registry.Paths.SandboxClientDataDirectory
            : Path.Combine(runDir, "data");
        var logPath = Path.Combine(runDir, "logs");
        var stagedModsDir = Path.Combine(runDir, "staged-mods");

        Directory.CreateDirectory(runDir);
        Directory.CreateDirectory(dataPath);
        Directory.CreateDirectory(logPath);
        Directory.CreateDirectory(stagedModsDir);

        ClientQueueLease? clientLease = null;
        try
        {
            var timeoutSec = Math.Clamp(request.TimeoutSeconds, 30, 600);
            if (mode == "client")
            {
                clientLease = new ClientProfileQueue(_registry.Paths.SandboxClientLocksDirectory).Acquire(
                    "export", mode, runId, null, TimeSpan.FromSeconds(timeoutSec + 120));
            }

            var modSearchDirs = PrepareRuntimeModSearchDirs(request, profile, dumperModsRoot, stagedModsDir);
            var args = BuildProcessArguments(mode, dataPath, logPath, $"vsmodexport_{runId}", modSearchDirs);
            var statusFile = Path.Combine(outputDir, DumperStatusFileName);
            var psi = BuildRuntimeProcessStartInfo(exePath, profile.GamePath, mode, outputDir, request.IncludeUntouchedVanilla, args);

            var (dumpDetected, outputTail) = RunRuntimeProcessUntilDump(psi, exePath, mode, statusFile, timeoutSec);
            sw.Stop();

            var report = FinalizeRuntimeReport(request, profile, mode, worldKey, outputDir, statusFile, dumpDetected, outputTail, timeoutSec, sw);
            var waitNote = clientLease?.FormatWaitNote() ?? "";
            return string.IsNullOrEmpty(waitNote) ? report : report with { SummaryMessage = report.SummaryMessage + waitNote };
        }
        catch (TimeoutException ex)
        {
            sw.Stop();
            return new MergedAssetExportReport(
                IsSuccess: false,
                Mode: mode,
                TargetVersion: profile.VersionId,
                WorldKey: worldKey,
                OutputDirectory: outputDir,
                JsonAssetsWritten: 0,
                BlocksCount: 0,
                ItemsCount: 0,
                EntitiesCount: 0,
                RecipesCount: 0,
                IncludesRuntimeCSharpMutations: true,
                DurationSeconds: Math.Round(sw.Elapsed.TotalSeconds, 2),
                SummaryMessage: ex.Message);
        }
        finally
        {
            clientLease?.Dispose();
            CleanupRuntimeRun(mode, runDir, dataPath, runId, dumperModsRoot);
        }
    }

    internal static string ResolveRuntimeExecutable(VsInstallProfile profile, string mode)
    {
        var exeName = mode == "client" ? "Vintagestory.exe" : "VintagestoryServer.exe";
        var exePath = Path.Combine(profile.GamePath, exeName);
        if (!File.Exists(exePath))
        {
            throw new InvalidOperationException($"Executable '{exePath}' was not found for VS {profile.VersionId}.");
        }
        return exePath;
    }

    internal static List<string> PrepareRuntimeModSearchDirs(
        MergedAssetExportRequest request,
        VsInstallProfile profile,
        string dumperModsRoot,
        string stagedModsDir)
    {
        var modSearchDirs = new List<string> { dumperModsRoot, stagedModsDir };
        if (!string.IsNullOrWhiteSpace(request.ModPath))
        {
            StageSingleMod(Path.GetFullPath(request.ModPath), stagedModsDir);
        }

        if (request.IncludeInstalledModpack)
        {
            AddUniqueDirs(modSearchDirs, profile.ModPaths.Where(Directory.Exists));
        }

        if (request.ExtraModPaths is not null)
        {
            AddExtraModPaths(request.ExtraModPaths, modSearchDirs, stagedModsDir);
        }

        return modSearchDirs;
    }

    private static void AddUniqueDirs(List<string> target, IEnumerable<string> dirs)
    {
        foreach (var dir in dirs)
        {
            if (!target.Contains(dir, StringComparer.OrdinalIgnoreCase))
            {
                target.Add(dir);
            }
        }
    }

    private static void AddExtraModPaths(IReadOnlyList<string> extraPaths, List<string> modSearchDirs, string stagedModsDir)
    {
        foreach (var p in extraPaths.Where(x => !string.IsNullOrWhiteSpace(x)))
        {
            var full = Path.GetFullPath(p.Trim());
            if (Directory.Exists(full))
            {
                AddUniqueDirs(modSearchDirs, [full]);
            }
            else if (File.Exists(full))
            {
                StageSingleMod(full, stagedModsDir);
            }
        }
    }

    internal static ProcessStartInfo BuildRuntimeProcessStartInfo(
        string exePath,
        string workingDir,
        string mode,
        string outputDir,
        bool includeVanilla,
        List<string> args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            WorkingDirectory = workingDir,
            RedirectStandardInput = mode == "server",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        psi.Environment["VSMOD_DUMP_DIR"] = outputDir;
        psi.Environment["VSMOD_DUMP_INCLUDE_VANILLA"] = includeVanilla ? "1" : "0";
        return psi;
    }

    internal static (bool DumpDetected, string OutputTail) RunRuntimeProcessUntilDump(
        ProcessStartInfo psi,
        string exePath,
        string mode,
        string statusFile,
        int timeoutSec)
    {
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to launch '{exePath}'.");
        var outputTail = new StringBuilder();
        var tailLock = new object();

        proc.OutputDataReceived += (_, e) => AppendTail(outputTail, tailLock, e.Data);
        proc.ErrorDataReceived += (_, e) => AppendTail(outputTail, tailLock, e.Data);
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();

        var deadline = DateTime.UtcNow.AddSeconds(timeoutSec);
        bool dumpDetected = WaitForStatusOrExit(proc, mode, statusFile, deadline);

        if (!proc.HasExited && !proc.WaitForExit(10000))
        {
            TryKillProcessTree(proc);
        }
        else
        {
            // Flush async OutputDataReceived/ErrorDataReceived callbacks after fast exit.
            proc.WaitForExit();
        }

        lock (tailLock)
        {
            return (dumpDetected, outputTail.ToString().Trim());
        }
    }

    private static bool WaitForStatusOrExit(Process proc, string mode, string statusFile, DateTime deadline)
    {
        while (!proc.HasExited && DateTime.UtcNow < deadline)
        {
            if (File.Exists(statusFile))
            {
                StopProcessGracefully(proc, mode);
                return true;
            }
            Thread.Sleep(500);
        }
        return false;
    }

    internal static void AppendTail(StringBuilder buffer, object gate, string? line)
    {
        if (string.IsNullOrEmpty(line)) return;
        lock (gate)
        {
            buffer.AppendLine(line);
            if (buffer.Length > 2000) buffer.Remove(0, buffer.Length - 2000);
        }
    }

    internal static void StopProcessGracefully(Process proc, string mode)
    {
        if (mode == "server")
        {
            try { proc.StandardInput.WriteLine("/stop"); proc.StandardInput.Flush(); } catch { }
            return;
        }
        TryKillProcessTree(proc);
    }

    private static void TryKillProcessTree(Process proc)
    {
        try { proc.Kill(entireProcessTree: true); } catch { }
    }

    internal static MergedAssetExportReport FinalizeRuntimeReport(
        MergedAssetExportRequest request,
        VsInstallProfile profile,
        string mode,
        string worldKey,
        string outputDir,
        string statusFile,
        bool dumpDetected,
        string outputTail,
        int timeoutSec,
        Stopwatch sw)
    {
        if (!dumpDetected && !File.Exists(statusFile))
        {
            return BuildTimeoutReport(profile, mode, worldKey, outputDir, outputTail, timeoutSec, sw);
        }

        var statusObj = JObject.Parse(File.ReadAllText(statusFile));
        bool ok = statusObj.Value<bool?>("ok") ?? false;
        int assetsWritten = statusObj.Value<int?>("assetsWritten") ?? 0;
        int blocksCount = statusObj.Value<int?>("blocksCount") ?? 0;
        int itemsCount = statusObj.Value<int?>("itemsCount") ?? 0;
        int entitiesCount = statusObj.Value<int?>("entitiesCount") ?? 0;
        int recipesCount = statusObj.Value<int?>("recipesCount") ?? 0;
        var error = statusObj.Value<string>("error");

        var manifest = new
        {
            tool = "vs_export_merged_assets",
            mode,
            includesRuntimeCSharpMutations = true,
            targetVersion = profile.VersionId,
            targetFramework = profile.Tfm,
            worldKey,
            includeUntouchedVanilla = request.IncludeUntouchedVanilla,
            phase = statusObj.Value<string>("phase"),
            assetsWritten,
            blocksCount,
            itemsCount,
            entitiesCount,
            recipesCount,
            ok,
            error,
            timestampUtc = DateTimeOffset.UtcNow.ToString("O")
        };
        File.WriteAllText(Path.Combine(outputDir, ManifestFileName), JsonConvert.SerializeObject(manifest, Formatting.Indented), new UTF8Encoding(false));

        return new MergedAssetExportReport(
            IsSuccess: ok,
            Mode: mode,
            TargetVersion: profile.VersionId,
            WorldKey: worldKey,
            OutputDirectory: outputDir,
            JsonAssetsWritten: assetsWritten,
            BlocksCount: blocksCount,
            ItemsCount: itemsCount,
            EntitiesCount: entitiesCount,
            RecipesCount: recipesCount,
            IncludesRuntimeCSharpMutations: true,
            DurationSeconds: Math.Round(sw.Elapsed.TotalSeconds, 2),
            SummaryMessage: ok
                ? $"Runtime {mode} export wrote {assetsWritten} JSON assets + registry ({blocksCount} blocks, {itemsCount} items, {entitiesCount} entities, {recipesCount} recipes) to '{outputDir}'."
                : $"Runtime {mode} dumper reported error: {error}");
    }

    internal static MergedAssetExportReport BuildTimeoutReport(
        VsInstallProfile profile,
        string mode,
        string worldKey,
        string outputDir,
        string outputTail,
        int timeoutSec,
        Stopwatch sw)
    {
        var detail = string.IsNullOrEmpty(outputTail)
            ? ""
            : $" Output tail: {outputTail.Replace("\r", "").Replace("\n", " | ")}";

        return new MergedAssetExportReport(
            IsSuccess: false,
            Mode: mode,
            TargetVersion: profile.VersionId,
            WorldKey: worldKey,
            OutputDirectory: outputDir,
            JsonAssetsWritten: 0,
            BlocksCount: 0,
            ItemsCount: 0,
            EntitiesCount: 0,
            RecipesCount: 0,
            IncludesRuntimeCSharpMutations: true,
            DurationSeconds: Math.Round(sw.Elapsed.TotalSeconds, 2),
            SummaryMessage: $"Runtime {mode} export did not produce '{DumperStatusFileName}' within {timeoutSec}s.{detail}");
    }

    private void CleanupRuntimeRun(string mode, string runDir, string dataPath, string runId, string dumperModsRoot)
    {
        TryDeleteDirectory(runDir);
        if (mode == "client")
        {
            TryDeleteFile(Path.Combine(dataPath, "Saves", $"vsmodexport_{runId}.vcdbs"));
            TryDeleteDirectory(Path.Combine(dataPath, "Cache", "unpack"));
        }
        _hygiene.PruneIfNeeded(protectedPaths: [dumperModsRoot]);
    }

    internal string EnsureDumperModBuilt(VsInstallProfile profile)
    {
        var cacheKey = $"{ToolkitPaths.SanitizeVersionId(profile.VersionId)}_{ToolkitPaths.SanitizeVersionId(profile.Tfm)}";
        var cacheDir = Path.Combine(_registry.Paths.SandboxDumperCacheDirectory, cacheKey);
        var modsRootDir = Path.Combine(cacheDir, "mods");
        var modOutDir = Path.Combine(modsRootDir, RuntimeDumperModTemplate.ModId);
        var dllPath = Path.Combine(modOutDir, $"{RuntimeDumperModTemplate.AssemblyName}.dll");

        if (File.Exists(dllPath) && File.Exists(Path.Combine(modOutDir, "modinfo.json")))
        {
            return modsRootDir;
        }

        using var buildLock = CrossProcessFileLock.Acquire(cacheDir + ".lock");
        if (File.Exists(dllPath) && File.Exists(Path.Combine(modOutDir, "modinfo.json")))
        {
            return modsRootDir;
        }

        var srcDir = Path.Combine(cacheDir, "src");
        WriteDumperModSources(profile, srcDir, modOutDir);
        RunDotnetBuild(srcDir, modOutDir, profile, dllPath);

        _hygiene.PruneIfNeeded(protectedPaths: [cacheDir]);
        return modsRootDir;
    }

    internal static void WriteDumperModSources(VsInstallProfile profile, string srcDir, string modOutDir)
    {
        Directory.CreateDirectory(srcDir);
        Directory.CreateDirectory(modOutDir);

        var utf8NoBom = new UTF8Encoding(false);
        File.WriteAllText(Path.Combine(srcDir, $"{RuntimeDumperModTemplate.AssemblyName}.csproj"), RuntimeDumperModTemplate.BuildCsproj(profile), utf8NoBom);
        File.WriteAllText(Path.Combine(srcDir, "AssetDumperModSystem.cs"), RuntimeDumperModTemplate.BuildSourceCode(), utf8NoBom);
        File.WriteAllText(Path.Combine(modOutDir, "modinfo.json"), RuntimeDumperModTemplate.BuildModInfoJson(), utf8NoBom);
    }

    private static void RunDotnetBuild(string srcDir, string modOutDir, VsInstallProfile profile, string dllPath)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "dotnet",
            WorkingDirectory = srcDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("build");
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("Release");
        psi.ArgumentList.Add("--nologo");
        psi.ArgumentList.Add("-o");
        psi.ArgumentList.Add(modOutDir);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to invoke 'dotnet build' for runtime dumper mod.");
        var stdout = proc.StandardOutput.ReadToEnd();
        var stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit(120000);

        if (proc.ExitCode != 0 || !File.Exists(dllPath))
        {
            throw new InvalidOperationException($"Runtime dumper mod build failed for VS {profile.VersionId} ({profile.Tfm}): {stderr}\n{stdout}".Trim());
        }
    }

    public static string SanitizeWorldKey(string? worldKey)
    {
        if (string.IsNullOrWhiteSpace(worldKey)) return "default";
        var sb = new StringBuilder(worldKey.Length);
        foreach (var ch in worldKey.Trim())
        {
            sb.Append(char.IsLetterOrDigit(ch) || ch is '-' or '_' or '.' ? ch : '_');
        }
        var res = sb.ToString().Trim('_', '.');
        return string.IsNullOrWhiteSpace(res) ? "default" : res;
    }

    public static string ResolveAndValidateOutputDirectory(string? outputDir, string worldKey, VsInstallProfile profile)
    {
        var target = string.IsNullOrWhiteSpace(outputDir)
            ? Path.Combine(Directory.GetCurrentDirectory(), "merged-assets", worldKey)
            : Path.GetFullPath(outputDir.Trim());

        var normalized = target.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var root = Path.GetPathRoot(normalized);
        if (string.Equals(normalized, root, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Refusing to use drive root '{target}' as merged assets output directory.");
        }

        var forbidden = new[]
        {
            profile.GamePath,
            Path.Combine(profile.GamePath, "Data"),
            profile.DefaultDataPath,
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
        };

        foreach (var f in forbidden)
        {
            if (string.IsNullOrWhiteSpace(f)) continue;
            var fn = Path.GetFullPath(f).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (string.Equals(normalized, fn, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"Refusing to overwrite protected directory '{target}'.");
            }
        }

        if (Directory.Exists(target) &&
            Directory.EnumerateFileSystemEntries(target).Any() &&
            !File.Exists(Path.Combine(target, ManifestFileName)))
        {
            throw new InvalidOperationException(
                $"Output directory '{target}' is not empty and has no '{ManifestFileName}' marker. " +
                "Choose an empty folder or an existing merged-assets export folder to avoid accidental deletion.");
        }

        return target;
    }

    private static void ResetOutputDirectory(string outputDir)
    {
        if (Directory.Exists(outputDir))
        {
            Directory.Delete(outputDir, recursive: true);
        }
        Directory.CreateDirectory(outputDir);
    }

    private static void WriteAssetFile(string assetsRoot, string assetKey, string content, Encoding encoding)
    {
        var colon = assetKey.IndexOf(':');
        var domain = colon > 0 ? assetKey[..colon] : "game";
        var rel = colon > 0 ? assetKey[(colon + 1)..] : assetKey;
        var dest = Path.Combine(assetsRoot, domain, rel.Replace('/', Path.DirectorySeparatorChar));
        var parent = Path.GetDirectoryName(dest);
        if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
        File.WriteAllText(dest, content, encoding);
    }

    private static void StageSingleMod(string fullPath, string stagedModsDir)
    {
        if (File.Exists(fullPath) && fullPath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            File.Copy(fullPath, Path.Combine(stagedModsDir, Path.GetFileName(fullPath)), overwrite: true);
        }
        else if (Directory.Exists(fullPath))
        {
            var dest = Path.Combine(stagedModsDir, Path.GetFileName(fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)));
            CopyDirRecursive(fullPath, dest);
        }
    }

    private static void CopyDirRecursive(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (var file in Directory.EnumerateFiles(src, "*", SearchOption.TopDirectoryOnly))
        {
            File.Copy(file, Path.Combine(dst, Path.GetFileName(file)), overwrite: true);
        }
        foreach (var sub in Directory.EnumerateDirectories(src, "*", SearchOption.TopDirectoryOnly))
        {
            var name = Path.GetFileName(sub);
            if (name is "bin" or "obj" or ".git" or ".vs" or "node_modules") continue;
            CopyDirRecursive(sub, Path.Combine(dst, name));
        }
    }

    internal static List<string> BuildProcessArguments(string mode, string dataPath, string logPath, string worldName, List<string> modSearchDirs)
    {
        var args = new List<string>
        {
            "--dataPath", dataPath,
            "--logPath", logPath
        };
        if (mode == "server")
        {
            args.Add("--ip");
            args.Add("127.0.0.1");
            args.Add("--port");
            args.Add(FindFreeTcpPort().ToString());
        }
        else
        {
            args.Add("-o");
            args.Add(worldName);
        }
        if (modSearchDirs.Count > 0)
        {
            args.Add("--addModPath");
            args.AddRange(modSearchDirs);
        }
        return args;
    }

    private static int FindFreeTcpPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static void TryDeleteDirectory(string path) => FileSystemHelpers.TryDeleteDirectory(path);

    private static void TryDeleteFile(string path) => FileSystemHelpers.TryDeleteFile(path);
}
