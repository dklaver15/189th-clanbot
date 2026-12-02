using ClanGuardBot.Services;

namespace ClanGuardBot.Tests;

public class UploadScheduleTests
{
    private static readonly TimeZoneInfo Zone = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
    private static readonly IReadOnlyList<TimeOnly> Times = [new TimeOnly(11, 0), new TimeOnly(19, 0)];

    private static DateTime Utc(int y, int mo, int d, int h, int mi) =>
        new(y, mo, d, h, mi, 0, DateTimeKind.Utc);

    [Fact]
    public void Slots_follow_daylight_saving_end() => // 2026-11-01 is the fall-back Sunday
        Assert.Equal(new[] { Utc(2026, 10, 31, 23, 0), Utc(2026, 11, 1, 16, 0), Utc(2026, 11, 2, 0, 0) },
            UploadSchedule.SlotsAfter(Utc(2026, 10, 31, 16, 0), Times, Zone).Take(3));

    [Fact]
    public void Slots_follow_daylight_saving_start() => // 2026-03-08 is the spring-forward Sunday
        Assert.Equal(new[] { Utc(2026, 3, 8, 0, 0), Utc(2026, 3, 8, 15, 0) },
            UploadSchedule.SlotsAfter(Utc(2026, 3, 7, 18, 0), Times, Zone).Take(2));

    [Fact]
    public void A_slot_exactly_now_is_not_after_now() =>
        Assert.Equal(Utc(2026, 11, 19, 0, 0),
            UploadSchedule.SlotsAfter(Utc(2026, 11, 18, 16, 0), Times, Zone).First());

    [Fact]
    public void A_skipped_local_time_still_gives_one_slot() =>
        Assert.Single(UploadSchedule.SlotsAfter(Utc(2026, 3, 8, 5, 0), [new TimeOnly(2, 30)], Zone)
            .TakeWhile(s => s < Utc(2026, 3, 9, 5, 0)));

    [Fact]
    public void A_skipped_local_time_maps_to_the_first_instant_after_the_gap() =>
        Assert.Equal(Utc(2026, 3, 8, 7, 0),
            UploadSchedule.SlotsAfter(Utc(2026, 3, 8, 5, 0), [new TimeOnly(2, 30)], Zone).First());

    [Fact]
    public void An_ambiguous_local_time_maps_to_its_first_occurrence() =>
        Assert.Equal(Utc(2026, 11, 1, 5, 30), // 01:30 EDT, not 01:30 EST (06:30 UTC)
            UploadSchedule.SlotsAfter(Utc(2026, 10, 31, 12, 0), [new TimeOnly(1, 30)], Zone).First());

    [Theory]
    [InlineData("11:00, 19:00", "11:00, 19:00")]
    [InlineData("7pm,11am", "11:00, 19:00")]
    [InlineData("7:30PM", "19:30")]
    [InlineData("11:00, 11am", "11:00")]
    [InlineData(" 12 am , 12pm ", "00:00, 12:00")]
    [InlineData("11:00,", "11:00")]
    public void Parses_and_normalises(string input, string formatted)
    {
        Assert.True(UploadSchedule.TryParse(input, out var times, out var error), error);
        Assert.Equal(formatted, UploadSchedule.Format(times));
    }

    [Theory]
    [InlineData("")]
    [InlineData("25:00")]
    [InlineData("noon")]
    [InlineData("1,2,3,4,5,6,7pm")]
    [InlineData("13pm")]
    [InlineData(",")]
    [InlineData("٧pm")]
    [InlineData("١١:00")]
    public void Refuses_bad_schedules(string input)
    {
        Assert.False(UploadSchedule.TryParse(input, out _, out var error));
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void The_error_names_the_bad_piece()
    {
        UploadSchedule.TryParse("11:00, 25:00", out _, out var error);
        Assert.Contains("\"25:00\"", error);
    }

    [Fact]
    public void Seven_valid_times_are_refused()
    {
        Assert.False(UploadSchedule.TryParse("1am,2am,3am,4am,5am,6am,7am", out _, out var error));
        Assert.NotEmpty(error);
    }

    [Fact]
    public void One_missed_slot_after_a_long_outage() =>
        Assert.Equal(Utc(2026, 11, 20, 16, 0),
            UploadSchedule.MissedSlot(Utc(2026, 11, 18, 16, 0), Utc(2026, 11, 20, 18, 0), Times, Zone));

    [Fact]
    public void Nothing_missed_when_the_last_slot_was_handled() =>
        Assert.Null(UploadSchedule.MissedSlot(Utc(2026, 11, 20, 16, 0), Utc(2026, 11, 20, 18, 0), Times, Zone));

    [Fact]
    public void Fresh_install_catches_up_nothing() =>
        Assert.Null(UploadSchedule.MissedSlot(null, Utc(2026, 11, 20, 18, 0), Times, Zone));

    [Fact]
    public void FormatSlot_reads_in_eastern() =>
        Assert.Equal("Thu Nov 19, 11:00 AM Eastern", UploadSchedule.FormatSlot(Utc(2026, 11, 19, 16, 0), Zone));

    [Fact]
    public void FormatSlot_names_the_configured_zone() =>
        Assert.Equal("Thu Nov 19, 4:00 PM UTC", UploadSchedule.FormatSlot(Utc(2026, 11, 19, 16, 0), TimeZoneInfo.Utc));

    [Fact]
    public void Zone_name_is_the_everyday_name_of_the_zone()
    {
        Assert.Equal("Eastern", UploadSchedule.ZoneName(Zone));
        Assert.Equal("UTC", UploadSchedule.ZoneName(TimeZoneInfo.Utc));
        Assert.Equal("Test", UploadSchedule.ZoneName(TimeZoneInfo.CreateCustomTimeZone(
            "Test/Zone", TimeSpan.FromHours(3), "Test Zone", "Test Standard Time")));
    }

    [Fact]
    public void Zone_name_falls_back_to_the_zone_id() =>
        Assert.Equal("Test/Zone", UploadSchedule.ZoneName(TimeZoneInfo.CreateCustomTimeZone(
            "Test/Zone", TimeSpan.FromHours(3), "Test Zone", "TZT")));

    [Fact]
    public void FormatSlot_can_leave_out_the_zone() =>
        Assert.Equal("Thu Nov 19, 11:00 AM", UploadSchedule.FormatSlot(Utc(2026, 11, 19, 16, 0), Zone, includeZone: false));

    [Fact]
    public void A_slot_exactly_now_counts_as_missed() =>
        Assert.Equal(Utc(2026, 11, 20, 16, 0),
            UploadSchedule.MissedSlot(Utc(2026, 11, 20, 0, 0), Utc(2026, 11, 20, 16, 0), Times, Zone));
}
