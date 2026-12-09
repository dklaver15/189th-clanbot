using System.Text;
using Discord;

namespace ClanGuardBot.Services;

/// <summary>
/// Embeds for the WARDOGS gold price: the daily drop announcement and the
/// <c>/wardogs-gold</c> price card. Both end with the data credit
/// (<see cref="WardogsGoldService.Credit"/>) the source's licence asks for.
/// </summary>
public static class WardogsGoldEmbeds
{
    private static readonly Color Gold = new(0xD4AF37);
    private const string Footer = "WARDOGS sets a new gold price every day at 00:00 UTC";

    /// <summary>The "gold price went down today" announcement.</summary>
    public static Embed BuildDrop(GoldSnapshot s)
    {
        var change = WardogsGold.DayChange(s)!;
        var latest = s.Latest;
        var since = change.From.Day == latest.Day.AddDays(-1)
            ? "yesterday"
            : WardogsGold.ShortDate(change.From.Day);

        var sb = new StringBuilder()
            .Append("One gold bar now costs **").Append(WardogsGold.Cash(latest.Price)).Append("** cash, down **")
            .Append(WardogsGold.Cash(-change.Amount)).Append(" (").Append(WardogsGold.SignedPercent(change.Percent))
            .Append(")** from ").Append(WardogsGold.Cash(change.From.Price)).Append(' ').Append(since).Append('.');

        var (low30, _) = WardogsGold.Range(s, 30);
        if (low30.Day == latest.Day && s.Days.Count > 1)
            sb.Append("\n\n🏷️ That's the lowest price in the last 30 days.");

        sb.Append("\n\n").Append(WardogsGoldService.Credit);

        var embed = new EmbedBuilder()
            .WithTitle("📉 WARDOGS gold price dropped")
            .WithColor(Gold)
            .WithDescription(sb.ToString())
            .WithFooter(Footer);

        AddTrendFields(embed, s);
        return embed.Build();
    }

    /// <summary>The <c>/wardogs-gold</c> card: today's price, recent moves and the last week.</summary>
    public static Embed BuildPrice(GoldSnapshot s, DateOnly todayUtc)
    {
        var latest = s.Latest;
        var sb = new StringBuilder();

        if (latest.Day == todayUtc)
            sb.Append("One gold bar costs **").Append(WardogsGold.Cash(latest.Price)).Append("** cash today.");
        else
            sb.Append("One gold bar cost **").Append(WardogsGold.Cash(latest.Price)).Append("** cash on ")
              .Append(WardogsGold.ShortDate(latest.Day))
              .Append(". Today's price isn't out yet; it usually shows up a few minutes after 00:00 UTC.");

        var checkedUnix = new DateTimeOffset(DateTime.SpecifyKind(s.CheckedAtUtc, DateTimeKind.Utc)).ToUnixTimeSeconds();
        sb.Append("\n-# Checked <t:").Append(checkedUnix).Append(":R>");
        sb.Append("\n\n").Append(WardogsGoldService.Credit);

        var embed = new EmbedBuilder()
            .WithTitle("🪙 WARDOGS gold price")
            .WithColor(Gold)
            .WithDescription(sb.ToString())
            .WithFooter(Footer);

        if (WardogsGold.DayChange(s) is { } day)
            embed.AddField("Since " + WardogsGold.ShortDate(day.From.Day), WardogsGold.Move(day), inline: true);

        AddTrendFields(embed, s);

        var week = s.Days.TakeLast(7).Reverse().ToList();
        if (week.Count > 1)
            embed.AddField("Last " + week.Count + " days", FormatHistory(s, week));

        return embed.Build();
    }

    private static void AddTrendFields(EmbedBuilder embed, GoldSnapshot s)
    {
        if (WardogsGold.ChangeOver(s, 7) is { } week)
            embed.AddField("7 days", WardogsGold.Move(week), inline: true);

        var (low, high) = WardogsGold.Range(s, 30);
        embed.AddField("30-day low", $"{WardogsGold.Cash(low.Price)} ({WardogsGold.ShortDate(low.Day)})", inline: true);
        embed.AddField("30-day high", $"{WardogsGold.Cash(high.Price)} ({WardogsGold.ShortDate(high.Day)})", inline: true);
    }

    /// <summary>One line per day, newest first: "`Dec 9 ` $271,940  ▼ 2.7%".</summary>
    private static string FormatHistory(GoldSnapshot s, IReadOnlyList<GoldDay> newestFirst)
    {
        var index = s.Days.Select((d, i) => (d.Day, i)).ToDictionary(x => x.Day, x => x.i);
        var lines = newestFirst.Select(d =>
        {
            var i = index[d.Day];
            var move = i > 0 ? new GoldChange(s.Days[i - 1], d) : null;
            var arrow = move switch
            {
                null => "",
                { Amount: < 0 } => " ▼ " + WardogsGold.SignedPercent(move.Percent).TrimStart('−'),
                { Amount: > 0 } => " ▲ " + WardogsGold.SignedPercent(move.Percent).TrimStart('+'),
                _ => " ±0%",
            };
            return $"`{WardogsGold.ShortDate(d.Day),-6}` {WardogsGold.Cash(d.Price)}{arrow}";
        });
        return string.Join('\n', lines);
    }
}
