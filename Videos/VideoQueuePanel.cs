using System.Globalization;
using System.Text;
using ClanGuardBot.Models;
using ClanGuardBot.Services;
using Discord;

namespace ClanGuardBot.Handlers;

/// <summary>
/// The two messages the bot keeps in the queue channel, and the private queue
/// controls. Built from rows and slot times alone, so any refresh can rebuild them.
///
/// The Media panel: the upload schedule with its Edit schedule button, a short
/// guide to every Media Team action and a status line. The Queue panel: the next
/// slots, one line per queued clip and a select to pick one, which opens its
/// controls privately.
/// </summary>
internal static class VideoQueuePanel
{
    public const string Prefix = "vidq:";
    public const string PickId = Prefix + "pick";
    public const string ScheduleButtonId = Prefix + "sched";
    public const string ScheduleFormId = Prefix + "schedf";
    public const string ScheduleInputId = "times";

    public const string EmptyQueueText = "The queue is empty. Use Add to queue after an Upload form.";

    /// <summary>The queue list stops before passing this, leaving room for "…and N more".</summary>
    private const int MaxListLength = 1900;

    private const int MaxContentLength = 2000;
    private const int MaxOptions = 25;
    private const int MaxLabelLength = 100;
    private const int MaxInputLabelLength = 45;

    /// <summary>The control actions, in button order.</summary>
    private static readonly string[] Actions = ["up", "down", "top", "now", "pull", "pullok"];

    // ─── Queue ───────────────────────────────────────────────────────

    /// <summary>
    /// One queued clip, e.g. <c>1. Thu Nov 19, 11:00 AM 🔒 — Short (full view + zoom) · 0:05–0:42 ·
    /// "Sick flank" · by @member · [clip](card)</c>. The link goes to the clip's card.
    /// </summary>
    public static string EntryLine(VideoSubmission v, int position, DateTime slotUtc, TimeZoneInfo zone, bool locked)
    {
        var start = ClipTime.Format(v.TrimStartSeconds ?? 0);
        var end = v.TrimEndSeconds is { } e ? ClipTime.Format(e) : "end";
        var cardUrl = $"https://discord.com/channels/{v.GuildId}/{v.ChannelId}/{v.MessageId}";
        return $"{position}. {UploadSchedule.FormatSlot(slotUtc, zone, includeZone: false)} {(locked ? "🔒 " : "")}— {KindLabel(v)} · {start}–{end} · " +
               $"\"{EscapeMarkdown(TitleOf(v))}\" · by <@{v.PosterUserId}> · [clip]({cardUrl})";
    }

    /// <summary>
    /// When each clip goes up, in queue order: the k-th unlocked clip takes the k-th
    /// of <paramref name="slots"/>; a locked clip is uploading now, takes no slot and
    /// shows when its upload started. Stops at an unlocked clip with no slot left.
    /// </summary>
    public static List<(VideoSubmission Row, DateTime Slot, bool Locked)> AssignSlots(
        IReadOnlyList<VideoSubmission> queue, IReadOnlyList<DateTime> slots)
    {
        var result = new List<(VideoSubmission, DateTime, bool)>();
        var next = 0;
        foreach (var v in queue)
        {
            if (v.SlotUploadStartedUtc is { } started)
            {
                result.Add((v, started, true));
                continue;
            }
            if (next >= slots.Count) break;
            result.Add((v, slots[next++], false));
        }
        return result;
    }

