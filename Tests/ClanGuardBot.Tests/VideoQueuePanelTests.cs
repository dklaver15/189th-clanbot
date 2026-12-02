using ClanGuardBot.Handlers;
using ClanGuardBot.Models;
using Discord;

namespace ClanGuardBot.Tests;

public class VideoQueuePanelTests
{
    private static readonly TimeZoneInfo Zone = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");

    // Thu Nov 19 2026, 11:00 AM Eastern (EST, UTC-5).
    private static readonly DateTime Slot = new(2026, 11, 19, 16, 0, 0, DateTimeKind.Utc);

    private static VideoSubmission Clip(int id = 1, int position = 1, string title = "Sick flank") => new()
    {
        Id = id, GuildId = 1, ChannelId = 500, MessageId = 10, PosterUserId = 42,
        Status = VideoSubmissionStatus.Queued, QueuePosition = position,
        Kind = VideoSubmissionKind.Short, ShortLayout = ShortLayout.FullViewZoom,
        TrimStartSeconds = 5, TrimEndSeconds = 42, Title = title,
    };

    private static List<VideoSubmission> Queue(int n) =>
        Enumerable.Range(1, n).Select(i => Clip(i, i, $"Clip number {i}")).ToList();

    private static List<DateTime> Slots(int n) =>
        Enumerable.Range(0, n).Select(i => Slot.AddHours(8 * i)).ToList();

    private static SelectMenuComponent? Select(MessageComponent c) =>
        c.Components.OfType<ActionRowComponent>().SelectMany(r => r.Components).OfType<SelectMenuComponent>().SingleOrDefault();

    private static List<ButtonComponent> Buttons(MessageComponent c) =>
        c.Components.OfType<ActionRowComponent>().SelectMany(r => r.Components).OfType<ButtonComponent>().ToList();

    [Fact]
    public void A_locked_short_entry_line_shows_its_slot_lock_layout_trim_title_poster_and_card_link() =>
        Assert.Equal(
            "1. Thu Nov 19, 11:00 AM 🔒 — Short (full view + zoom) · 0:05–0:42 · \"Sick flank\" · by <@42> · [clip](https://discord.com/channels/1/500/10)",
            VideoQueuePanel.EntryLine(Clip(), 1, Slot, Zone, locked: true));

    [Fact]
    public void Markdown_in_a_title_is_escaped_so_the_line_and_link_stay_intact()
    {
        var line = VideoQueuePanel.EntryLine(Clip(title: "Big *win* ] here"), 1, Slot, Zone, locked: false);

        Assert.Contains(@"""Big \*win\* \] here""", line);
        Assert.EndsWith(" · [clip](https://discord.com/channels/1/500/10)", line);
    }

    [Fact]
    public void A_video_with_no_end_shows_Video_and_end()
    {
        var v = Clip();
        v.Kind = VideoSubmissionKind.Video;
        v.ShortLayout = null;
        v.TrimStartSeconds = 0;
        v.TrimEndSeconds = null;

        var line = VideoQueuePanel.EntryLine(v, 2, Slot, Zone, locked: false);

        Assert.StartsWith("2. Thu Nov 19, 11:00 AM — Video · ", line);
        Assert.Contains(" · 0:00–end · ", line);
    }

    [Theory]
    [InlineData(ShortLayout.CenterCrop, "Short (center crop)")]
    [InlineData(ShortLayout.AsIs, "Short (as is)")]
    public void Short_layouts_are_named(ShortLayout layout, string kind)
    {
        var v = Clip();
        v.ShortLayout = layout;
        Assert.Contains($" — {kind} · ", VideoQueuePanel.EntryLine(v, 1, Slot, Zone, locked: false));
    }

