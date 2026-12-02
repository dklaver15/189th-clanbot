using System.Globalization;
using System.Text.RegularExpressions;

namespace ClanGuardBot.Services;

/// <summary>
/// The fixed daily times queued clips are uploaded at. Pure time math: parsing the
/// schedule text, and turning local times in a zone into UTC slot instants.
/// </summary>
public static partial class UploadSchedule
{
    public const int MaxTimes = 6;

    [GeneratedRegex(@"^([0-9]{1,2})(?::([0-9]{2}))?(am|pm)?$", RegexOptions.IgnoreCase)]
    private static partial Regex TimePattern();

    /// <summary>
    /// Reads "11:00, 19:00", "7pm", "7:30pm", "11am" (any case, spaces ignored). A bare
    /// number needs a colon or am/pm. The result is sorted and distinct, 1 to 6 times.
    /// </summary>
    public static bool TryParse(string text, out IReadOnlyList<TimeOnly> times, out string error)
    {
        times = [];
        error = "";
        const string Hint = "Use times like 11:00, 19:00 or 7pm.";

        if (string.IsNullOrWhiteSpace(text))
        {
            error = $"No times given. {Hint}";
            return false;
        }

        var parsed = new List<TimeOnly>();
        foreach (var piece in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var m = TimePattern().Match(string.Concat(piece.Where(c => !char.IsWhiteSpace(c))));
            var hasMinutes = m.Success && m.Groups[2].Success;
            var hasSuffix = m.Success && m.Groups[3].Success;
            if (!(hasMinutes || hasSuffix))
            {
                error = $"Couldn't read \"{piece.Trim()}\". {Hint}";
                return false;
            }

            var hour = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            var minute = hasMinutes ? int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture) : 0;
            if (hasSuffix)
            {
                if (hour is < 1 or > 12)
                {
                    error = $"Couldn't read \"{piece.Trim()}\". {Hint}";
                    return false;
                }
                hour %= 12;
                if (m.Groups[3].Value.Equals("pm", StringComparison.OrdinalIgnoreCase)) hour += 12;
            }
            if (hour > 23 || minute > 59)
            {
                error = $"Couldn't read \"{piece.Trim()}\". {Hint}";
                return false;
            }
            parsed.Add(new TimeOnly(hour, minute));
        }

        if (parsed.Count == 0)
        {
            error = $"No times given. {Hint}";
            return false;
        }

        var result = parsed.Distinct().Order().ToList();
        if (result.Count > MaxTimes)
        {
            error = $"That's {result.Count} times; the most is {MaxTimes}.";
            return false;
        }

        times = result;
        return true;
    }

    /// <summary>24-hour "11:00, 19:00", for storage and the edit modal.</summary>
    public static string Format(IReadOnlyList<TimeOnly> times) =>
        string.Join(", ", times.Select(t => t.ToString("HH:mm", CultureInfo.InvariantCulture)));

    /// <summary>
    /// "Thu Nov 19, 11:00 AM Eastern", or without the zone (<see cref="ZoneName"/>)
    /// when <paramref name="includeZone"/> is false.
    /// </summary>
    public static string FormatSlot(DateTime slotUtc, TimeZoneInfo zone, bool includeZone = true)
    {
        var local = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(slotUtc, DateTimeKind.Utc), zone);
        var text = local.ToString("ddd MMM d, h:mm tt", CultureInfo.InvariantCulture);
        return includeZone ? $"{text} {ZoneName(zone)}" : text;
    }

    /// <summary>
    /// The zone's everyday name, the one schedule texts show: "Eastern" for
    /// America/New_York (from "Eastern Standard Time"), "UTC" for UTC. A zone
    /// without such a name shows its id, which is never wrong, only less friendly.
    /// </summary>
    public static string ZoneName(TimeZoneInfo zone)
    {
        if (zone.HasSameRules(TimeZoneInfo.Utc)) return "UTC";

        const string suffix = " Standard Time";
        var name = zone.StandardName;
        return name.EndsWith(suffix, StringComparison.Ordinal) && name.Length > suffix.Length
            ? name[..^suffix.Length]
            : zone.Id;
    }

    /// <summary>
    /// UTC instants strictly after <paramref name="afterUtc"/>, ascending, endless. A local
    /// time skipped by daylight saving maps to the first valid instant after the gap; an
    /// ambiguous one maps to its first occurrence.
    /// </summary>
    public static IEnumerable<DateTime> SlotsAfter(DateTime afterUtc, IReadOnlyList<TimeOnly> times, TimeZoneInfo zone)
    {
        afterUtc = DateTime.SpecifyKind(afterUtc, DateTimeKind.Utc);
        if (times.Count == 0) yield break;

        var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(afterUtc, zone)).AddDays(-1);
        while (true)
        {
            foreach (var instant in times.Select(t => ToUtc(day, t, zone)).Distinct().Order())
            {
                if (instant > afterUtc) yield return instant;
            }
            day = day.AddDays(1);
        }
    }

    /// <summary>
    /// The latest slot at or before <paramref name="nowUtc"/> that is later than
    /// <paramref name="lastHandledUtc"/>; null when nothing was missed or on a fresh install.
    /// </summary>
    public static DateTime? MissedSlot(DateTime? lastHandledUtc, DateTime nowUtc,
        IReadOnlyList<TimeOnly> times, TimeZoneInfo zone)
    {
        if (lastHandledUtc is null) return null;
        var handled = DateTime.SpecifyKind(lastHandledUtc.Value, DateTimeKind.Utc);
        // Slots are at most a day apart, so two days back always includes the latest slot.
        var floor = DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc).AddDays(-2);

        DateTime? latest = null;
        foreach (var slot in SlotsAfter(handled > floor ? handled : floor, times, zone))
        {
            if (slot > nowUtc) break;
            latest = slot;
        }
        return latest is { } l && l > handled ? l : null;
    }

    private static DateTime ToUtc(DateOnly day, TimeOnly time, TimeZoneInfo zone)
    {
        var local = day.ToDateTime(time, DateTimeKind.Unspecified);
        // Skipped by daylight saving: step to the first local minute that exists.
        while (zone.IsInvalidTime(local)) local = local.AddMinutes(1);

        var offset = zone.IsAmbiguousTime(local)
            ? zone.GetAmbiguousTimeOffsets(local).Max() // daylight offset = first occurrence
            : zone.GetUtcOffset(local);
        return DateTime.SpecifyKind(local - offset, DateTimeKind.Utc);
    }
}
