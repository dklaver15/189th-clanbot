namespace ClanGuardBot.Services;

/// <summary>Name lookup over a cached dataset, shared by autocomplete and typed-in searches.</summary>
public static class GzwSearch
{
    /// <summary>
    /// Records matching every word of <paramref name="query"/>, name matches ahead of
    /// ones that only match on <see cref="IGzwRecord.Detail"/>. A blank query matches all.
    /// </summary>
    public static IEnumerable<T> Find<T>(IEnumerable<T> records, string query) where T : IGzwRecord
    {
        var needle = Normalize(query);
        var words = needle.Split(' ', StringSplitOptions.RemoveEmptyEntries);

        return records
            .Select(r => (Record: r, Score: Score(r, needle, words)))
            .Where(x => x.Score < int.MaxValue)
            .OrderBy(x => x.Score)
            .ThenBy(x => x.Record.Name, StringComparer.OrdinalIgnoreCase)
            .Select(x => x.Record);
    }

    /// <summary>The record picked from autocomplete (by id) or typed out in full, if there is one.</summary>
    public static T? Exact<T>(IReadOnlyList<T> records, string query) where T : class, IGzwRecord
    {
        var needle = Normalize(query);
        return records.FirstOrDefault(r => r.Id == query)
            ?? records.FirstOrDefault(r => Normalize(r.Name) == needle);
    }

    private static int Score(IGzwRecord record, string needle, string[] words)
    {
        var name = Normalize(record.Name);
        if (name.StartsWith(needle, StringComparison.Ordinal)) return 0;
        if (words.All(name.Contains)) return 1;

        var all = name + " " + Normalize(record.Detail);
        return words.All(all.Contains) ? 2 : int.MaxValue;
    }

    // The wiki mixes curly and straight apostrophes, and nobody types either reliably.
    private static string Normalize(string s) =>
        s.Trim().ToLowerInvariant().Replace("’", "").Replace("'", "");
}
