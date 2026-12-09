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

    public static void AnalyzeAsset(string relativeFilePath, JToken root, List<ValidationDiagnostic> diagnostics)
    {
        if (root is JObject obj)
        {
            CheckVariantExplosion(relativeFilePath, obj, diagnostics);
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

    private static void CheckVariantExplosion(string filePath, JObject obj, List<ValidationDiagnostic> diagnostics)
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
            if (g["states"] is JArray states && states.Count > 0)
            {
                if (combinations > VariantExplosionThreshold / Math.Max(1, states.Count))
                {
                    combinations = long.MaxValue;
                    overflowed = true;
                    break;
                }
                combinations *= states.Count;
            }
        }

        if (overflowed || combinations > VariantExplosionThreshold)
        {
            var countLabel = overflowed ? $">{VariantExplosionThreshold:N0}" : $"{combinations:N0}";
            diagnostics.Add(new ValidationDiagnostic(
                "VARIANT-EXPLOSION",
                ValidationSeverity.Warning,
                filePath,
                (groups as IJsonLineInfo)?.HasLineInfo() == true ? ((IJsonLineInfo)groups).LineNumber : null,
                $"variantgroups expands to {countLabel} combinations (threshold {VariantExplosionThreshold:N0}), risking severe load time and memory bloat.",
                "Add 'skipVariants' / 'allowedVariants' or split independent behaviors into BlockEntity attributes."));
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