    /// <summary>
    /// The Queue panel: a header with the next two slots, one line per clip until
    /// the list would pass 1,900 characters (then "…and N more"), and a Pick a video
    /// select over the first 25 clips. <paramref name="slots"/> needs one slot per
    /// unlocked clip to list them all.
    /// </summary>
    public static (string Content, MessageComponent Components) BuildQueue(
        IReadOnlyList<VideoSubmission> queue, IReadOnlyList<DateTime> slots, TimeZoneInfo zone)
    {
        var sb = new StringBuilder("## 📋 Upload queue");
        if (slots.Count > 0)
            sb.Append(" · next slots: ").AppendJoin(", ", slots.Take(2).Select(s => UploadSchedule.FormatSlot(s, zone)));

        if (queue.Count == 0)
        {
            sb.Append('\n').Append(EmptyQueueText);
            return (sb.ToString(), new ComponentBuilder().Build());
        }

        var shown = 0;
        foreach (var (row, slot, locked) in AssignSlots(queue, slots))
        {
            var line = EntryLine(row, row.QueuePosition ?? 0, slot, zone, locked);
            if (sb.Length + 1 + line.Length > MaxListLength) break;
            sb.Append('\n').Append(line);
            shown++;
        }
        if (shown < queue.Count) sb.Append('\n').Append($"…and {queue.Count - shown} more");

        var menu = new SelectMenuBuilder()
            .WithCustomId(PickId)
            .WithPlaceholder("Pick a video")
            .WithMinValues(1)
            .WithMaxValues(1);
        foreach (var row in queue.Take(MaxOptions))
            menu.AddOption(Cut($"#{row.QueuePosition ?? 0} {TitleOf(row)}", MaxLabelLength),
                row.Id.ToString(CultureInfo.InvariantCulture));

        return (sb.ToString(), new ComponentBuilder().WithSelectMenu(menu).Build());
    }

    // ─── Media panel ─────────────────────────────────────────────────

    /// <summary>
    /// The Media panel: the schedule and how to change it, a guide to every Media
    /// Team action, and a status line (the YouTube invite, plus <paramref name="problem"/>).
    /// </summary>
    public static (string Content, MessageComponent Components) BuildMediaPanel(
        IReadOnlyList<TimeOnly> times, bool inviteFound, string? problem,
        string inviteLabel = "YouTube", string fallbackInviteUrl = "https://discord.gg/189th", bool livePing = false,
        string zoneName = "Eastern")
    {
        var schedule = string.Join(", ", times.Select(t => t.ToString("h:mm tt", CultureInfo.InvariantCulture)));
        var status = inviteFound
            ? $"✅ The invite labelled \"{inviteLabel}\" is in the descriptions."
            : $"⚠️ No invite labelled \"{inviteLabel}\": descriptions use <{fallbackInviteUrl}>";
        var content = string.Join("\n",
            "## 🎬 Media Team",
            $"**Schedule:** queued clips go up every day at **{schedule}** {zoneName}. " +
            "Change it with **Edit schedule** below or `/youtube schedule`.",
            "",
            "**Upload buttons** appear under clips forwarded to the upload channel and under clips posted straight into it.",
            "**Video or Short:** a Video goes up as it is. A Short is vertical, up to 3:00, framed as " +
            "**Full view + zoom** (the whole frame over a zoomed centre), **Center crop**, or **As is** (vertical or square clips).",
            "**The form:** **Start** and **End** trim the clip (empty End = to the end), **Title** is the YouTube title, " +
            "**Hashtags** go at the end of the description.",
            "**Publish now** uploads it straight away. **Add to queue** gets it ready now and uploads it at its slot.",
            "**The queue** (below): pick a clip to **Move up**, **Move down**, **Move to top**, **Publish now** or " +
            "**Pull** it (its Upload button comes back). 🔒 = uploading now.",
            $"**YouTube invite:** descriptions link to the invite labelled \"{inviteLabel}\". Make it with " +
            $"`/invite create label:{inviteLabel}` with no expiry, and never revoke it.",
            $"**Live ping:** {(livePing ? "on" : "off")}. When on, the member credited for a clip is told when it's live " +
            "on YouTube. Turn it on or off with `/youtube live-ping`.",
            "",
            "**Status:** " + status);
        if (!string.IsNullOrWhiteSpace(problem)) content += "\n" + problem.Trim();
        // A long problem (or config label) is cut from the end, so the message always fits.
        content = Cut(content, MaxContentLength);

        return (content, EditScheduleButton());
    }

