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
        Assert.Equal($"{WardogsGold.DownEmote} $7,668 (−2.7%)", WardogsGold.Move(c));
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
    public void A_price_below_most_of_the_last_weeks_is_cheap()
    {
        var v = WardogsGold.Rate(Sample())!; // only Dec 7 was lower

        Assert.Equal(new GoldValue(GoldRating.Cheap, DaysHigher: 12, DaysLower: 1, Compared: 13), v);
        Assert.Equal("🟢 **Cheap**: lower than 12 of the 13 days before it", WardogsGold.Describe(v));
    }

    [Fact]
    public void A_price_above_most_of_the_last_weeks_is_expensive()
    {
        var s = WardogsGold.Parse(SampleJson(TwoWeeks.Append((12, 10, 400_000L)).ToArray()))!;
        var v = WardogsGold.Rate(s)!;

        Assert.Equal(GoldRating.Expensive, v.Rating);
        Assert.Equal("🔴 **Expensive**: higher than 14 of the 14 days before it", WardogsGold.Describe(v));
    }

    [Fact]
    public void Rating_looks_back_four_weeks_only()
    {
        // Real prices Nov 13 – Dec 12 2026. The window is Nov 15 – Dec 12, so the
        // two older days don't count; the Season 3 spike in it keeps Dec 12 "normal".
        long[] prices =
        {
            842_752, 896_944, 896_944, 1_079_574, 1_254_108, 948_265, 682_500, 621_425,
            651_250, 651_250, 472_160, 383_870, 224_309, 290_032, 343_400, 320_050,
            320_050, 361_656, 347_190, 398_574, 381_250, 351_900, 309_569, 309_569,
            267_655, 279_608, 271_940, 304_978, 354_315, 394_128,
        };
        var first = new DateOnly(2026, 11, 13);
        var s = new GoldSnapshot(prices.Select((p, i) => new GoldDay(first.AddDays(i), p)).ToList(), DateTime.UtcNow);
        var v = WardogsGold.Rate(s)!;

        Assert.Equal(new GoldValue(GoldRating.Normal, DaysHigher: 10, DaysLower: 17, Compared: 27), v);
        Assert.Equal("🟡 **Normal**: higher than 17 and lower than 10 of the 27 days before it", WardogsGold.Describe(v));
    }

    [Fact]
    public void Too_little_history_gets_no_rating()
    {
        var s = WardogsGold.Parse(SampleJson(TwoWeeks.Skip(2).ToArray()))!; // 11 earlier days

        Assert.Null(WardogsGold.Rate(s));
        Assert.DoesNotContain("**Cheap**", WardogsGoldEmbeds.BuildDrop(s).Description);
        Assert.DoesNotContain("**Cheap**", WardogsGoldEmbeds.BuildPrice(s, Dec9).Description);
    }

    [Fact]
    public void Both_embeds_carry_the_rating()
    {
        const string line = "\n🟢 **Cheap**: lower than 12 of the 13 days before it.";

        Assert.Contains(line, WardogsGoldEmbeds.BuildDrop(Sample()).Description);
        Assert.Contains(line, WardogsGoldEmbeds.BuildPrice(Sample(), Dec9).Description);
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
        Assert.Equal($"{WardogsGold.UpEmote} $11,953 (+4.5%)", WardogsGold.Move(WardogsGold.DayChange(up)!));
        Assert.Equal("No change", WardogsGold.Move(WardogsGold.DayChange(same)!));
    }

    [Fact]
    public void Drop_embed_says_how_much_and_credits_the_source()
    {
        var embed = WardogsGoldEmbeds.BuildDrop(Sample());

        Assert.StartsWith("**Dec 9 price: $271,940** cash for one gold bar", embed.Description);
        Assert.Contains("down **$7,668 (−2.7%)** from Dec 8's $279,608.", embed.Description);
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

        Assert.StartsWith("**Dec 9 price: $271,940** cash for one gold bar.", embed.Description);
        Assert.DoesNotContain("isn't out yet", embed.Description);
        Assert.Contains(WardogsGoldService.Credit, embed.Description);

        var week = embed.Fields.Single(f => f.Name == "Last 7 days").Value.Split('\n');
        Assert.Equal(7, week.Length);
        Assert.Equal($"`Dec 9 ` $271,940 {WardogsGold.DownEmote} 2.7%", week[0]);
        Assert.Equal($"`Dec 8 ` $279,608 {WardogsGold.UpEmote} 4.5%", week[1]);
        Assert.Equal("`Dec 6 ` $309,569 ±0%", week[3]);
    }

    [Fact]
    public void Price_embed_says_when_todays_price_isnt_out_yet()
    {
        var embed = WardogsGoldEmbeds.BuildPrice(Sample(), Dec9.AddDays(1));

        Assert.StartsWith("**Dec 9 price: $271,940** cash for one gold bar.", embed.Description);
        Assert.Contains("Dec 10's price isn't out yet", embed.Description);
    }
}

public class WardogsGoldChartTests
{
    private static GoldSnapshot Snapshot(params long[] prices)
    {
        var first = new DateOnly(2026, 12, 10).AddDays(-(prices.Length - 1));
        return new GoldSnapshot(prices.Select((p, i) => new GoldDay(first.AddDays(i), p)).ToList(), DateTime.UtcNow);
    }

    [Theory]
    [InlineData(1_312_000, 250_000, 1_500_000)]
    [InlineData(399_000, 100_000, 400_000)]
    [InlineData(271_940, 50_000, 300_000)]
    public void Axis_uses_round_steps_that_reach_the_highest_price(long highest, long step, long max)
    {
        Assert.Equal((step, max), WardogsGoldChartRenderer.Scale(highest));
    }

    [Theory]
    [InlineData(0, "$0")]
    [InlineData(250_000, "$250k")]
    [InlineData(1_250_000, "$1.25M")]
    [InlineData(1_500_000, "$1.5M")]
    public void Axis_labels_are_short(long value, string label)
    {
        Assert.Equal(label, WardogsGoldChartRenderer.AxisLabel(value));
    }

    [Fact]
    public void Renders_a_png_for_a_month_or_a_single_day()
    {
        byte[] pngSignature = { 0x89, 0x50, 0x4E, 0x47 };

        var month = WardogsGoldChartRenderer.Render(Snapshot(
            Enumerable.Range(0, 40).Select(i => 250_000L + i * 17_000 % 300_000).ToArray()));
        var single = WardogsGoldChartRenderer.Render(Snapshot(271_940));

        Assert.Equal(pngSignature, month[..4]);
        Assert.Equal(pngSignature, single[..4]);
    }

    [Fact]
    public void Embeds_point_at_the_chart_only_when_it_is_attached()
    {
        var s = Snapshot(279_608, 271_940);
        var url = "attachment://" + WardogsGoldChartRenderer.FileName;

        Assert.Equal(url, WardogsGoldEmbeds.BuildDrop(s, withChart: true).Image?.Url);
        Assert.Equal(url, WardogsGoldEmbeds.BuildPrice(s, new DateOnly(2026, 12, 10), withChart: true).Image?.Url);
        Assert.Null(WardogsGoldEmbeds.BuildDrop(s).Image);
    }
}
