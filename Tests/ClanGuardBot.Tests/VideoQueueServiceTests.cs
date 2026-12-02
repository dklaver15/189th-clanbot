using ClanGuardBot.Services;

namespace ClanGuardBot.Tests;

public class VideoQueueServiceTests
{
    private static readonly TimeZoneInfo Zone = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
    private static readonly IReadOnlyList<TimeOnly> Times = [new TimeOnly(11, 0), new TimeOnly(19, 0)];

    private static DateTime Utc(int d, int h, int mi) => new(2026, 11, d, h, mi, 0, DateTimeKind.Utc);

    [Fact]
    public void Sleeps_until_a_near_slot() =>
        Assert.Equal(TimeSpan.FromMinutes(2), VideoQueueService.SleepUntil(Utc(10, 15, 58), Utc(10, 16, 0)));

    [Fact]
    public void Sleeps_at_most_five_minutes() =>
        Assert.Equal(TimeSpan.FromMinutes(5), VideoQueueService.SleepUntil(Utc(10, 10, 0), Utc(10, 16, 0)));

    [Fact]
    public void Does_not_sleep_when_the_slot_has_passed() =>
        Assert.Equal(TimeSpan.Zero, VideoQueueService.SleepUntil(Utc(10, 16, 1), Utc(10, 16, 0)));

    [Fact]
    public void Latest_slot_is_the_most_recent_passed_one()
    {
        // 11:00 and 19:00 New York (EST, UTC-5) = 16:00 and 00:00 UTC.
        Assert.Equal(Utc(10, 16, 0), VideoQueueService.LatestSlot(Utc(10, 20, 0), Times, Zone));
        Assert.Equal(Utc(10, 16, 0), VideoQueueService.LatestSlot(Utc(10, 16, 0), Times, Zone));
        Assert.Equal(Utc(11, 0, 0), VideoQueueService.LatestSlot(Utc(11, 3, 0), Times, Zone));
    }

    [Fact]
    public void Latest_slot_is_null_without_times() =>
        Assert.Null(VideoQueueService.LatestSlot(Utc(10, 20, 0), [], Zone));

    [Fact]
    public void Adding_a_passed_time_is_not_a_missed_slot()
    {
        // At 14:00 UTC-5 (19:00 UTC) the team adds 13:00 ET (18:00 UTC); the marker was the 11:00 slot.
        var now = Utc(10, 19, 0);
        var last = Utc(10, 16, 0);
        IReadOnlyList<TimeOnly> edited = [new TimeOnly(11, 0), new TimeOnly(13, 0), new TimeOnly(19, 0)];
        var rebased = VideoQueueService.RebaseAfterEdit(last, now, edited, Zone);
        Assert.Equal(Utc(10, 18, 0), rebased);
        Assert.Null(UploadSchedule.MissedSlot(rebased, now, edited, Zone));
    }

    [Fact]
    public void An_edit_just_before_a_slot_keeps_that_slot()
    {
        // At 18:57 ET (23:57 UTC) the team adds 21:00; the marker is the 11:00 slot (16:00 UTC).
        var last = Utc(10, 16, 0);
        IReadOnlyList<TimeOnly> edited = [new TimeOnly(11, 0), new TimeOnly(19, 0), new TimeOnly(21, 0)];
        var rebased = VideoQueueService.RebaseAfterEdit(last, Utc(10, 23, 57), edited, Zone);
        Assert.Equal(last, rebased);
        // Just after 19:00 ET (00:00 UTC) the 19:00 slot is due.
        Assert.Equal(Utc(11, 0, 0), UploadSchedule.MissedSlot(rebased, Utc(11, 0, 0).AddMilliseconds(1), edited, Zone));
    }

    [Fact]
    public void Rebase_never_moves_the_marker_back() =>
        Assert.Equal(Utc(10, 16, 0), VideoQueueService.RebaseAfterEdit(Utc(10, 16, 0), Utc(10, 17, 0),
            [new TimeOnly(9, 0), new TimeOnly(19, 0)], Zone));

    [Fact]
    public void Failure_notice_is_short_and_tidy()
    {
        var text = VideoQueueService.FailureNotice("Clip", new string('x', 5000) + ".");
        Assert.True(text.Length < 2000);
        Assert.Contains("…", text);
        Assert.Equal("⚠️ Couldn't upload \"Clip\" at its slot: quota used. It stays first in the queue and tries again at the next slot.",
            VideoQueueService.FailureNotice("Clip", "quota used."));
        Assert.Contains("the upload didn't go through", VideoQueueService.FailureNotice(null, " "));
    }

    [Fact]
    public void Stuck_notice_names_the_clip_and_when_it_started()
    {
        var text = VideoQueueService.StuckNotice("Big play", Utc(19, 16, 0), Zone);
        Assert.Contains("\"Big play\"", text);
        Assert.Contains("since Thu Nov 19, 11:00 AM Eastern", text);
        Assert.Contains("Restarting the bot", text);
    }
}
