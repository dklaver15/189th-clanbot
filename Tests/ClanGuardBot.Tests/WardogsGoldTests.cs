using ClanGuardBot.Services;

namespace ClanGuardBot.Tests;

public class WardogsGoldTests
{
    private static long Ms(int month, int day) =>
        new DateTimeOffset(2026, month, day, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();

    private static readonly DateOnly Dec9 = new(2026, 12, 9);

    // Shaped like wardogserverlist.com /api/gold-bars; prices are the real Nov 26 – Dec 9 2026 rates.
    private static string SampleJson(params (int Month, int Day, long Price)[] days)
    {
        var points = string.Join(",", days.Select(d => $"[{Ms(d.Month, d.Day)},{d.Price}]"));
        var last = days[^1];
        return $$"""
        {
          "unit": "cash per gold bar",
          "checkedAt": {{Ms(12, 9) + 3_600_000}},
          "changedAt": {{Ms(12, 9) + 120_000}},
          "latest": { "ts": {{Ms(last.Month, last.Day)}}, "price": {{last.Price}} },
          "points": [{{points}}],
          "players": [[{{Ms(12, 8)}}, 25000, 24]]
        }
        """;
    }

    private static readonly (int, int, long)[] TwoWeeks =
    {
        (11, 26, 290_000), (11, 27, 343_000), (11, 28, 320_000), (11, 29, 320_000),
        (11, 30, 362_000), (12, 1, 347_000), (12, 2, 399_000), (12, 3, 381_000),
        (12, 4, 351_900), (12, 5, 309_569), (12, 6, 309_569), (12, 7, 267_655),
        (12, 8, 279_608), (12, 9, 271_940),
    };

    private static GoldSnapshot Sample() => WardogsGold.Parse(SampleJson(TwoWeeks))!;

    [Fact]
    public void Parse_reads_every_day_oldest_first()
    {
        var s = Sample();

        Assert.Equal(14, s.Days.Count);
        Assert.Equal(new GoldDay(new DateOnly(2026, 11, 26), 290_000), s.Days[0]);
        Assert.Equal(new GoldDay(Dec9, 271_940), s.Latest);
        Assert.Equal(new GoldDay(new DateOnly(2026, 12, 8), 279_608), s.Previous);
        Assert.Equal(new DateTime(2026, 12, 9, 1, 0, 0, DateTimeKind.Utc), s.CheckedAtUtc);
    }

    [Fact]
    public void Parse_falls_back_to_latest_and_rejects_empty_answers()
    {
        var onlyLatest = WardogsGold.Parse($$"""{"latest":{"ts":{{Ms(12, 9)}},"price":271940},"points":[]}""");
        Assert.Equal(new GoldDay(Dec9, 271_940), onlyLatest!.Latest);
        Assert.Null(onlyLatest.Previous);

        Assert.Null(WardogsGold.Parse("""{"points":[]}"""));
        Assert.Null(WardogsGold.Parse("""{"points":[[1796774400000,0]]}"""));
    }

    [Fact]
    public void Day_change_compares_with_the_day_before()
    {
        var c = WardogsGold.DayChange(Sample())!;

        Assert.Equal(-7_668, c.Amount);
        Assert.Equal("−2.7%", WardogsGold.SignedPercent(c.Percent));
        Assert.Equal("▼ $7,668 (−2.7%)", WardogsGold.Move(c));
    }

    [Fact]
    public void Seven_day_change_and_thirty_day_range()
    {
        var s = Sample();

        var week = WardogsGold.ChangeOver(s, 7)!;
        Assert.Equal(new DateOnly(2026, 12, 2), week.From.Day);
        Assert.Equal("−31.8%", WardogsGold.SignedPercent(week.Percent)); // matches wardogstracker.gg's 7d figure

        Assert.Null(WardogsGold.ChangeOver(s, 30)); // history starts Nov 26

        var (low, high) = WardogsGold.Range(s, 30);
        Assert.Equal(new DateOnly(2026, 12, 7), low.Day);
        Assert.Equal(399_000, high.Price);
    }

    [Fact]
    public void A_lower_price_today_is_a_drop_to_announce()
    {
        var s = Sample();

        Assert.True(WardogsGold.IsDrop(s));
        Assert.True(WardogsGold.IsNewToday(s, Dec9, lastEvaluated: null));
        Assert.True(WardogsGold.IsNewToday(s, Dec9, lastEvaluated: new DateOnly(2026, 12, 8)));
    }

    [Fact]
    public void A_day_is_only_looked_at_once()
    {
        Assert.False(WardogsGold.IsNewToday(Sample(), Dec9, lastEvaluated: Dec9));
    }

    [Fact]
    public void Yesterdays_price_is_never_announced_late()
    {
        // The bot was down over midnight and today's price isn't in yet.
        Assert.False(WardogsGold.IsNewToday(Sample(), Dec9.AddDays(1), lastEvaluated: new DateOnly(2026, 12, 8)));
    }

    [Fact]
    public void A_rise_or_an_unchanged_price_is_not_a_drop()
    {
        var up = WardogsGold.Parse(SampleJson((12, 7, 267_655), (12, 8, 279_608)))!;
        var same = WardogsGold.Parse(SampleJson((12, 5, 309_569), (12, 6, 309_569)))!;
        var single = WardogsGold.Parse(SampleJson((12, 9, 271_940)))!;

        Assert.False(WardogsGold.IsDrop(up));
        Assert.False(WardogsGold.IsDrop(same));
        Assert.False(WardogsGold.IsDrop(single));
        Assert.Equal("▲ $11,953 (+4.5%)", WardogsGold.Move(WardogsGold.DayChange(up)!));
        Assert.Equal("No change", WardogsGold.Move(WardogsGold.DayChange(same)!));
    }

    [Fact]
    public void Drop_embed_says_how_much_and_credits_the_source()
    {
        var embed = WardogsGoldEmbeds.BuildDrop(Sample());

        Assert.Contains("**$271,940**", embed.Description);
        Assert.Contains("$7,668 (−2.7%)", embed.Description);
        Assert.Contains("from $279,608 yesterday", embed.Description);
        Assert.Contains(WardogsGoldService.Credit, embed.Description);
        Assert.DoesNotContain("lowest price", embed.Description); // Dec 7 was lower
    }

    [Fact]
    public void Drop_embed_flags_a_thirty_day_low()
    {
        var s = WardogsGold.Parse(SampleJson((12, 7, 267_655), (12, 8, 279_608), (12, 9, 250_000)))!;

        Assert.Contains("lowest price in the last 30 days", WardogsGoldEmbeds.BuildDrop(s).Description);
    }

    [Fact]
    public void Price_embed_shows_today_the_last_week_and_the_credit()
    {
        var embed = WardogsGoldEmbeds.BuildPrice(Sample(), Dec9);

        Assert.Contains("**$271,940** cash today", embed.Description);
        Assert.Contains(WardogsGoldService.Credit, embed.Description);

        var week = embed.Fields.Single(f => f.Name == "Last 7 days").Value.Split('\n');
        Assert.Equal(7, week.Length);
        Assert.Equal("`Dec 9 ` $271,940 ▼ 2.7%", week[0]);
        Assert.Equal("`Dec 8 ` $279,608 ▲ 4.5%", week[1]);
        Assert.Equal("`Dec 6 ` $309,569 ±0%", week[3]);
    }

    [Fact]
    public void Price_embed_says_when_todays_price_isnt_out_yet()
    {
        var embed = WardogsGoldEmbeds.BuildPrice(Sample(), Dec9.AddDays(1));

        Assert.Contains("cost **$271,940** cash on Dec 9", embed.Description);
        Assert.Contains("isn't out yet", embed.Description);
    }
}