    /// <summary>
    /// The private <c>/youtube schedule</c> reply: the times (in <paramref name="zone"/>), the next slots
    /// and the Edit schedule button.
    /// </summary>
    public static (string Content, MessageComponent Components) BuildScheduleReply(
        IReadOnlyList<TimeOnly> times, IReadOnlyList<DateTime> nextSlots, TimeZoneInfo zone)
    {
        var schedule = string.Join(", ", times.Select(t => t.ToString("h:mm tt", CultureInfo.InvariantCulture)));
        var content = $"**Schedule:** queued clips go up every day at **{schedule}** {UploadSchedule.ZoneName(zone)}.\n" +
            $"**Next slots:** {string.Join(", ", nextSlots.Select(s => UploadSchedule.FormatSlot(s, zone)))}";
        return (content, EditScheduleButton());
    }

    /// <summary>The schedule form's field label, naming the zone when it fits Discord's 45 characters.</summary>
    public static string ScheduleInputLabel(string zoneName)
    {
        var label = $"Times ({zoneName}), comma-separated";
        return label.Length <= MaxInputLabelLength ? label : "Times, comma-separated";
    }

    private static MessageComponent EditScheduleButton() => new ComponentBuilder()
        .WithButton("Edit schedule", ScheduleButtonId, ButtonStyle.Secondary, new Emoji("🕒"))
        .Build();

    // ─── Controls ────────────────────────────────────────────────────

    /// <summary>The private controls for one queued clip.</summary>
    public static MessageComponent Controls(int rowId) => new ComponentBuilder()
        .WithButton("Move up", ControlId("up", rowId), ButtonStyle.Secondary)
        .WithButton("Move down", ControlId("down", rowId), ButtonStyle.Secondary)
        .WithButton("Move to top", ControlId("top", rowId), ButtonStyle.Secondary)
        .WithButton("Publish now", ControlId("now", rowId), ButtonStyle.Primary)
        .WithButton("Pull", ControlId("pull", rowId), ButtonStyle.Danger)
        .Build();

    /// <summary>The confirmation Pull asks for.</summary>
    public static MessageComponent ConfirmPull(int rowId) => new ComponentBuilder()
        .WithButton("Yes, pull it", ControlId("pullok", rowId), ButtonStyle.Danger)
        .Build();

    /// <summary><c>vidq:{action}:{rowId}</c>.</summary>
    private static string ControlId(string action, int rowId) =>
        $"{Prefix}{action}:{rowId.ToString(CultureInfo.InvariantCulture)}";

    /// <summary>Reads a control id (<see cref="Controls"/>, <see cref="ConfirmPull"/>).</summary>
    public static bool TryParseControl(string customId, out string action, out int rowId)
    {
        action = ""; rowId = 0;
        if (!customId.StartsWith(Prefix, StringComparison.Ordinal)) return false;
        var parts = customId[Prefix.Length..].Split(':');
        if (parts.Length != 2 || !Actions.Contains(parts[0])
            || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0)
            return false;

        action = parts[0];
        rowId = id;
        return true;
    }

    // ─── Helpers ─────────────────────────────────────────────────────

    private static string KindLabel(VideoSubmission v) => v.Kind != VideoSubmissionKind.Short ? "Video"
        : v.ShortLayout switch
        {
            ShortLayout.CenterCrop => "Short (center crop)",
            ShortLayout.AsIs => "Short (as is)",
            _ => "Short (full view + zoom)",
        };

    /// <summary>The clip's title from the form, else its file name. Plain text: escape it for markdown.</summary>
    internal static string TitleOf(VideoSubmission v) => string.IsNullOrWhiteSpace(v.Title) ? v.FileName : v.Title.Trim();

    /// <summary>
    /// Text that shows as typed in a message: markdown (<see cref="Format.Sanitize"/>)
    /// plus brackets and parentheses, which could otherwise end or start a link.
    /// </summary>
    private static string EscapeMarkdown(string text) =>
        Format.Sanitize(text).Replace("[", @"\[").Replace("]", @"\]").Replace("(", @"\(").Replace(")", @"\)");

    /// <summary>Cuts to <paramref name="max"/> chars between whole characters, ending in "…" when cut.</summary>
    private static string Cut(string text, int max)
    {
        if (text.Length <= max) return text;
        if (max <= 0) return "";
        return text[..TextElements.FittingLength(text, max - 1, e => e.Length)] + "…";
    }
}
