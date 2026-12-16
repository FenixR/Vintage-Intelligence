namespace VSModToolkit.Core;

public static class FuzzySuggester
{
    public static IReadOnlyList<string> Suggest(string? query, IEnumerable<string> candidates, int maxResults = 5)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return Array.Empty<string>();
        }

        var q = query.Trim().ToLowerInvariant();
        var scored = new List<(string Candidate, double Score)>();

        foreach (var candidate in candidates)
        {
            if (string.IsNullOrWhiteSpace(candidate)) continue;
            var lower = candidate.ToLowerInvariant();

            // Compare against both the full candidate and its short tail (after ':' / '/' / '.' / '+')
            var tail = ExtractTail(lower);
            var score = Math.Min(ScorePair(q, lower), ScorePair(q, tail));
            if (score <= 0.55)
            {
                scored.Add((candidate, score));
            }
        }

        return scored
            .OrderBy(x => x.Score)
            .ThenBy(x => x.Candidate.Length)
            .ThenBy(x => x.Candidate, StringComparer.OrdinalIgnoreCase)
            .Select(x => x.Candidate)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(maxResults)
            .ToList();
    }

    private static string ExtractTail(string s)
    {
        var trimmed = s.EndsWith(".json", StringComparison.Ordinal) ? s[..^5] : s;
        var sep = trimmed.LastIndexOfAny(['/', '\\', ':', '.', '+']);
        return sep >= 0 && sep + 1 < trimmed.Length ? trimmed[(sep + 1)..] : trimmed;
    }

    private static double ScorePair(string query, string target)
    {
        if (target == query) return 0.0;
        if (target.StartsWith(query, StringComparison.Ordinal)) return 0.05;
        if (target.Contains(query, StringComparison.Ordinal)) return 0.15;
        if (query.Contains(target, StringComparison.Ordinal) && target.Length >= 3) return 0.25;

        var maxLen = Math.Max(query.Length, target.Length);
        if (maxLen == 0) return 1.0;
        if (Math.Abs(query.Length - target.Length) > Math.Max(4, maxLen / 2)) return 1.0;

        var dist = Levenshtein(query, target);
        return (double)dist / maxLen;
    }

    private static int Levenshtein(string a, string b)
    {
        var prev = new int[b.Length + 1];
        var curr = new int[b.Length + 1];
        for (int j = 0; j <= b.Length; j++) prev[j] = j;

        for (int i = 1; i <= a.Length; i++)
        {
            curr[0] = i;
            for (int j = 1; j <= b.Length; j++)
            {
                var cost = a[i - 1] == b[j - 1] ? 0 : 1;
                curr[j] = Math.Min(Math.Min(curr[j - 1] + 1, prev[j] + 1), prev[j - 1] + cost);
            }
            (prev, curr) = (curr, prev);
        }

        return prev[b.Length];
    }
}