    [Fact]
    public void A_long_queue_fits_one_message_and_counts_the_rest()
    {
        var (content, components) = VideoQueuePanel.BuildQueue(Queue(40), Slots(40), Zone);

        Assert.True(content.Length <= 2000, $"{content.Length} chars");
        var shown = content.Split('\n').Count(l => l.Contains("[clip]("));
        Assert.InRange(shown, 1, 39);
        Assert.EndsWith($"…and {40 - shown} more", content);
        Assert.Equal(25, Select(components)!.Options.Count);
    }

    [Fact]
    public void The_queue_header_shows_the_next_two_slots()
    {
        var (content, _) = VideoQueuePanel.BuildQueue(Queue(1), Slots(2), Zone);
        var header = content.Split('\n')[0];
        Assert.Contains("Thu Nov 19, 11:00 AM", header);
        Assert.Contains("Thu Nov 19, 7:00 PM", header);
    }

    [Fact]
    public void The_pick_select_uses_row_ids_and_numbered_titles_cut_to_100()
    {
        var queue = Queue(2);
        queue[1].Title = new string('x', 100);

        var menu = Select(VideoQueuePanel.BuildQueue(queue, Slots(2), Zone).Components)!;

        Assert.Equal("vidq:pick", menu.CustomId);
        Assert.Equal(new[] { "1", "2" }, menu.Options.Select(o => o.Value));
        Assert.Equal("#1 Clip number 1", menu.Options.ElementAt(0).Label);
        Assert.Equal(100, menu.Options.ElementAt(1).Label.Length);
        Assert.StartsWith("#2 xxx", menu.Options.ElementAt(1).Label);
    }

    [Fact]
    public void An_empty_queue_says_so_and_has_no_select()
    {
        var (content, components) = VideoQueuePanel.BuildQueue([], Slots(2), Zone);

        Assert.Contains("The queue is empty. Use Add to queue after an Upload form.", content);
        Assert.Null(Select(components));
    }

    [Fact]
    public void Unlocked_entries_take_the_next_slots_and_a_locked_one_shows_when_it_started()
    {
        var started = Slot.AddHours(-8);
        var queue = Queue(3);
        queue[0].SlotUploadStartedUtc = started;

        var slots = VideoQueuePanel.AssignSlots(queue, Slots(2));

        Assert.Equal(new[] { started, Slot, Slot.AddHours(8) }, slots.Select(s => s.Slot));
        Assert.Equal(new[] { true, false, false }, slots.Select(s => s.Locked));
    }

    [Fact]
    public void The_schedule_field_label_names_the_zone_when_it_fits()
    {
        Assert.Equal("Times (Eastern), comma-separated", VideoQueuePanel.ScheduleInputLabel("Eastern"));
        Assert.Equal("Times, comma-separated", VideoQueuePanel.ScheduleInputLabel("America/Argentina/Buenos_Aires"));
    }

    [Fact]
    public void The_media_panel_names_the_schedule_zone()
    {
        var (content, _) = VideoQueuePanel.BuildMediaPanel(
            [new TimeOnly(11, 0)], inviteFound: true, problem: null, zoneName: "UTC");

        Assert.Contains("**11:00 AM** UTC", content);
        Assert.DoesNotContain("Eastern", content);
    }

    [Fact]
    public void The_media_panel_warns_about_a_missing_invite_and_names_the_command()
    {
        var (content, components) = VideoQueuePanel.BuildMediaPanel(
            [new TimeOnly(11, 0), new TimeOnly(19, 0)], inviteFound: false, problem: null);

        Assert.Contains("discord.gg/189th", content);
        Assert.Contains("/youtube schedule", content);
        Assert.Contains("11:00 AM, 7:00 PM", content);
        Assert.Contains("Eastern", content);
        Assert.True(content.Length <= 2000, $"{content.Length} chars");
        var button = Assert.Single(Buttons(components));
        Assert.Equal("vidq:sched", button.CustomId);
        Assert.Equal("Edit schedule", button.Label);
    }

    [Fact]
    public void The_media_panel_says_the_live_ping_is_off_by_default()
    {
        var (content, _) = VideoQueuePanel.BuildMediaPanel([new TimeOnly(11, 0)], inviteFound: true, problem: null);

        Assert.Contains("**Live ping:** off", content);
        Assert.Contains("/youtube live-ping", content);
    }

