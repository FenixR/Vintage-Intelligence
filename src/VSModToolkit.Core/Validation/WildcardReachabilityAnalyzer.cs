using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace VSModToolkit.Core.Validation;

public static class WildcardReachabilityAnalyzer
{
    private const long VariantExplosionThreshold = 10_000;

    /// <summary>
    /// Exact language inclusion check L(later) subseteq L(earlier) for Vintage Story WildcardUtil patterns.
    /// </summary>
    public static bool DoesPatternSubsume(string earlier, string later)
    {
        if (string.IsNullOrEmpty(earlier))
        {
            return false;
        }

        if (IsAllStars(earlier))
        {
            return true;
        }

        if (string.IsNullOrEmpty(later))
        {
            return false;
        }

        if (earlier[0] == '@' || later[0] == '@')
        {
            return string.Equals(earlier, later, StringComparison.Ordinal);
        }

        var sentinel = earlier.Contains('\uFFFF') ? '\uFFFE' : '\uFFFF';
        var sentinelizedLater = later.Replace('*', sentinel);
        return GlobMatchIgnoreCase(earlier, sentinelizedLater);
    }

    public static void AnalyzeAsset(
        string relativeFilePath,
        JToken root,
        List<ValidationDiagnostic> diagnostics,
        Func<string, int>? resolveWorldPropertyVariantCount = null)
    {
        if (root is JObject obj)
        {
            CheckVariantExplosion(relativeFilePath, obj, diagnostics, resolveWorldPropertyVariantCount);
        }

        VisitByTypeObjects(relativeFilePath, root, diagnostics);
    }

    private static void VisitByTypeObjects(string filePath, JToken token, List<ValidationDiagnostic> diagnostics)
    {
        if (token is JObject obj)
        {
            foreach (var prop in obj.Properties())
            {
                if (prop.Name.Length > "byType".Length &&
                    prop.Name.EndsWith("byType", StringComparison.OrdinalIgnoreCase) &&
                    prop.Value is JObject byTypeObj)
                {
                    CheckShadowedByTypeKeys(filePath, prop.Name, byTypeObj, diagnostics);
                }

                VisitByTypeObjects(filePath, prop.Value, diagnostics);
            }
        }
        else if (token is JArray arr)
        {
            foreach (var item in arr)
            {
                VisitByTypeObjects(filePath, item, diagnostics);
            }
        }
    }

    private static void CheckShadowedByTypeKeys(string filePath, string propName, JObject byTypeObj, List<ValidationDiagnostic> diagnostics)
    {
        var keys = byTypeObj.Properties().ToList();
        for (int j = 1; j < keys.Count; j++)
        {
            var laterProp = keys[j];
            var shadow = keys.Take(j).FirstOrDefault(earlier => DoesPatternSubsume(earlier.Name, laterProp.Name));
            if (shadow is null) continue;

            var line = (laterProp as IJsonLineInfo)?.HasLineInfo() == true
                ? ((IJsonLineInfo)laterProp).LineNumber
                : (int?)null;
            diagnostics.Add(new ValidationDiagnostic(
                "UNREACHABLE-BYTYPE-BRANCH",
                ValidationSeverity.Error,
                filePath,
                line,
                $"In '{propName}', key '{laterProp.Name}' is shadowed by earlier broader key '{shadow.Name}' (first-match wins).",
                $"Move '{laterProp.Name}' above '{shadow.Name}' so the narrower pattern matches first."));
        }
    }

    private static void CheckVariantExplosion(
        string filePath,
        JObject obj,
        List<ValidationDiagnostic> diagnostics,
        Func<string, int>? resolveWorldPropertyVariantCount)
    {
        var vgProp = obj.Properties().FirstOrDefault(p => p.Name.Equals("variantgroups", StringComparison.OrdinalIgnoreCase));
        if (vgProp?.Value is not JArray groups || groups.Count == 0)
        {
            return;
        }

        var (combinations, overflowed) = ComputeVariantCombinations(groups, resolveWorldPropertyVariantCount);
        if (!overflowed && combinations <= VariantExplosionThreshold)
        {
            return;
        }

        var hasFilter = HasNonEmptyArrayProp(obj, "allowedVariants") || HasNonEmptyArrayProp(obj, "skipVariants");
        var countLabel = overflowed ? $">{VariantExplosionThreshold:N0}" : $"{combinations:N0}";
        var suggestion = hasFilter
            ? "Raw variantgroups cartesian product still expands before filtering; narrow 'allowedVariants'/'skipVariants', trim unused group states/loadFromProperties, or move orthogonal states into BlockEntity attributes."
            : "Add 'skipVariants' / 'allowedVariants' or split independent behaviors into BlockEntity attributes.";
        diagnostics.Add(new ValidationDiagnostic(
            "VARIANT-EXPLOSION",
            ValidationSeverity.Warning,
            filePath,
            (groups as IJsonLineInfo)?.HasLineInfo() == true ? ((IJsonLineInfo)groups).LineNumber : null,
            $"variantgroups expands to {countLabel} combinations (threshold {VariantExplosionThreshold:N0}), risking severe load time and memory bloat.",
            suggestion));
    }

