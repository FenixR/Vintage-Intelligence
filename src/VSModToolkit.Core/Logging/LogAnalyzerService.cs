using System.Text;
using System.Text.RegularExpressions;

namespace VSModToolkit.Core.Logging;

public sealed partial class LogAnalyzerService
{
    private static readonly HashSet<string> VanillaDomains = new(StringComparer.OrdinalIgnoreCase)
    {
        "game", "survival", "creative"
    };

    private static readonly HashSet<string> EngineNamespaces = new(StringComparer.OrdinalIgnoreCase)
    {
        "System", "Microsoft", "Vintagestory", "OpenTK", "Cairo", "HarmonyLib",
        "Newtonsoft", "Tavis", "ProtoBuf", "SQLite", "SQLitePCL", "ProperVersion",
        "CommandLine", "Mono", "SkiaSharp"
    };

    private static readonly HashSet<string> NonModLogTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "Server", "Client", "WorldGen", "Textures", "Network", "Audio", "Shader",
        "AssetManager", "ModLoader", "Harmony", "OpenGL", "Graphics", "Physics", "Startup"
    };

    private static readonly HashSet<string> NonModUriSchemes = new(StringComparer.OrdinalIgnoreCase)
    {
        "http", "https", "file", "ftp", "urn", "mailto", "data"
    };

    private sealed record RawLogEntry(
        string LogFile,
        int Line,
        string Timestamp,
        string Level,
        string Message
    );

    private sealed class LogScanState
    {
        public string? GameVersion { get; set; }
        public List<string> LoadedModIds { get; } = [];
        public HashSet<string> LoadedModSet { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<DisabledModEntry> DisabledMods { get; } = [];
        public JsonPatchLoaderSummary? PatchSummary { get; set; }
        public bool TagsLocked { get; set; }
        public bool AssetsFinalized { get; set; }
        public bool ServerRunning { get; set; }
        public bool ClientLevelFinalized { get; set; }
        public bool ClientLoginRequired { get; set; }
    }

    public LogAnalysisReport AnalyzeLogs(
        string logPath,
        string? targetModId = null,
        bool includeWarnings = true)
    {
        if (string.IsNullOrWhiteSpace(logPath))
            throw new InvalidOperationException("logPath must not be empty.");

        var fullPath = Path.GetFullPath(logPath.Trim());
        var files = ResolveLogFiles(fullPath);
        if (files.Count == 0)
            throw new InvalidOperationException($"No .log files found at '{fullPath}'.");

        var normalizedTarget = string.IsNullOrWhiteSpace(targetModId) ? null : targetModId.Trim().ToLowerInvariant();
        var filesParsed = files.Select(Path.GetFileName).Where(n => n is not null).Cast<string>().ToList();
        var state = new LogScanState();
        var rawEntriesByFile = new List<List<RawLogEntry>>();
        var crashBlocks = new List<(string FileName, int Line, string Content)>();

        foreach (var file in files)
        {
            var fileName = Path.GetFileName(file);
            if (fileName.Contains("crash", StringComparison.OrdinalIgnoreCase))
            {
                string? gv = state.GameVersion;
                ParseCrashFile(fileName, ReadAllLinesShared(file), ref gv, state.LoadedModIds, state.LoadedModSet, crashBlocks);
                state.GameVersion = gv;
            }
            else
            {
                rawEntriesByFile.Add(StreamAndExtractStandardEntries(fileName, file, state));
            }
        }

        var (findings, crashCount) = BuildFindings(crashBlocks, rawEntriesByFile, state, normalizedTarget, includeWarnings);
        var sorted = findings
            .OrderByDescending(f => f.IsTargetMod)
            .ThenByDescending(f => f.Severity)
            .ThenBy(f => f.LogFile, StringComparer.OrdinalIgnoreCase)
            .ThenBy(f => f.Line)
            .ToList();

        return BuildReport(fullPath, filesParsed, normalizedTarget, state, sorted, crashCount);
    }

    public IReadOnlyList<LogPatternMatch> FindMatchingLines(string logPath, string pattern, int maxLines = 100)
    {
        if (string.IsNullOrWhiteSpace(logPath) || string.IsNullOrWhiteSpace(pattern) || maxLines <= 0)
            return [];

        var files = ResolveLogFiles(Path.GetFullPath(logPath.Trim()));
        var regex = TryCompilePattern(pattern);
        var matches = new List<LogPatternMatch>();
        foreach (var file in files)
        {
            if (matches.Count >= maxLines) break;
            ScanFileForPattern(file, pattern, regex, maxLines, matches);
        }
        return matches;
    }

    private static Regex? TryCompilePattern(string pattern)
    {
        try
        {
            return new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static void ScanFileForPattern(string file, string pattern, Regex? regex, int maxLines, List<LogPatternMatch> matches)
    {
        var fileName = Path.GetFileName(file);
        var lineNo = 0;
        using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var sr = new StreamReader(fs, Encoding.UTF8);
        string? line;
        while (matches.Count < maxLines && (line = sr.ReadLine()) is not null)
        {
            lineNo++;
            if (MatchesPattern(line, pattern, regex))
                matches.Add(new LogPatternMatch(fileName, lineNo, line));
        }
    }

    private static bool MatchesPattern(string line, string pattern, Regex? regex)
    {
        if (regex is null)
            return line.Contains(pattern, StringComparison.OrdinalIgnoreCase);

        try
        {
            return regex.IsMatch(line);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    private static (List<LogFinding> Findings, int CrashCount) BuildFindings(
        List<(string FileName, int Line, string Content)> crashBlocks,
        List<List<RawLogEntry>> rawEntriesByFile,
        LogScanState state,
        string? normalizedTarget,
        bool includeWarnings)
    {
        var findings = new List<LogFinding>();
        int crashCount = AppendCrashFindings(crashBlocks, state.LoadedModSet, normalizedTarget, findings);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var entries in rawEntriesByFile)
            crashCount += AppendStandardFindings(entries, state.LoadedModSet, normalizedTarget, includeWarnings, seen, findings);

        if (includeWarnings && normalizedTarget is not null)
            AppendDisabledModWarnings(state.DisabledMods, normalizedTarget, findings);

        return (findings, crashCount);
    }

    private static int AppendCrashFindings(
        List<(string FileName, int Line, string Content)> crashBlocks,
        HashSet<string> loadedModSet,
        string? normalizedTarget,
        List<LogFinding> findings)
    {
        foreach (var (fileName, lineNum, blockText) in crashBlocks)
        {
            var attributed = AttributeCrashBlock(blockText, loadedModSet, normalizedTarget);
            findings.Add(new LogFinding(
                LogFindingSeverity.Fatal, "CRASH", attributed, IsTargetMatch(attributed, normalizedTarget),
                fileName, lineNum, ExtractCrashTimestamp(blockText), SummarizeMessage(blockText, 450)));
        }
        return crashBlocks.Count;
    }

    private static int AppendStandardFindings(
        List<RawLogEntry> entries,
        HashSet<string> loadedModSet,
        string? normalizedTarget,
        bool includeWarnings,
        HashSet<string> seen,
        List<LogFinding> findings)
    {
        int crashes = 0;
        foreach (var entry in CoalesceTwoPartErrors(entries))
        {
            var severity = MapSeverity(entry.Level);
            if (severity is null || (severity == LogFindingSeverity.Warning && !includeWarnings)) continue;

            var summaryMsg = SummarizeMessage(entry.Message, 450);
            if (!seen.Add($"{entry.Timestamp}|{severity.Value}|{summaryMsg}")) continue;
            if (severity == LogFindingSeverity.Fatal) crashes++;

            var attributed = AttributeStandardEntry(entry.Message, loadedModSet, normalizedTarget);
            findings.Add(new LogFinding(
                severity.Value, ClassifyCategory(severity.Value, entry.Message), attributed,
                IsTargetMatch(attributed, normalizedTarget), entry.LogFile, entry.Line, entry.Timestamp, summaryMsg));
        }
        return crashes;
    }

    private static void AppendDisabledModWarnings(List<DisabledModEntry> disabledMods, string normalizedTarget, List<LogFinding> findings)
    {
        foreach (var disabled in disabledMods.Where(d => d.ModId.Equals(normalizedTarget, StringComparison.OrdinalIgnoreCase)))
        {
            findings.Add(new LogFinding(
                LogFindingSeverity.Warning, "SIDE-DISABLED", disabled.ModId, IsTargetMod: true,
                disabled.LogFile, disabled.Line, "",
                $"Mod '{disabled.ModId}' was disabled because it is not compatible with side '{disabled.Side}'."));
        }
    }

    private static LogAnalysisReport BuildReport(
        string fullPath,
        List<string> filesParsed,
        string? normalizedTarget,
        LogScanState state,
        List<LogFinding> sortedFindings,
        int crashCount)
    {
        int totalErrors = sortedFindings.Count(f => f.Severity is LogFindingSeverity.Error or LogFindingSeverity.Fatal);
        int totalWarnings = sortedFindings.Count(f => f.Severity == LogFindingSeverity.Warning);
        int targetErrors = sortedFindings.Count(f => f.IsTargetMod && f.Severity is LogFindingSeverity.Error or LogFindingSeverity.Fatal);
        int targetWarnings = sortedFindings.Count(f => f.IsTargetMod && f.Severity == LogFindingSeverity.Warning);

        return new LogAnalysisReport(
            AnalyzedPath: fullPath, FilesParsed: filesParsed, GameVersion: state.GameVersion,
            TargetModId: normalizedTarget, LoadedModIds: state.LoadedModIds, DisabledMods: state.DisabledMods,
            PatchSummary: state.PatchSummary,
            Milestones: new SmokeMilestones(state.TagsLocked, state.AssetsFinalized, state.ServerRunning, state.ClientLevelFinalized, state.ClientLoginRequired),
            Findings: sortedFindings, TotalErrorCount: totalErrors, TotalWarningCount: totalWarnings,
            TargetModErrorCount: targetErrors, TargetModWarningCount: targetWarnings,
            BackgroundErrorCount: totalErrors - targetErrors, BackgroundWarningCount: totalWarnings - targetWarnings,
            CrashCount: crashCount);
    }

    private static List<string> ResolveLogFiles(string fullPath)
    {
        if (File.Exists(fullPath))
        {
            return [fullPath];
        }

        if (!Directory.Exists(fullPath))
        {
            throw new InvalidOperationException($"Log path '{fullPath}' does not exist as a file or directory.");
        }

        // TopDirectoryOnly automatically skips Archive/ subdirectories unless caller points directly into Archive.
        return Directory.EnumerateFiles(fullPath, "*.log", SearchOption.TopDirectoryOnly)
            .OrderBy(f => GetFileSortRank(Path.GetFileName(f)))
            .ThenBy(f => Path.GetFileName(f), StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static int GetFileSortRank(string fileName)
    {
        if (fileName.Contains("crash", StringComparison.OrdinalIgnoreCase)) return 0;
        if (fileName.Equals("server-main.log", StringComparison.OrdinalIgnoreCase)) return 1;
        if (fileName.Equals("client-main.log", StringComparison.OrdinalIgnoreCase)) return 2;
        if (fileName.Contains("main", StringComparison.OrdinalIgnoreCase)) return 3;
        if (fileName.Contains("debug", StringComparison.OrdinalIgnoreCase)) return 4;
        return 5;
    }

    private static List<string> ReadAllLinesShared(string path)
    {
        var lines = new List<string>();
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var sr = new StreamReader(fs, Encoding.UTF8);
        string? line;
        while ((line = sr.ReadLine()) is not null)
        {
            lines.Add(line);
        }
        return lines;
    }

    private static List<RawLogEntry> StreamAndExtractStandardEntries(string fileName, string path, LogScanState state)
    {
        var retained = new List<RawLogEntry>();
        RawLogEntry? current = null;
        StringBuilder? currentMsg = null;
        bool currentIsDebug = false;

        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var sr = new StreamReader(fs, Encoding.UTF8);

        string? line;
        int lineNumber = 0;
        while ((line = sr.ReadLine()) is not null)
        {
            lineNumber++;
            var match = LogHeaderRegex().Match(line);
            if (match.Success)
            {
                FlushEntry(current, currentMsg, currentIsDebug, state, retained);
                var level = match.Groups["level"].Value;
                currentIsDebug = level.Equals("Debug", StringComparison.OrdinalIgnoreCase) ||
                                 level.Equals("VerboseDebug", StringComparison.OrdinalIgnoreCase);
                current = new RawLogEntry(fileName, lineNumber, match.Groups["ts"].Value, level, "");
                currentMsg = new StringBuilder(match.Groups["msg"].Value);
            }
            else if (currentMsg is not null && (!currentIsDebug || currentMsg.Length < 1024))
            {
                currentMsg.Append('\n').Append(line);
            }
        }

        FlushEntry(current, currentMsg, currentIsDebug, state, retained);
        return retained;
    }

    private static void FlushEntry(
        RawLogEntry? current,
        StringBuilder? currentMsg,
        bool currentIsDebug,
        LogScanState state,
        List<RawLogEntry> retained)
    {
        if (current is null || currentMsg is null) return;
        var completed = current with { Message = currentMsg.ToString() };
        ExtractMetadata(completed, state);
        if (!currentIsDebug) retained.Add(completed);
    }

    private static void ParseCrashFile(
        string fileName,
        List<string> lines,
        ref string? gameVersion,
        List<string> loadedModIds,
        HashSet<string> loadedModSet,
        List<(string FileName, int Line, string Content)> crashBlocks)
    {
        if (lines.Count == 0 || lines.All(string.IsNullOrWhiteSpace))
        {
            return;
        }

        var currentBlock = new StringBuilder();
        int blockStartLine = 1;

        for (int i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            if (line.StartsWith("Game Version:", StringComparison.OrdinalIgnoreCase))
            {
                if (currentBlock.Length > 0)
                {
                    crashBlocks.Add((fileName, blockStartLine, currentBlock.ToString().Trim()));
                    currentBlock.Clear();
                }

                blockStartLine = i + 1;
                gameVersion ??= line["Game Version:".Length..].Trim();
            }
            else if (line.StartsWith("Loaded Mods:", StringComparison.OrdinalIgnoreCase))
            {
                var modList = line["Loaded Mods:".Length..].Trim();
                AddLoadedModsFromCsv(modList, loadedModIds, loadedModSet);
            }

            currentBlock.AppendLine(line);
        }

        if (currentBlock.Length > 0)
        {
            var text = currentBlock.ToString().Trim();
            if (!string.IsNullOrWhiteSpace(text))
            {
                crashBlocks.Add((fileName, blockStartLine, text));
            }
        }
    }

    private static void ExtractMetadata(RawLogEntry entry, LogScanState state)
    {
        var msg = entry.Message;
        state.GameVersion ??= MatchGameVersion(msg);

        var sortedMatch = ModsSortedRegex().Match(msg);
        if (sortedMatch.Success)
            AddLoadedModsFromCsv(sortedMatch.Groups["mods"].Value, state.LoadedModIds, state.LoadedModSet);

        var disabledMatch = SideDisabledRegex().Match(msg);
        if (disabledMatch.Success)
            state.DisabledMods.Add(new DisabledModEntry(disabledMatch.Groups["modid"].Value.Trim(), disabledMatch.Groups["side"].Value.Trim(), entry.LogFile, entry.Line));

        var patchMatch = PatchLoaderSummaryRegex().Match(msg);
        if (patchMatch.Success)
        {
            var raw = patchMatch.Groups["summary"].Value.Trim();
            state.PatchSummary = new JsonPatchLoaderSummary(
                ExtractInt(AppliedCountRegex(), raw),
                ExtractInt(NotFoundCountRegex(), raw),
                ExtractInt(UnmetCountRegex(), raw),
                ExtractInt(PatchErrorCountRegex(), raw),
                raw);
        }

        UpdateMilestones(msg, state);
    }

    private static string? MatchGameVersion(string msg)
    {
        var gvMatch = GameVersionRegex().Match(msg);
        if (gvMatch.Success) return gvMatch.Groups["ver"].Value.Trim();
        var srvVerMatch = ServerVersionRegex().Match(msg);
        return srvVerMatch.Success ? srvVerMatch.Groups["ver"].Value.Trim() : null;
    }

    private static void UpdateMilestones(string msg, LogScanState state)
    {
        if (ContainsAny(msg, "Tags registries are now locked.")) state.TagsLocked = true;
        if (ContainsAny(msg, "Server assets loaded, parsed, registered and finalized")) state.AssetsFinalized = true;
        if (ContainsAny(msg, "Dedicated Server now running", "Singleplayer Server now running", "Threaded Server now running")) state.ServerRunning = true;
        if (ContainsAny(msg, "Received level finalize")) state.ClientLevelFinalized = true;
        if (ContainsAny(msg, "Cached session key is invalid, require login", "Server validation response: Bad")) state.ClientLoginRequired = true;
    }

    private static bool ContainsAny(string text, params string[] markers) =>
        markers.Any(m => text.Contains(m, StringComparison.OrdinalIgnoreCase));

    private static List<RawLogEntry> CoalesceTwoPartErrors(List<RawLogEntry> entries)
    {
        var result = new List<RawLogEntry>(entries.Count);
        var consumed = new HashSet<int>();
        for (int i = 0; i < entries.Count; i++)
        {
            if (consumed.Contains(i))
            {
                continue;
            }

            var cur = entries[i];
            if (TryCoalesceFollowingError(entries, i, cur, consumed, out var combined))
            {
                result.Add(combined);
                continue;
            }

            result.Add(cur);
        }

        return result;
    }

    private static bool TryCoalesceFollowingError(
        List<RawLogEntry> entries,
        int index,
        RawLogEntry cur,
        HashSet<int> consumed,
        out RawLogEntry combined)
    {
        combined = cur;
        var curSev = MapSeverity(cur.Level);
        if (curSev is not (LogFindingSeverity.Error or LogFindingSeverity.Fatal) || !cur.Message.TrimEnd().EndsWith(':'))
            return false;

        // Skip interleaved Debug/VerboseDebug entries (common in *-debug.log) when looking for the exception part.
        int nextIdx = SkipDebugEntries(entries, index + 1);
        if (nextIdx >= entries.Count) return false;
        var next = entries[nextIdx];
        if (!string.Equals(cur.Level, next.Level, StringComparison.OrdinalIgnoreCase) ||
            !SameOrCompatibleModPrefix(cur.Message, next.Message) ||
            !LooksLikeExceptionPayload(StripModPrefix(next.Message)))
        {
            return false;
        }

        combined = cur with { Message = cur.Message.TrimEnd() + " " + StripModPrefix(next.Message).TrimStart() };
        consumed.Add(nextIdx);
        return true;
    }

    private static int SkipDebugEntries(List<RawLogEntry> entries, int startIndex)
    {
        int i = startIndex;
        while (i < entries.Count &&
               (entries[i].Level.Equals("Debug", StringComparison.OrdinalIgnoreCase) ||
                entries[i].Level.Equals("VerboseDebug", StringComparison.OrdinalIgnoreCase)))
        {
            i++;
        }
        return i;
    }

    private static bool SameOrCompatibleModPrefix(string first, string second)
    {
        var m1 = ModLoggerPrefixRegex().Match(first);
        var m2 = ModLoggerPrefixRegex().Match(second);
        if (!m1.Success && !m2.Success) return true;
        if (m1.Success && m2.Success)
        {
            return string.Equals(m1.Groups["mod"].Value, m2.Groups["mod"].Value, StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    private static string StripModPrefix(string message)
    {
        var m = ModLoggerPrefixRegex().Match(message);
        return m.Success ? message[m.Length..] : message;
    }

    private static bool LooksLikeExceptionPayload(string text)
    {
        var trimmed = text.TrimStart();
        if (trimmed.StartsWith("at ", StringComparison.Ordinal) ||
            trimmed.StartsWith("InnerException", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("System.", StringComparison.Ordinal) ||
            trimmed.StartsWith("Newtonsoft.", StringComparison.Ordinal) ||
            trimmed.StartsWith("HarmonyLib.", StringComparison.Ordinal) ||
            trimmed.StartsWith("Tavis.", StringComparison.Ordinal) ||
            trimmed.StartsWith("Vintagestory.", StringComparison.Ordinal) ||
            trimmed.StartsWith("ProtoBuf.", StringComparison.Ordinal))
        {
            return true;
        }

        return ExceptionTypeStartRegex().IsMatch(trimmed);
    }

    private static string? AttributeCrashBlock(string blockText, HashSet<string> loadedModSet, string? normalizedTarget) =>
        AttributeFromCrashModList(blockText, loadedModSet, normalizedTarget)
        ?? AttributeFromHarmonyIds(blockText, loadedModSet)
        ?? AttributeFromStackTrace(blockText, loadedModSet);

    private static string? AttributeFromCrashModList(string blockText, HashSet<string> loadedModSet, string? normalizedTarget)
    {
        var critMatch = CrashModRegex().Match(blockText);
        if (!critMatch.Success) return null;

        var mods = critMatch.Groups["mods"].Value
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(m => NormalizeModToken(m, loadedModSet))
            .Where(m => !string.IsNullOrWhiteSpace(m))
            .ToList();

        if (normalizedTarget is not null && mods.Any(m => m.Equals(normalizedTarget, StringComparison.OrdinalIgnoreCase)))
            return normalizedTarget;
        return mods.FirstOrDefault(m => !VanillaDomains.Contains(m)) ?? mods.FirstOrDefault();
    }

    private static string? AttributeFromHarmonyIds(string blockText, HashSet<string> loadedModSet)
    {
        var harmonyMatch = CrashHarmonyIdsRegex().Match(blockText);
        if (!harmonyMatch.Success) return null;

        var ids = harmonyMatch.Groups["ids"].Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var id in ids)
        {
            var matched = MatchHarmonyIdToMod(id, loadedModSet);
            if (matched is not null) return matched;
        }
        return ids.Length > 0 ? ids[0].ToLowerInvariant() : null;
    }

    private static string? AttributeStandardEntry(string message, HashSet<string> loadedModSet, string? normalizedTarget) =>
        TryAttributeModLoggerPrefix(message, loadedModSet)
        ?? TryAttributeInlineCrash(message, loadedModSet, normalizedTarget)
        ?? TryAttributePatchDomain(message)
        ?? TryAttributeModLoaderLifecycle(message, loadedModSet)
        ?? AttributeFromStackTrace(message, loadedModSet)
        ?? TryAttributeAssetDomain(message);

    private static string? TryAttributeModLoggerPrefix(string message, HashSet<string> loadedModSet)
    {
        var modPrefix = ModLoggerPrefixRegex().Match(message);
        if (!modPrefix.Success) return null;

        var rawTag = modPrefix.Groups["mod"].Value.Trim();
        if (NonModLogTags.Contains(rawTag)) return null;

        var normalized = NormalizeModToken(rawTag, loadedModSet);
        bool looksLikeArchive = rawTag.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ||
                                rawTag.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
                                rawTag.EndsWith(".cs", StringComparison.OrdinalIgnoreCase);
        return loadedModSet.Count == 0 || loadedModSet.Contains(normalized) || looksLikeArchive ? normalized : null;
    }

    private static string? TryAttributeInlineCrash(string message, HashSet<string> loadedModSet, string? normalizedTarget)
    {
        if (!message.Contains("Critical error occurred", StringComparison.OrdinalIgnoreCase) &&
            !message.Contains("Involved Harmony IDs:", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        return AttributeCrashBlock(message, loadedModSet, normalizedTarget);
    }

    private static string? TryAttributePatchDomain(string message)
    {
        var patchInMatch = PatchSourceRegex().Match(message);
        if (patchInMatch.Success)
        {
            var domain = patchInMatch.Groups["domain"].Value.Trim().ToLowerInvariant();
            if (!VanillaDomains.Contains(domain)) return domain;
        }

        var patchFileMatch = PatchLoadFailRegex().Match(message);
        if (patchFileMatch.Success)
        {
            var domain = patchFileMatch.Groups["domain"].Value.Trim().ToLowerInvariant();
            if (!VanillaDomains.Contains(domain)) return domain;
        }
        return null;
    }

    private static string? TryAttributeModLoaderLifecycle(string message, HashSet<string> loadedModSet)
    {
        var dupMatch = DuplicateModIdRegex().Match(message);
        if (dupMatch.Success) return dupMatch.Groups["modid"].Value.Trim().ToLowerInvariant();

        var phaseFailMatch = ModPhaseFailRegex().Match(message);
        return phaseFailMatch.Success ? MatchNamespaceToMod(phaseFailMatch.Groups["sys"].Value, loadedModSet) : null;
    }

    private static string? TryAttributeAssetDomain(string message)
    {
        foreach (Match assetMatch in AssetDomainRegex().Matches(message))
        {
            var domain = assetMatch.Groups["domain"].Value.Trim().ToLowerInvariant();
            if (!VanillaDomains.Contains(domain) && !NonModUriSchemes.Contains(domain) && domain.Length > 1)
                return domain;
        }
        return null;
    }

    private static string? AttributeFromStackTrace(string text, HashSet<string> loadedModSet)
    {
        string? fallbackNs = null;
        foreach (Match frame in StackFrameRegex().Matches(text))
        {
            var nsRoot = frame.Groups["ns"].Value;
            if (EngineNamespaces.Contains(nsRoot))
            {
                continue;
            }

            var matched = MatchNamespaceToMod(frame.Groups["full"].Value, loadedModSet);
            if (matched is not null)
            {
                return matched;
            }

            fallbackNs ??= nsRoot.ToLowerInvariant();
        }

        return fallbackNs;
    }

    private static string? MatchHarmonyIdToMod(string harmonyId, HashSet<string> loadedModSet)
    {
        var clean = harmonyId.Trim();
        if (loadedModSet.Contains(clean))
        {
            return clean.ToLowerInvariant();
        }

        var segments = clean.Split(['.', '_', '-', ':'], StringSplitOptions.RemoveEmptyEntries);
        foreach (var seg in segments.Reverse())
        {
            if (!VanillaDomains.Contains(seg) && loadedModSet.Contains(seg))
            {
                return seg.ToLowerInvariant();
            }
        }

        var alnum = StripNonAlphaNum(clean);
        foreach (var mod in loadedModSet)
        {
            if (VanillaDomains.Contains(mod)) continue;
            var modAlnum = StripNonAlphaNum(mod);
            if (modAlnum.Length >= 3 && alnum.Contains(modAlnum, StringComparison.OrdinalIgnoreCase))
            {
                return mod.ToLowerInvariant();
            }
        }

        return null;
    }

    private static string? MatchNamespaceToMod(string fullTypeOrMethod, HashSet<string> loadedModSet)
    {
        var parts = fullTypeOrMethod.Split('.', StringSplitOptions.RemoveEmptyEntries);
        foreach (var part in parts)
        {
            if (EngineNamespaces.Contains(part)) continue;
            if (loadedModSet.Contains(part))
            {
                return part.ToLowerInvariant();
            }

            var partAlnum = StripNonAlphaNum(part);
            foreach (var mod in loadedModSet)
            {
                if (VanillaDomains.Contains(mod)) continue;
                var modAlnum = StripNonAlphaNum(mod);
                if (modAlnum.Length >= 3 && partAlnum.Equals(modAlnum, StringComparison.OrdinalIgnoreCase))
                {
                    return mod.ToLowerInvariant();
                }
            }
        }

        return null;
    }

    private static string? MatchKnownModPrefix(string token, HashSet<string> loadedModSet) =>
        loadedModSet.OrderByDescending(k => k.Length)
            .FirstOrDefault(known =>
                token.StartsWith(known + "_", StringComparison.OrdinalIgnoreCase) ||
                token.StartsWith(known + "-", StringComparison.OrdinalIgnoreCase) ||
                token.StartsWith(known + ".", StringComparison.OrdinalIgnoreCase))
            ?.ToLowerInvariant();

    private static string NormalizeModToken(string raw, HashSet<string> loadedModSet)
    {
        var token = raw.Trim();
        var atIdx = token.IndexOf('@');
        if (atIdx > 0)
        {
            token = token[..atIdx];
        }

        if (token.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ||
            token.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
            token.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
        {
            token = Path.GetFileNameWithoutExtension(token);
        }

        if (loadedModSet.Contains(token))
            return token.ToLowerInvariant();

        var prefixMatch = MatchKnownModPrefix(token, loadedModSet);
        if (prefixMatch is not null)
            return prefixMatch;

        var stripped = VersionSuffixRegex().Replace(token, "");
        return (string.IsNullOrWhiteSpace(stripped) ? token : stripped).ToLowerInvariant();
    }

    private static readonly (string Category, string[] Markers)[] CategoryRules =
    [
        ("HARMONY-ERROR", ["HarmonyException", "HarmonyLib", "Involved Harmony IDs"]),
        ("DEPENDENCY", ["Could not resolve some dependencies", "Possible cyclic dependencies"]),
        ("DUPLICATE-MODID", ["Multiple mods share the mod ID"]),
        ("MOD-LOAD-COMPILE", [
            "trying to start the mod", "trying to load assembly", "load the ModInfo",
            "source code mods failed to compile", "not in the mod's root folder",
            "Found both .cs and .dll", "Failed to run mod phase", "Failed to start system"
        ]),
        ("MISSING-ASSET", [
            "Unable to find texture", "Missing texture", "Could not find shape",
            "Failed to load asset", "Asset not found", "Sound file not found"
        ])
    ];

    private static readonly string[] SideLoadExceptions =
        ["ReflectionTypeLoadException", "TypeLoadException", "FileNotFoundException", "Loader exceptions"];

    private static readonly string[] SideLoadClientTokens =
        ["OpenTK", "Cairo", "Vintagestory.API.Client"];

    private static string ClassifyCategory(LogFindingSeverity severity, string message)
    {
        if (severity == LogFindingSeverity.Fatal) return "CRASH";
        if (ContainsAny(message, SideLoadExceptions) && ContainsAny(message, SideLoadClientTokens)) return "1.23-SIDE-LOAD";
        if (PatchLineCategoryRegex().IsMatch(message) || ContainsAny(message, "Failed loading patches file")) return "JSON-PATCH";

        foreach (var (category, markers) in CategoryRules)
        {
            if (ContainsAny(message, markers)) return category;
        }
        return "GENERAL";
    }

    private static LogFindingSeverity? MapSeverity(string level) => level.ToLowerInvariant() switch
    {
        "warning" => LogFindingSeverity.Warning,
        "error" => LogFindingSeverity.Error,
        "fatal" => LogFindingSeverity.Fatal,
        _ => null
    };

    private static bool IsTargetMatch(string? attributedModId, string? normalizedTarget) =>
        normalizedTarget is not null &&
        attributedModId is not null &&
        attributedModId.Equals(normalizedTarget, StringComparison.OrdinalIgnoreCase);

    private static void AddLoadedModsFromCsv(string csv, List<string> loadedModIds, HashSet<string> loadedModSet)
    {
        foreach (var raw in csv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var token = raw;
            var atIdx = token.IndexOf('@');
            if (atIdx > 0) token = token[..atIdx];
            if (!string.IsNullOrWhiteSpace(token) && loadedModSet.Add(token))
            {
                loadedModIds.Add(token);
            }
        }
    }

    private static int ExtractInt(Regex regex, string input)
    {
        var m = regex.Match(input);
        return m.Success && int.TryParse(m.Groups[1].Value, out var val) ? val : 0;
    }

    private static string ExtractCrashTimestamp(string blockText)
    {
        var m = CrashTimestampRegex().Match(blockText);
        return m.Success ? m.Groups["ts"].Value : "";
    }

    private static string SummarizeMessage(string message, int maxLen)
    {
        var compact = string.Join(" | ", message
            .Replace("\r", "")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Take(6));

        return compact.Length > maxLen ? compact[..maxLen] + "..." : compact;
    }

    private static string StripNonAlphaNum(string value)
    {
        var sb = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            if (char.IsLetterOrDigit(ch)) sb.Append(ch);
        }
        return sb.ToString();
    }

    [GeneratedRegex(@"^(?<ts>\d{1,2}\.\d{1,2}\.\d{4}\s+\d{2}:\d{2}:\d{2}(?:\.\d{3})?)\s+\[(?:(?:Server|Client)\s+)?(?<level>Fatal|Error|Warning|Notification|Event|StoryEvent|Debug|VerboseDebug|Audit|Chat|Build)\]\s?(?<msg>.*)$")]
    private static partial Regex LogHeaderRegex();

    [GeneratedRegex(@"Game Version:\s*(?<ver>.+)$", RegexOptions.IgnoreCase)]
    private static partial Regex GameVersionRegex();

    [GeneratedRegex(@"Server v(?<ver>[^,\s]+),", RegexOptions.IgnoreCase)]
    private static partial Regex ServerVersionRegex();

    [GeneratedRegex(@"Mods,\s*sorted by dependency:\s*(?<mods>.+)$", RegexOptions.IgnoreCase)]
    private static partial Regex ModsSortedRegex();

    [GeneratedRegex(@"Mod\s+(?<modid>[a-zA-Z0-9_.-]+)\s+is disabled because it is not compatible with the current side\s+\((?<side>\w+)\)", RegexOptions.IgnoreCase)]
    private static partial Regex SideDisabledRegex();

    [GeneratedRegex(@"JsonPatch Loader:\s*(?<summary>.+)$", RegexOptions.IgnoreCase)]
    private static partial Regex PatchLoaderSummaryRegex();

    [GeneratedRegex(@"(\d+)\s+patch(?:es)? applied", RegexOptions.IgnoreCase)]
    private static partial Regex AppliedCountRegex();

    [GeneratedRegex(@"(\d+)\s+files? not found", RegexOptions.IgnoreCase)]
    private static partial Regex NotFoundCountRegex();

    [GeneratedRegex(@"unmet conditions on\s+(\d+)\s+patch(?:es)?", RegexOptions.IgnoreCase)]
    private static partial Regex UnmetCountRegex();

    [GeneratedRegex(@"had errors on\s+(\d+)\s+patch(?:es)?", RegexOptions.IgnoreCase)]
    private static partial Regex PatchErrorCountRegex();

    [GeneratedRegex(@"^\[(?<mod>[^\]]+)\]\s+")]
    private static partial Regex ModLoggerPrefixRegex();

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_.+]*Exception\b")]
    private static partial Regex ExceptionTypeStartRegex();

    [GeneratedRegex(@"Critical error occurred in the following mods?:\s*(?<mods>[^\r\n]+)", RegexOptions.IgnoreCase)]
    private static partial Regex CrashModRegex();

    [GeneratedRegex(@"Involved Harmony IDs:\s*(?<ids>[^\r\n]+)", RegexOptions.IgnoreCase)]
    private static partial Regex CrashHarmonyIdsRegex();

    [GeneratedRegex(@"Patch\s+\d+\s+(?:\(target:\s*[^)]+\)\s+)?in\s+(?<domain>[a-z0-9_.-]+):[^\s]+", RegexOptions.IgnoreCase)]
    private static partial Regex PatchSourceRegex();

    [GeneratedRegex(@"Failed loading patches file\s+(?<domain>[a-z0-9_.-]+):", RegexOptions.IgnoreCase)]
    private static partial Regex PatchLoadFailRegex();

    [GeneratedRegex(@"Multiple mods share the mod ID '(?<modid>[^']+)'", RegexOptions.IgnoreCase)]
    private static partial Regex DuplicateModIdRegex();

    [GeneratedRegex(@"(?:Failed to run mod phase \w+ for mod|Failed to start system)\s+(?<sys>[^\s]+)", RegexOptions.IgnoreCase)]
    private static partial Regex ModPhaseFailRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9_.-])(?<domain>[a-z][a-z0-9_-]*):[a-zA-Z0-9_.-]+/[a-zA-Z0-9_./*-]+")]
    private static partial Regex AssetDomainRegex();

    [GeneratedRegex(@"\bat\s+(?<full>(?<ns>[A-Za-z_][A-Za-z0-9_]*)\.[A-Za-z0-9_.`<>+]+)\(")]
    private static partial Regex StackFrameRegex();

    [GeneratedRegex(@"Patch\s+\d+\s+(?:\(target:[^)]+\)\s+)?in\s+", RegexOptions.IgnoreCase)]
    private static partial Regex PatchLineCategoryRegex();

    [GeneratedRegex(@"(?:_|-|@)v?\d.*$", RegexOptions.IgnoreCase)]
    private static partial Regex VersionSuffixRegex();

    [GeneratedRegex(@"(?<ts>\d{1,2}\.\d{1,2}\.\d{4}\s+\d{2}:\d{2}:\d{2})")]
    private static partial Regex CrashTimestampRegex();
}