    [Fact]
    public void The_media_panel_says_when_the_live_ping_is_on()
    {
        var (content, _) = VideoQueuePanel.BuildMediaPanel(
            [new TimeOnly(11, 0)], inviteFound: true, problem: null, livePing: true);

        Assert.Contains("**Live ping:** on", content);
    }

    [Fact]
    public void The_media_panel_shows_a_found_invite_and_a_problem()
    {
        var (content, _) = VideoQueuePanel.BuildMediaPanel(
            [new TimeOnly(11, 0)], inviteFound: true, problem: "Low disk space");

        Assert.DoesNotContain("No invite labelled", content);
        Assert.Contains("Low disk space", content);
    }

    [Fact]
    public void A_long_problem_is_cut_to_fit_the_media_panel()
    {
        var (content, _) = VideoQueuePanel.BuildMediaPanel(
            [new TimeOnly(11, 0)], inviteFound: false, problem: new string('x', 3000));

        Assert.Equal(2000, content.Length);
        Assert.EndsWith("x…", content);
    }

    [Fact]
    public void A_very_long_invite_label_still_fits_the_media_panel()
    {
        var (content, _) = VideoQueuePanel.BuildMediaPanel(
            [new TimeOnly(11, 0)], inviteFound: false, problem: "Low disk space", inviteLabel: new string('y', 3000));

        Assert.True(content.Length <= 2000, $"{content.Length} chars");
    }

    [Fact]
    public void Controls_carry_the_row_id()
    {
        var buttons = Buttons(VideoQueuePanel.Controls(7));

        Assert.Equal(
            new[] { "vidq:up:7", "vidq:down:7", "vidq:top:7", "vidq:now:7", "vidq:pull:7" },
            buttons.Select(b => b.CustomId));
        Assert.Equal(ButtonStyle.Danger, buttons[^1].Style);
    }

    [Fact]
    public void Confirming_a_pull_is_a_danger_button()
    {
        var button = Assert.Single(Buttons(VideoQueuePanel.ConfirmPull(7)));
        Assert.Equal("vidq:pullok:7", button.CustomId);
        Assert.Equal("Yes, pull it", button.Label);
        Assert.Equal(ButtonStyle.Danger, button.Style);
    }

    [Theory]
    [InlineData("vidq:up:7", "up", 7)]
    [InlineData("vidq:pullok:12", "pullok", 12)]
    public void Control_ids_parse(string customId, string action, int rowId)
    {
        Assert.True(VideoQueuePanel.TryParseControl(customId, out var a, out var id));
        Assert.Equal(action, a);
        Assert.Equal(rowId, id);
    }

    [Theory]
    [InlineData("vidq:pick")]
    [InlineData("vidq:sched")]
    [InlineData("vidq:up:0")]
    [InlineData("vidq:up:x")]
    [InlineData("vidq:jump:7")]
    [InlineData("vidup:7")]
    public void Other_ids_are_not_controls(string customId) =>
        Assert.False(VideoQueuePanel.TryParseControl(customId, out _, out _));

    [Fact]
    public void The_schedule_reply_shows_the_times_the_next_three_slots_and_the_edit_button()
    {
        var (content, components) = VideoQueuePanel.BuildScheduleReply(
            [new TimeOnly(11, 0), new TimeOnly(19, 0)], Slots(3), Zone);

        Assert.Contains("11:00 AM, 7:00 PM", content);
        Assert.Contains("Eastern", content);
        Assert.Contains("Thu Nov 19, 11:00 AM Eastern, Thu Nov 19, 7:00 PM Eastern, Fri Nov 20, 3:00 AM Eastern", content);
        var button = Assert.Single(Buttons(components));
        Assert.Equal("vidq:sched", button.CustomId);
        Assert.Equal("Edit schedule", button.Label);
    }
}
