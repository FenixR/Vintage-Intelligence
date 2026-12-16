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
                    var keys = byTypeObj.Properties().ToList();
                    for (int j = 1; j < keys.Count; j++)
                    {
                        var laterProp = keys[j];
                        for (int i = 0; i < j; i++)
                        {
                            var earlierProp = keys[i];
                            if (DoesPatternSubsume(earlierProp.Name, laterProp.Name))
                            {
                                var line = (laterProp as IJsonLineInfo)?.HasLineInfo() == true
                                    ? ((IJsonLineInfo)laterProp).LineNumber
                                    : (int?)null;
                                diagnostics.Add(new ValidationDiagnostic(
                                    "UNREACHABLE-BYTYPE-BRANCH",
                                    ValidationSeverity.Error,
                                    filePath,
                                    line,
                                    $"In '{prop.Name}', key '{laterProp.Name}' is shadowed by earlier broader key '{earlierProp.Name}' (first-match wins).",
                                    $"Move '{laterProp.Name}' above '{earlierProp.Name}' so the narrower pattern matches first."));
                                break;
                            }
                        }
                    }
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

        long combinations = 1;
        bool overflowed = false;
        foreach (var g in groups.OfType<JObject>())
        {
            int groupStates = 0;

            var statesProp = g.Properties().FirstOrDefault(p => p.Name.Equals("states", StringComparison.OrdinalIgnoreCase));
            if (statesProp?.Value is JArray states)
            {
                groupStates += states.Count;
            }

            if (resolveWorldPropertyVariantCount is not null)
            {
                var lfpProp = g.Properties().FirstOrDefault(p => p.Name.Equals("loadFromProperties", StringComparison.OrdinalIgnoreCase));
                if (lfpProp?.Value is JValue { Type: JTokenType.String } lfpVal && !string.IsNullOrWhiteSpace(lfpVal.Value<string>()))
                {
                    groupStates += Math.Max(0, resolveWorldPropertyVariantCount(lfpVal.Value<string>()!));
                }

                var lfpcProp = g.Properties().FirstOrDefault(p => p.Name.Equals("loadFromPropertiesCombine", StringComparison.OrdinalIgnoreCase));
                if (lfpcProp?.Value is JArray lfpcArr)
                {
                    foreach (var item in lfpcArr.OfType<JValue>().Where(v => v.Type == JTokenType.String))
                    {
                        var refStr = item.Value<string>();
                        if (!string.IsNullOrWhiteSpace(refStr))
                        {
                            groupStates += Math.Max(0, resolveWorldPropertyVariantCount(refStr));
                        }
                    }
                }
            }

            if (groupStates <= 0)
            {
                continue;
            }

            var combineStr = g.Properties()
                .FirstOrDefault(p => p.Name.Equals("combine", StringComparison.OrdinalIgnoreCase))
                ?.Value?.ToString();

            if (string.Equals(combineStr, "Add", StringComparison.OrdinalIgnoreCase))
            {
                if (combinations > long.MaxValue - groupStates)
                {
                    combinations = long.MaxValue;
                    overflowed = true;
                    break;
                }
                combinations += groupStates;
            }
            else
            {
                if (combinations > VariantExplosionThreshold / Math.Max(1, groupStates))
                {
                    combinations = long.MaxValue;
                    overflowed = true;
                    break;
                }
                combinations *= groupStates;
            }
        }

        if (overflowed || combinations > VariantExplosionThreshold)
        {
            var hasAllowed = obj.Properties().Any(p =>
                p.Name.Equals("allowedVariants", StringComparison.OrdinalIgnoreCase) &&
                p.Value is JArray { Count: > 0 });
            var hasSkip = obj.Properties().Any(p =>
                p.Name.Equals("skipVariants", StringComparison.OrdinalIgnoreCase) &&
                p.Value is JArray { Count: > 0 });

            var countLabel = overflowed ? $">{VariantExplosionThreshold:N0}" : $"{combinations:N0}";
            var suggestion = (hasAllowed || hasSkip)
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
    }

    private static bool IsAllStars(string s)
    {
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] != '*') return false;
        }
        return s.Length > 0;
    }

    private static bool GlobMatchIgnoreCase(string needle, string haystack)
    {
        int n = 0, h = 0, starIdx = -1, matchIdx = -1;
        int nLen = needle.Length, hLen = haystack.Length;

        while (h < hLen)
        {
            if (n < nLen)
            {
                char c = needle[n];
                if (c == '*')
                {
                    starIdx = n;
                    matchIdx = h;
                    while (n < nLen && needle[n] == '*') n++;
                    if (n == nLen) return true;
                    continue;
                }

                if (char.ToUpperInvariant(c) == char.ToUpperInvariant(haystack[h]))
                {
                    n++;
                    h++;
                    continue;
                }
            }

            if (starIdx >= 0)
            {
                n = starIdx + 1;
                h = ++matchIdx;
                continue;
            }

            return false;
        }

        while (n < nLen && needle[n] == '*') n++;
        return n == nLen;
    }
}
