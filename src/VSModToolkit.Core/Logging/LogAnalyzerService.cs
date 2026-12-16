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

    public LogAnalysisReport AnalyzeLogs(
        string logPath,
        string? targetModId = null,
        bool includeWarnings = true)
    {
        if (string.IsNullOrWhiteSpace(logPath))
        {
            throw new InvalidOperationException("logPath must not be empty.");
        }

        var fullPath = Path.GetFullPath(logPath.Trim());
        var files = ResolveLogFiles(fullPath);
        if (files.Count == 0)
        {
            throw new InvalidOperationException($"No .log files found at '{fullPath}'.");
        }

        var normalizedTarget = string.IsNullOrWhiteSpace(targetModId) ? null : targetModId.Trim().ToLowerInvariant();
        var filesParsed = files.Select(Path.GetFileName).Where(n => n is not null).Cast<string>().ToList();

        string? gameVersion = null;
        var loadedModIds = new List<string>();
        var loadedModSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var disabledMods = new List<DisabledModEntry>();
        JsonPatchLoaderSummary? patchSummary = null;

        bool tagsLocked = false;
        bool assetsFinalized = false;
        bool serverRunning = false;
        bool clientLevelFinalized = false;
        bool clientLoginRequired = false;

        var rawEntriesByFile = new List<(string FileName, List<RawLogEntry> Entries)>();
        var crashBlocks = new List<(string FileName, int Line, string Content)>();

        foreach (var file in files)
        {
            var fileName = Path.GetFileName(file);
            if (fileName.Contains("crash", StringComparison.OrdinalIgnoreCase))
            {
                var lines = ReadAllLinesShared(file);
                ParseCrashFile(fileName, lines, ref gameVersion, loadedModIds, loadedModSet, crashBlocks);
                continue;
            }

            var entries = StreamAndExtractStandardEntries(
                fileName,
                file,
                ref gameVersion,
                loadedModIds,
                loadedModSet,
                disabledMods,
                ref patchSummary,
                ref tagsLocked,
                ref assetsFinalized,
                ref serverRunning,
                ref clientLevelFinalized,
                ref clientLoginRequired);
            rawEntriesByFile.Add((fileName, entries));
        }

        var findings = new List<LogFinding>();
        int crashCount = 0;

        foreach (var (fileName, lineNum, blockText) in crashBlocks)
        {
            crashCount++;
            var attributed = AttributeCrashBlock(blockText, loadedModSet, normalizedTarget);
            var isTarget = IsTargetMatch(attributed, normalizedTarget);
            findings.Add(new LogFinding(
                LogFindingSeverity.Fatal,
                "CRASH",
                attributed,
                isTarget,
                fileName,
                lineNum,
                ExtractCrashTimestamp(blockText),
                SummarizeMessage(blockText, 450)));
        }

        var seenFindings = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (_, entries) in rawEntriesByFile)
        {
            var coalesced = CoalesceTwoPartErrors(entries);
            foreach (var entry in coalesced)
            {
                var severity = MapSeverity(entry.Level);
                if (severity is null)
                {
                    continue;
                }

                if (severity == LogFindingSeverity.Warning && !includeWarnings)
                {
                    continue;
                }

                var summaryMsg = SummarizeMessage(entry.Message, 450);
                var dedupKey = $"{entry.Timestamp}|{severity.Value}|{summaryMsg}";
                if (!seenFindings.Add(dedupKey))
                {
                    continue;
                }

                if (severity == LogFindingSeverity.Fatal)
                {
                    crashCount++;
                }

                var attributed = AttributeStandardEntry(entry.Message, loadedModSet, normalizedTarget);
                var category = ClassifyCategory(severity.Value, entry.Message);
                var isTarget = IsTargetMatch(attributed, normalizedTarget);

                findings.Add(new LogFinding(
                    severity.Value,
                    category,
                    attributed,
                    isTarget,
                    entry.LogFile,
                    entry.Line,
                    entry.Timestamp,
                    summaryMsg));
            }
        }

        if (includeWarnings && normalizedTarget is not null)
        {
            foreach (var disabled in disabledMods.Where(d => d.ModId.Equals(normalizedTarget, StringComparison.OrdinalIgnoreCase)))
            {
                findings.Add(new LogFinding(
                    LogFindingSeverity.Warning,
                    "SIDE-DISABLED",
                    disabled.ModId,
                    IsTargetMod: true,
                    disabled.LogFile,
                    disabled.Line,
                    "",
                    $"Mod '{disabled.ModId}' was disabled because it is not compatible with side '{disabled.Side}'."));
            }
        }

        var sortedFindings = findings
            .OrderByDescending(f => f.IsTargetMod)
            .ThenByDescending(f => f.Severity)
            .ThenBy(f => f.LogFile, StringComparer.OrdinalIgnoreCase)
            .ThenBy(f => f.Line)
            .ToList();

        int totalErrors = sortedFindings.Count(f => f.Severity is LogFindingSeverity.Error or LogFindingSeverity.Fatal);
        int totalWarnings = sortedFindings.Count(f => f.Severity == LogFindingSeverity.Warning);
        int targetErrors = sortedFindings.Count(f => f.IsTargetMod && f.Severity is LogFindingSeverity.Error or LogFindingSeverity.Fatal);
        int targetWarnings = sortedFindings.Count(f => f.IsTargetMod && f.Severity == LogFindingSeverity.Warning);
        int bgErrors = totalErrors - targetErrors;
        int bgWarnings = totalWarnings - targetWarnings;

        return new LogAnalysisReport(
            AnalyzedPath: fullPath,
            FilesParsed: filesParsed,
            GameVersion: gameVersion,
            TargetModId: normalizedTarget,
            LoadedModIds: loadedModIds,
            DisabledMods: disabledMods,
            PatchSummary: patchSummary,
            Milestones: new SmokeMilestones(
                TagsRegistriesLocked: tagsLocked,
                ServerAssetsFinalized: assetsFinalized,
                ServerRunning: serverRunning,
                ClientLevelFinalized: clientLevelFinalized,
                ClientLoginRequired: clientLoginRequired),
            Findings: sortedFindings,
            TotalErrorCount: totalErrors,
            TotalWarningCount: totalWarnings,
            TargetModErrorCount: targetErrors,
            TargetModWarningCount: targetWarnings,
            BackgroundErrorCount: bgErrors,
            BackgroundWarningCount: bgWarnings,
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

    private static List<RawLogEntry> StreamAndExtractStandardEntries(
        string fileName,
        string path,
        ref string? gameVersion,
        List<string> loadedModIds,
        HashSet<string> loadedModSet,
        List<DisabledModEntry> disabledMods,
        ref JsonPatchLoaderSummary? patchSummary,
        ref bool tagsLocked,
        ref bool assetsFinalized,
        ref bool serverRunning,
        ref bool clientLevelFinalized,
        ref bool clientLoginRequired)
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
                if (current is not null && currentMsg is not null)
                {
                    var completed = current with { Message = currentMsg.ToString() };
                    ExtractMetadata(
                        completed,
                        ref gameVersion,
                        loadedModIds,
                        loadedModSet,
                        disabledMods,
                        ref patchSummary,
                        ref tagsLocked,
                        ref assetsFinalized,
                        ref serverRunning,
                        ref clientLevelFinalized,
                        ref clientLoginRequired);
                    if (!currentIsDebug)
                    {
                        retained.Add(completed);
                    }
                }

                var level = match.Groups["level"].Value;
                currentIsDebug = level.Equals("Debug", StringComparison.OrdinalIgnoreCase) ||
                                 level.Equals("VerboseDebug", StringComparison.OrdinalIgnoreCase);
                current = new RawLogEntry(
                    fileName,
                    lineNumber,
                    match.Groups["ts"].Value,
                    level,
                    "");
                currentMsg = new StringBuilder(match.Groups["msg"].Value);
            }
            else if (current is not null && currentMsg is not null)
            {
                if (!currentIsDebug || currentMsg.Length < 1024)
                {
                    currentMsg.Append('\n').Append(line);
                }
            }
        }

        if (current is not null && currentMsg is not null)
        {
            var completed = current with { Message = currentMsg.ToString() };
            ExtractMetadata(
                completed,
                ref gameVersion,
                loadedModIds,
                loadedModSet,
                disabledMods,
                ref patchSummary,
                ref tagsLocked,
                ref assetsFinalized,
                ref serverRunning,
                ref clientLevelFinalized,
                ref clientLoginRequired);
            if (!currentIsDebug)
            {
                retained.Add(completed);
            }
        }

        return retained;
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

    private static void ExtractMetadata(
        RawLogEntry entry,
        ref string? gameVersion,
        List<string> loadedModIds,
        HashSet<string> loadedModSet,
        List<DisabledModEntry> disabledMods,
        ref JsonPatchLoaderSummary? patchSummary,
        ref bool tagsLocked,
        ref bool assetsFinalized,
        ref bool serverRunning,
        ref bool clientLevelFinalized,
        ref bool clientLoginRequired)
    {
        var msg = entry.Message;

        if (gameVersion is null)
        {
            var gvMatch = GameVersionRegex().Match(msg);
            if (gvMatch.Success)
            {
                gameVersion = gvMatch.Groups["ver"].Value.Trim();
            }
            else
            {
                var srvVerMatch = ServerVersionRegex().Match(msg);
                if (srvVerMatch.Success)
                {
                    gameVersion = srvVerMatch.Groups["ver"].Value.Trim();
                }
            }
        }

        var sortedMatch = ModsSortedRegex().Match(msg);
        if (sortedMatch.Success)
        {
            AddLoadedModsFromCsv(sortedMatch.Groups["mods"].Value, loadedModIds, loadedModSet);
        }

        var disabledMatch = SideDisabledRegex().Match(msg);
        if (disabledMatch.Success)
        {
            disabledMods.Add(new DisabledModEntry(
                disabledMatch.Groups["modid"].Value.Trim(),
                disabledMatch.Groups["side"].Value.Trim(),
                entry.LogFile,
                entry.Line));
        }

        var patchMatch = PatchLoaderSummaryRegex().Match(msg);
        if (patchMatch.Success)
        {
            var raw = patchMatch.Groups["summary"].Value.Trim();
            int applied = ExtractInt(AppliedCountRegex(), raw);
            int notFound = ExtractInt(NotFoundCountRegex(), raw);
            int unmet = ExtractInt(UnmetCountRegex(), raw);
            int errors = ExtractInt(PatchErrorCountRegex(), raw);
            patchSummary = new JsonPatchLoaderSummary(applied, notFound, unmet, errors, raw);
        }

        if (msg.Contains("Tags registries are now locked.", StringComparison.OrdinalIgnoreCase))
        {
            tagsLocked = true;
        }

        if (msg.Contains("Server assets loaded, parsed, registered and finalized", StringComparison.OrdinalIgnoreCase))
        {
            assetsFinalized = true;
        }

        if (msg.Contains("Dedicated Server now running", StringComparison.OrdinalIgnoreCase) ||
            msg.Contains("Singleplayer Server now running", StringComparison.OrdinalIgnoreCase) ||
            msg.Contains("Threaded Server now running", StringComparison.OrdinalIgnoreCase))
        {
            serverRunning = true;
        }

        if (msg.Contains("Received level finalize", StringComparison.OrdinalIgnoreCase))
        {
            clientLevelFinalized = true;
        }

        if (msg.Contains("Cached session key is invalid, require login", StringComparison.OrdinalIgnoreCase) ||
            msg.Contains("Server validation response: Bad", StringComparison.OrdinalIgnoreCase))
        {
            clientLoginRequired = true;
        }
    }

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
            var curSev = MapSeverity(cur.Level);
            if (curSev is LogFindingSeverity.Error or LogFindingSeverity.Fatal &&
                cur.Message.TrimEnd().EndsWith(':'))
            {
                // Skip interleaved Debug/VerboseDebug entries (common in *-debug.log) when looking for the exception part.
                int nextIdx = i + 1;
                while (nextIdx < entries.Count &&
                       (entries[nextIdx].Level.Equals("Debug", StringComparison.OrdinalIgnoreCase) ||
                        entries[nextIdx].Level.Equals("VerboseDebug", StringComparison.OrdinalIgnoreCase)))
                {
                    nextIdx++;
                }

                if (nextIdx < entries.Count)
                {
                    var next = entries[nextIdx];
                    if (string.Equals(cur.Level, next.Level, StringComparison.OrdinalIgnoreCase) &&
                        SameOrCompatibleModPrefix(cur.Message, next.Message) &&
                        LooksLikeExceptionPayload(StripModPrefix(next.Message)))
                    {
                        var combinedMsg = cur.Message.TrimEnd() + " " + StripModPrefix(next.Message).TrimStart();
                        result.Add(cur with { Message = combinedMsg });
                        consumed.Add(nextIdx);
                        continue;
                    }
                }
            }

            result.Add(cur);
        }

        return result;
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

    private static string? AttributeCrashBlock(string blockText, HashSet<string> loadedModSet, string? normalizedTarget)
    {
        var critMatch = CrashModRegex().Match(blockText);
        if (critMatch.Success)
        {
            var mods = critMatch.Groups["mods"].Value
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(m => NormalizeModToken(m, loadedModSet))
                .Where(m => !string.IsNullOrWhiteSpace(m))
                .ToList();

            if (normalizedTarget is not null && mods.Any(m => m.Equals(normalizedTarget, StringComparison.OrdinalIgnoreCase)))
            {
                return normalizedTarget;
            }

            var nonVanilla = mods.FirstOrDefault(m => !VanillaDomains.Contains(m));
            if (nonVanilla is not null)
            {
                return nonVanilla;
            }

            if (mods.Count > 0)
            {
                return mods[0];
            }
        }

        var harmonyMatch = CrashHarmonyIdsRegex().Match(blockText);
        if (harmonyMatch.Success)
        {
            var ids = harmonyMatch.Groups["ids"].Value
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (var id in ids)
            {
                var matched = MatchHarmonyIdToMod(id, loadedModSet);
                if (matched is not null)
                {
                    return matched;
                }
            }

            if (ids.Length > 0)
            {
                return ids[0].ToLowerInvariant();
            }
        }

        return AttributeFromStackTrace(blockText, loadedModSet);
    }

    private static string? AttributeStandardEntry(string message, HashSet<string> loadedModSet, string? normalizedTarget)
    {
        // 1. ModLogger bracket prefix: [modid] or [modfile_1.0.0.zip] (skip non-mod engine subsystem tags like [WorldGen])
        var modPrefix = ModLoggerPrefixRegex().Match(message);
        if (modPrefix.Success)
        {
            var rawTag = modPrefix.Groups["mod"].Value.Trim();
            if (!NonModLogTags.Contains(rawTag))
            {
                var normalized = NormalizeModToken(rawTag, loadedModSet);
                bool looksLikeArchive = rawTag.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ||
                                        rawTag.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
                                        rawTag.EndsWith(".cs", StringComparison.OrdinalIgnoreCase);
                if (loadedModSet.Count == 0 || loadedModSet.Contains(normalized) || looksLikeArchive)
                {
                    return normalized;
                }
            }
        }

        // 2. CrashReporter inline fatal dump
        if (message.Contains("Critical error occurred", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("Involved Harmony IDs:", StringComparison.OrdinalIgnoreCase))
        {
            var crashAttr = AttributeCrashBlock(message, loadedModSet, normalizedTarget);
            if (crashAttr is not null) return crashAttr;
        }

        // 3. ModJsonPatchLoader source domain ("in <domain>:patches/..." or "Failed loading patches file <domain>:...")
        var patchInMatch = PatchSourceRegex().Match(message);
        if (patchInMatch.Success)
        {
            var domain = patchInMatch.Groups["domain"].Value.Trim().ToLowerInvariant();
            if (!VanillaDomains.Contains(domain))
            {
                return domain;
            }
        }

        var patchFileMatch = PatchLoadFailRegex().Match(message);
        if (patchFileMatch.Success)
        {
            var domain = patchFileMatch.Groups["domain"].Value.Trim().ToLowerInvariant();
            if (!VanillaDomains.Contains(domain))
            {
                return domain;
            }
        }

        // 4. Explicit ModLoader lifecycle messages
        var dupMatch = DuplicateModIdRegex().Match(message);
        if (dupMatch.Success)
        {
            return dupMatch.Groups["modid"].Value.Trim().ToLowerInvariant();
        }

        var phaseFailMatch = ModPhaseFailRegex().Match(message);
        if (phaseFailMatch.Success)
        {
            var matched = MatchNamespaceToMod(phaseFailMatch.Groups["sys"].Value, loadedModSet);
            if (matched is not null) return matched;
        }

        // 5. Stack trace / assembly namespace match (two-pass: loaded mods first)
        var stackAttr = AttributeFromStackTrace(message, loadedModSet);
        if (stackAttr is not null)
        {
            return stackAttr;
        }

        // 6. Missing asset / domain:path/subpath token in message (requires '/' to avoid host:port / line:42)
        foreach (Match assetMatch in AssetDomainRegex().Matches(message))
        {
            var domain = assetMatch.Groups["domain"].Value.Trim().ToLowerInvariant();
            if (!VanillaDomains.Contains(domain) &&
                !NonModUriSchemes.Contains(domain) &&
                domain.Length > 1)
            {
                return domain;
            }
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
        {
            return token.ToLowerInvariant();
        }

        foreach (var known in loadedModSet.OrderByDescending(k => k.Length))
        {
            if (token.StartsWith(known + "_", StringComparison.OrdinalIgnoreCase) ||
                token.StartsWith(known + "-", StringComparison.OrdinalIgnoreCase) ||
                token.StartsWith(known + ".", StringComparison.OrdinalIgnoreCase))
            {
                return known.ToLowerInvariant();
            }
        }

        var stripped = VersionSuffixRegex().Replace(token, "");
        return (string.IsNullOrWhiteSpace(stripped) ? token : stripped).ToLowerInvariant();
    }

    private static string ClassifyCategory(LogFindingSeverity severity, string message)
    {
        if (severity == LogFindingSeverity.Fatal)
        {
            return "CRASH";
        }

        if ((message.Contains("ReflectionTypeLoadException", StringComparison.OrdinalIgnoreCase) ||
             message.Contains("TypeLoadException", StringComparison.OrdinalIgnoreCase) ||
             message.Contains("FileNotFoundException", StringComparison.OrdinalIgnoreCase) ||
             message.Contains("Loader exceptions", StringComparison.OrdinalIgnoreCase)) &&
            (message.Contains("OpenTK", StringComparison.OrdinalIgnoreCase) ||
             message.Contains("Cairo", StringComparison.OrdinalIgnoreCase) ||
             message.Contains("Vintagestory.API.Client", StringComparison.OrdinalIgnoreCase)))
        {
            return "1.23-SIDE-LOAD";
        }

        if (message.Contains("HarmonyException", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("HarmonyLib", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("Involved Harmony IDs", StringComparison.OrdinalIgnoreCase))
        {
            return "HARMONY-ERROR";
        }

        if (PatchLineCategoryRegex().IsMatch(message) ||
            message.Contains("Failed loading patches file", StringComparison.OrdinalIgnoreCase))
        {
            return "JSON-PATCH";
        }

        if (message.Contains("Could not resolve some dependencies", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("Possible cyclic dependencies", StringComparison.OrdinalIgnoreCase))
        {
            return "DEPENDENCY";
        }

        if (message.Contains("Multiple mods share the mod ID", StringComparison.OrdinalIgnoreCase))
        {
            return "DUPLICATE-MODID";
        }

        if (message.Contains("trying to start the mod", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("trying to load assembly", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("load the ModInfo", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("source code mods failed to compile", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("not in the mod's root folder", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("Found both .cs and .dll", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("Failed to run mod phase", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("Failed to start system", StringComparison.OrdinalIgnoreCase))
        {
            return "MOD-LOAD-COMPILE";
        }

        if (message.Contains("Unable to find texture", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("Missing texture", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("Could not find shape", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("Failed to load asset", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("Asset not found", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("Sound file not found", StringComparison.OrdinalIgnoreCase))
        {
            return "MISSING-ASSET";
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
