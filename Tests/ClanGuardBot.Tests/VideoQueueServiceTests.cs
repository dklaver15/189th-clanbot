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
}
