using System.Text.RegularExpressions;

namespace ClanGuardBot.Services;

/// <summary>Works out which map region a key or task belongs to from its wiki text.</summary>
public static partial class GzwRegions
{
    // Places the wiki puts inside a region, for keys that only name the place.
    private static readonly Dictionary<string, string> Places = new()
    {
        ["Sunset Chalet"] = "Hunter's Paradise",
        ["Ban Phouphienge"] = "Hunter's Paradise",
    };

    /// <summary>
    /// The key's region. Its name is checked before its description, because a few
    /// wiki descriptions name a different town from the key itself.
    /// </summary>
    public static GzwRegion? ForKey(GzwKey key, IReadOnlyList<GzwRegion> regions) =>
        new[] { key.Name, key.Town, key.Usage }
            .Select(text => Find(text, regions).FirstOrDefault())
            .FirstOrDefault(region => region is not null);

    public static List<GzwKey> KeysIn(GzwRegion region, IEnumerable<GzwKey> keys, IReadOnlyList<GzwRegion> regions) =>
        keys.Where(k => ForKey(k, regions) == region).ToList();

    public static List<GzwTask> TasksIn(GzwRegion region, IEnumerable<GzwTask> tasks, IReadOnlyList<GzwRegion> regions) =>
        tasks.Where(t => Find(t.Location, regions).Contains(region)).ToList();

    /// <summary>Every region named in the text. "Pha Lang Airfield" doesn't also count as "Pha Lang".</summary>
    internal static List<GzwRegion> Find(string? text, IReadOnlyList<GzwRegion> regions)
    {
        var found = new List<GzwRegion>();
        if (string.IsNullOrWhiteSpace(text)) return found;

        text = text.Replace('’', '\'');
        foreach (var (place, region) in Places)
            text = text.Replace(place, region, StringComparison.OrdinalIgnoreCase);

        foreach (var region in regions.OrderByDescending(r => r.Name.Length))
        {
            var rest = text.Replace(region.Name, "|", StringComparison.OrdinalIgnoreCase);
            if (rest == text) continue;
            found.Add(region);
            text = rest;
        }
        return found;
    }

    /// <summary>
    /// Link to the region's map, or null. The API gives one image per region, and
    /// for some it's a screenshot or a key icon rather than a map.
    /// </summary>
    public static string? MapUrl(GzwRegion region) => MapUrl(region.Image);

    /// <summary>Link to the whole island's map.</summary>
    public static string IslandMapUrl(IEnumerable<GzwPage>? pages) =>
        MapUrl(pages?.FirstOrDefault(p => p.Id == "lamang-island")?.Image) ?? DefaultIslandMapUrl;

    private const string DefaultIslandMapUrl =
        "https://static.wikia.nocookie.net/gray-zone-warfare/images/1/1b/Lamang_Island_Map.jpg/revision/latest/scale-to-width-down/3000";

    // The cb value changes with each upload. Keeping it gives a replaced map a new
    // link, so Discord doesn't go on showing its cached copy of the old one.
    private static string? MapUrl(string? image)
    {
        var match = MapImage().Match(image ?? "");
        return match.Success
            ? $"{match.Groups["file"].Value}/revision/latest/scale-to-width-down/3000{match.Groups["version"].Value}"
            : null;
    }

    [GeneratedRegex(@"^(?<file>https://static\.wikia\.nocookie\.net/[^?]*_(?:Map|Overview)\.(?:png|jpg|webp))/revision/latest[^?]*(?<version>\?cb=\d+)?")]
    private static partial Regex MapImage();
}
