using System.Globalization;
using System.Text.Json;

namespace ClanGuardBot.Services;

/// <summary>One day's WARDOGS gold price: the cash cost of one gold bar.</summary>
public sealed record GoldDay(DateOnly Day, long Price);

/// <summary>
/// Every daily gold price the source has seen, oldest first, plus when the
/// source last read the game. <see cref="Days"/> is never empty.
/// </summary>
public sealed record GoldSnapshot(IReadOnlyList<GoldDay> Days, DateTime CheckedAtUtc)
{
    public GoldDay Latest => Days[^1];

    /// <summary>The day before <see cref="Latest"/> in the history, if any.</summary>
    public GoldDay? Previous => Days.Count > 1 ? Days[^2] : null;
}

/// <summary>A price move from one day to a later one.</summary>
public sealed record GoldChange(GoldDay From, GoldDay To)
{
    public long Amount => To.Price - From.Price;
    public double Percent => From.Price == 0 ? 0 : (double)Amount / From.Price * 100;
}

/// <summary>
/// Pure logic for the WARDOGS gold price feature: parsing the wardogserverlist.com
/// <c>/api/gold-bars</c> answer, working out price moves, and deciding when a drop
/// gets announced. No I/O, so it is unit-tested directly.
/// </summary>
public static class WardogsGold
{
    /// <summary>
    /// Parses the <c>/api/gold-bars</c> JSON. Uses <c>points</c> (every day as
    /// <c>[ts, price]</c>), falling back to <c>latest</c>. Returns null when the
    /// answer holds no usable price.
    /// </summary>
    public static GoldSnapshot? Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return null;

        // Keyed by day so a repeated day keeps its last value.
        var byDay = new SortedDictionary<DateOnly, long>();

        if (root.TryGetProperty("points", out var points) && points.ValueKind == JsonValueKind.Array)
        {
            foreach (var p in points.EnumerateArray())
            {
                if (p.ValueKind != JsonValueKind.Array || p.GetArrayLength() < 2) continue;
                if (TryDay(p[0], out var day) && TryPrice(p[1], out var price))
                    byDay[day] = price;
            }
        }

        if (root.TryGetProperty("latest", out var latest) && latest.ValueKind == JsonValueKind.Object
            && latest.TryGetProperty("ts", out var ts) && TryDay(ts, out var latestDay)
            && latest.TryGetProperty("price", out var lp) && TryPrice(lp, out var latestPrice))
        {
            byDay[latestDay] = latestPrice;
        }

        if (byDay.Count == 0) return null;

        var checkedAt = root.TryGetProperty("checkedAt", out var c) && c.TryGetInt64(out var cms)
            ? DateTimeOffset.FromUnixTimeMilliseconds(cms).UtcDateTime
            : DateTime.UtcNow;

        return new GoldSnapshot(byDay.Select(kv => new GoldDay(kv.Key, kv.Value)).ToList(), checkedAt);
    }

    private static bool TryDay(JsonElement e, out DateOnly day)
    {
        day = default;
        if (!e.TryGetInt64(out var ms)) return false;
        day = DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime);
        return true;
    }

    private static bool TryPrice(JsonElement e, out long price)
    {
        price = 0;
        return e.ValueKind == JsonValueKind.Number && e.TryGetInt64(out price) && price > 0;
    }

    /// <summary>The move from the previous recorded day to the latest one, if there are two days.</summary>
    public static GoldChange? DayChange(GoldSnapshot s) =>
        s.Previous is { } prev ? new GoldChange(prev, s.Latest) : null;

    /// <summary>
    /// The move over the last <paramref name="days"/> days: from the newest recorded
    /// day at or before <c>latest − days</c> to the latest. Null when the history
    /// doesn't reach back that far.
    /// </summary>
    public static GoldChange? ChangeOver(GoldSnapshot s, int days)
    {
        var target = s.Latest.Day.AddDays(-days);
        var from = s.Days.LastOrDefault(d => d.Day <= target);
        return from is null ? null : new GoldChange(from, s.Latest);
    }

    /// <summary>Lowest and highest price in the last <paramref name="days"/> days, latest included.</summary>
    public static (GoldDay Low, GoldDay High) Range(GoldSnapshot s, int days)
    {
        var since = s.Latest.Day.AddDays(-(days - 1));
        var window = s.Days.Where(d => d.Day >= since).ToList();
        var low = window.MinBy(d => d.Price)!;
        var high = window.MaxBy(d => d.Price)!;
        return (low, high);
    }

    /// <summary>
    /// Whether the announcer should look at the snapshot's latest day now: it is
    /// today's (UTC) price and hasn't been looked at yet. A day that is no longer
    /// today is skipped, so an outage never ends in a late "price dropped" post.
    /// </summary>
    public static bool IsNewToday(GoldSnapshot s, DateOnly todayUtc, DateOnly? lastEvaluated) =>
        s.Latest.Day == todayUtc && (lastEvaluated is null || s.Latest.Day > lastEvaluated);

    /// <summary>True when the latest price is lower than the day before it.</summary>
    public static bool IsDrop(GoldSnapshot s) =>
        s.Previous is { } prev && s.Latest.Price < prev.Price;

    // ─── Formatting ──────────────────────────────────────────────────

    /// <summary>"$271,940"</summary>
    public static string Cash(long amount) =>
        "$" + amount.ToString("N0", CultureInfo.InvariantCulture);

    /// <summary>"−2.7%", "+4.5%" or "±0.0%" (true minus sign, one decimal).</summary>
    public static string SignedPercent(double percent)
    {
        var rounded = Math.Round(percent, 1);
        var abs = Math.Abs(rounded).ToString("0.0", CultureInfo.InvariantCulture);
        return rounded switch
        {
            < 0 => "−" + abs + "%",
            > 0 => "+" + abs + "%",
            _ => "±" + abs + "%",
        };
    }

    /// <summary>"▼ $7,668 (−2.7%)", "▲ $8,000 (+3.0%)" or "No change".</summary>
    public static string Move(GoldChange c) => c.Amount switch
    {
        < 0 => $"▼ {Cash(-c.Amount)} ({SignedPercent(c.Percent)})",
        > 0 => $"▲ {Cash(c.Amount)} ({SignedPercent(c.Percent)})",
        _ => "No change",
    };

    /// <summary>"Dec 9"</summary>
    public static string ShortDate(DateOnly d) =>
        d.ToString("MMM d", CultureInfo.InvariantCulture);
}
