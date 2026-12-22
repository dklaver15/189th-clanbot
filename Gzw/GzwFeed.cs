using System.Text;
using Discord;

namespace ClanGuardBot.Services;

/// <summary>The fields of any watched dataset that the feed shows or compares.</summary>
public sealed record GzwFeedRecord(
    string Id,
    string Name,
    string? Vendor = null,
    string? Location = null,
    string? Type = null,
    string? Caliber = null,
    string? Item = null,
    int? Rank = null,
    string? BuyPrice = null);

/// <summary>What a vendor last asked for an item.</summary>
public sealed record GzwOffer(int? Rank, string? Price);

/// <summary>
/// What the feed has seen so far. Ids are never dropped, so a record that goes
/// missing from one bad wiki scrape isn't announced as new when it comes back.
/// </summary>
public sealed record GzwFeedState(
    string Version,
    Dictionary<string, HashSet<string>> Seen,
    Dictionary<string, GzwOffer> Offers);

/// <summary>One heading of a feed post and its lines, already in Discord markdown.</summary>
public sealed record GzwFeedSection(string Title, IReadOnlyList<string> Lines);

/// <summary>Works out what's new between two versions of the wiki data, and the post about it.</summary>
public static class GzwFeed
{
    public const string StockDataset = "vendor_stock";

    /// <summary>The datasets watched and their headings, in the order they're shown.</summary>
    public static readonly IReadOnlyList<(string Dataset, string Title)> Watched =
    [
        ("tasks", "New tasks"),
        ("regions", "New regions"),
        ("bosses", "New bosses"),
        ("weapons", "New weapons"),
        ("ammo", "New ammo"),
        ("keys", "New keys"),
        (StockDataset, "New in vendor stock"),
        ("upcoming_content", "Upcoming content"),
    ];

    private const int MaxLinesPerSection = 10;
    private const int MaxDescription = 4096;

    /// <summary>
    /// Compares fresh data with what was seen before. A dataset seen for the first
    /// time only sets its baseline, so a first run reports nothing.
    /// </summary>
    public static (GzwFeedState State, List<GzwFeedSection> Sections) Compare(
        GzwFeedState? before, string version, IReadOnlyDictionary<string, IReadOnlyList<GzwFeedRecord>> data)
    {
        var seen = before?.Seen.ToDictionary(s => s.Key, s => s.Value.ToHashSet()) ?? new();
        var offers = before is null ? new Dictionary<string, GzwOffer>() : new(before.Offers);
        var sections = new List<GzwFeedSection>();

        foreach (var (dataset, title) in Watched)
        {
            if (!data.TryGetValue(dataset, out var records)) continue;

            if (seen.TryGetValue(dataset, out var known))
                AddSection(sections, title, records.Where(r => !known.Contains(r.Id)).Select(Describe));
            else
                seen[dataset] = known = new HashSet<string>();
            known.UnionWith(records.Select(r => r.Id));

            if (dataset == StockDataset) CompareOffers(offers, records, sections);
        }

        return (new GzwFeedState(version, seen, offers), sections);
    }

    private static void CompareOffers(
        Dictionary<string, GzwOffer> offers, IReadOnlyList<GzwFeedRecord> stock, List<GzwFeedSection> sections)
    {
        var prices = new List<string>();
        var ranks = new List<string>();
        foreach (var record in stock)
        {
            var old = offers.GetValueOrDefault(record.Id);
            var name = $"{GzwEmbeds.Escape(record.Item ?? record.Name)} ({GzwEmbeds.Escape(record.Vendor ?? "?")})";
            if (old?.Price is not null && record.BuyPrice is not null && old.Price != record.BuyPrice)
                prices.Add($"{name}: {old.Price} → {record.BuyPrice}");
            if (old?.Rank is not null && record.Rank is not null && old.Rank != record.Rank)
                ranks.Add($"{name}: rank {old.Rank} → {record.Rank}");

            // Keep the last known value when the wiki leaves a field blank.
            offers[record.Id] = new GzwOffer(record.Rank ?? old?.Rank, record.BuyPrice ?? old?.Price);
        }
        AddSection(sections, "Price changes", prices);
        AddSection(sections, "Vendor rank changes", ranks);
    }

    private static void AddSection(List<GzwFeedSection> sections, string title, IEnumerable<string> lines)
    {
        var sorted = lines.Order(StringComparer.OrdinalIgnoreCase).ToList();
        if (sorted.Count > 0) sections.Add(new GzwFeedSection(title, sorted));
    }

    private static string Describe(GzwFeedRecord record)
    {
        // Every key's type is "Key" and every ammo's is "Round".
        var type = record.Type is "Key" or "key" or "Keycard" or "Round" ? null : record.Type;
        var details = record.Item is null
            ? new[] { record.Vendor, record.Location, type, record.Caliber }
            : new[] { record.Vendor, record.Rank is null ? null : $"rank {record.Rank}", record.BuyPrice };
        var detail = string.Join(", ", details.Where(d => !string.IsNullOrWhiteSpace(d)));

        var name = GzwEmbeds.Escape(record.Item ?? record.Name);
        return detail.Length == 0 ? name : $"{name} ({GzwEmbeds.Escape(detail)})";
    }

    public static Embed BuildPost(IReadOnlyList<GzwFeedSection> sections)
    {
        const string ending =
            "-# Wiki editors add things as they find them, so some of this may be older than the latest patch.\n" +
            GzwEmbeds.Credit;

        var sb = new StringBuilder();
        for (var i = 0; i < sections.Count; i++)
        {
            var (title, lines) = sections[i];
            // Room every later section needs for at least its heading and count.
            var reserve = ending.Length + (sections.Count - i) * 60;

            sb.Append($"**{title} ({lines.Count})**\n");
            var shown = 0;
            foreach (var line in lines.Take(MaxLinesPerSection))
            {
                if (sb.Length + line.Length + 3 + reserve > MaxDescription) break;
                sb.Append("• ").Append(line).Append('\n');
                shown++;
            }
            if (shown < lines.Count) sb.Append($"…and {lines.Count - shown} more\n");
            sb.Append('\n');
        }

        return new EmbedBuilder()
            .WithTitle("📡 New in the Gray Zone Warfare data")
            .WithColor(GzwEmbeds.Olive)
            .WithDescription(sb.Append(ending).ToString())
            .Build();
    }
}