    private static (long Combinations, bool Overflowed) ComputeVariantCombinations(
        JArray groups,
        Func<string, int>? resolveWorldPropertyVariantCount)
    {
        long combinations = 1;
        foreach (var g in groups.OfType<JObject>())
        {
            int groupStates = CountVariantGroupStates(g, resolveWorldPropertyVariantCount);
            if (groupStates <= 0) continue;

            var combineStr = g.Properties()
                .FirstOrDefault(p => p.Name.Equals("combine", StringComparison.OrdinalIgnoreCase))
                ?.Value?.ToString();

            var isAdd = string.Equals(combineStr, "Add", StringComparison.OrdinalIgnoreCase);
            if (isAdd ? combinations > long.MaxValue - groupStates : combinations > VariantExplosionThreshold / Math.Max(1, groupStates))
            {
                return (long.MaxValue, true);
            }
            combinations = isAdd ? combinations + groupStates : combinations * groupStates;
        }
        return (combinations, false);
    }

    internal static int CountVariantGroupStates(JObject g, Func<string, int>? resolveWorldPropertyVariantCount)
    {
        int count = g.Properties().FirstOrDefault(p => p.Name.Equals("states", StringComparison.OrdinalIgnoreCase))?.Value is JArray states
            ? states.Count
            : 0;

        if (resolveWorldPropertyVariantCount is null) return count;

        var lfp = g.Properties().FirstOrDefault(p => p.Name.Equals("loadFromProperties", StringComparison.OrdinalIgnoreCase))?.Value;
        if (lfp is JValue { Type: JTokenType.String } lfpVal && !string.IsNullOrWhiteSpace(lfpVal.Value<string>()))
            count += Math.Max(0, resolveWorldPropertyVariantCount(lfpVal.Value<string>()!));

        var lfpc = g.Properties().FirstOrDefault(p => p.Name.Equals("loadFromPropertiesCombine", StringComparison.OrdinalIgnoreCase))?.Value;
        if (lfpc is JArray lfpcArr)
        {
            foreach (var item in lfpcArr.OfType<JValue>().Where(v => v.Type == JTokenType.String))
            {
                var refStr = item.Value<string>();
                if (!string.IsNullOrWhiteSpace(refStr))
                    count += Math.Max(0, resolveWorldPropertyVariantCount(refStr));
            }
        }
        return count;
    }

    private static bool HasNonEmptyArrayProp(JObject obj, string name) =>
        obj.Properties().Any(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase) && p.Value is JArray { Count: > 0 });

    private static bool IsAllStars(string s)
    {
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] != '*') return false;
        }
        return s.Length > 0;
    }

    private static int SkipStars(string s, int start)
    {
        while (start < s.Length && s[start] == '*') start++;
        return start;
    }

    private static bool CharsMatchIgnoreCase(string needle, int n, char h) =>
        n < needle.Length && char.ToUpperInvariant(needle[n]) == char.ToUpperInvariant(h);

    private static bool GlobMatchIgnoreCase(string needle, string haystack)
    {
        int n = 0, h = 0, starIdx = -1, matchIdx = -1;
        int nLen = needle.Length, hLen = haystack.Length;

        while (h < hLen)
        {
            if (n < nLen && needle[n] == '*')
            {
                starIdx = n;
                matchIdx = h;
                n = SkipStars(needle, n);
                if (n == nLen) return true;
                continue;
            }

            if (CharsMatchIgnoreCase(needle, n, haystack[h]))
            {
                n++;
                h++;
                continue;
            }

            if (starIdx < 0) return false;
            n = starIdx + 1;
            h = ++matchIdx;
        }

        while (n < nLen && needle[n] == '*') n++;
        return n == nLen;
    }
}
