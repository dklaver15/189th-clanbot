using System.Globalization;
using System.Text;
using ClanGuardBot.Models;
using Discord;

namespace ClanGuardBot.Services;

/// <summary>Embeds and buttons for the Gray Zone Warfare hideout planner.</summary>
public static class GzwHideoutEmbeds
{
    // Custom ids: gzwh:plan:<upgradeId> and gzwh:built.
    public const string IdPrefix = "gzwh:";
    public const string PlanPrefix = IdPrefix + "plan:";
    public const string BuiltId = IdPrefix + "built";

    private const string WikiPage = "Hideout";
    private const int MaxMenuOptions = 25;
    private const int MaxTopMaterials = 15;
    private const int MaxNamesPerMaterial = 6;
    private const int MaxNamesForOneMaterial = 30;

    /// <summary>A station's levels, what each needs and what it gives.</summary>
    public static Embed BuildStation(GzwStation station)
    {
        var embed = GzwEmbeds.Start("🔧 " + station.Name, WikiPage, new StringBuilder(GzwEmbeds.Credit));
        foreach (var level in station.Levels)
        {
            var (materials, cash) = GzwHideout.ShoppingList([level]);
            var text = Lines(materials, cash);
            // The wiki writes a bonus it doesn't know the size of as "+ x".
            if (level.Function is { } gives)
                text += $"\n*Gives {GzwEmbeds.Escape(gives.Replace("+ x ", "").Replace("+ ", "+"))}*";
            embed.AddField($"Level {level.Level}", GzwEmbeds.Truncate(text, 1024), inline: true);
        }
        return embed.Build();
    }

    public static MessageComponent StationButtons(GzwStation station)
    {
        var builder = new ComponentBuilder();
        foreach (var level in station.Levels.Take(5))
            builder.WithButton($"Plan level {level.Level}", PlanPrefix + level.Id, ButtonStyle.Primary);
        return builder.Build();
    }

    /// <summary>A member's planned upgrades and everything they need for them.</summary>
    public static Embed BuildPlan(IReadOnlyList<GzwHideoutPlan> plan, IReadOnlyList<GzwUpgrade> upgrades)
    {
        var sb = new StringBuilder();
        if (plan.Count == 0)
        {
            sb.Append("Nothing planned yet. Run `/gzw-hideout` with a station and press **Plan** on the levels you want.\n\n");
        }
        else
        {
            sb.Append($"**Planned ({plan.Count})**\n");
            foreach (var item in Sorted(plan)) sb.Append("• ").Append(GzwEmbeds.Escape(item.UpgradeTitle)).Append('\n');

            var (materials, cash) = GzwHideout.ShoppingList(Planned(plan, upgrades));
            if (materials.Count > 0 || cash > 0)
                sb.Append("\n**Materials for all of it**\n").Append(Lines(materials, cash)).Append('\n');
            sb.Append('\n');
        }
        return GzwEmbeds.Start("🔧 Your hideout plan", WikiPage, sb.Append(GzwEmbeds.Credit)).Build();
    }

    /// <summary>The menu to tick off finished upgrades. Null when nothing is planned.</summary>
    public static MessageComponent? PlanMenu(IReadOnlyList<GzwHideoutPlan> plan)
    {
        if (plan.Count == 0) return null;

        var options = Sorted(plan).Take(MaxMenuOptions).ToList();
        var menu = new SelectMenuBuilder()
            .WithCustomId(BuiltId)
            .WithPlaceholder("Mark upgrades as built")
            .WithMinValues(1)
            .WithMaxValues(options.Count);
        foreach (var item in options) menu.AddOption(GzwEmbeds.Truncate(item.UpgradeTitle, 100), item.UpgradeId);
        return new ComponentBuilder().WithSelectMenu(menu).Build();
    }

    /// <summary>What everyone's plans need added together. Null when nobody has planned anything.</summary>
    public static Embed? BuildClanMaterials(IReadOnlyList<GzwHideoutPlan> plans, IReadOnlyList<GzwUpgrade> upgrades)
    {
        var (materials, _) = GzwHideout.ShoppingList(Planned(plans, upgrades));
        if (materials.Count == 0) return null;

        var sb = new StringBuilder("What everyone's planned hideout upgrades need.\n\n");
        foreach (var material in materials.Take(MaxTopMaterials))
            sb.Append($"**{material.Quantity} {GzwEmbeds.Escape(material.Name)}**: ")
                .Append(Needing(material.Name, plans, upgrades, MaxNamesPerMaterial)).Append('\n');
        if (materials.Count > MaxTopMaterials)
            sb.Append($"…and {materials.Count - MaxTopMaterials} more materials\n");

        return GzwEmbeds.Start("🧰 Materials the clan needs", WikiPage, sb.Append('\n').Append(GzwEmbeds.Credit)).Build();
    }

    /// <summary>Who needs a material and which upgrades use it, to decide whether it's worth carrying out.</summary>
    public static Embed BuildMaterial(
        GzwMaterial material, IReadOnlyList<GzwHideoutPlan> plans, IReadOnlyList<GzwUpgrade> upgrades)
    {
        var needing = Needing(material.Name, plans, upgrades, MaxNamesForOneMaterial);
        var sb = new StringBuilder("**Needed now**\n")
            .Append(needing.Length > 0 ? needing : "Nobody has planned an upgrade that uses it.")
            .Append($"\n\n**Used in** ({material.Total} to build everything)\n");
        foreach (var (upgrade, quantity) in material.Uses.OrderBy(u => u.Upgrade.Title, StringComparer.OrdinalIgnoreCase))
            sb.Append($"• {GzwEmbeds.Escape(upgrade.Title)}: {quantity}\n");
        return GzwEmbeds.Start("🧰 " + material.Name, WikiPage, sb.Append('\n').Append(GzwEmbeds.Credit)).Build();
    }

    /// <summary>"@Alice 12, @Bob 4", whoever needs most first.</summary>
    private static string Needing(
        string material, IReadOnlyList<GzwHideoutPlan> plans, IReadOnlyList<GzwUpgrade> upgrades, int max)
    {
        var members = plans
            .GroupBy(p => p.UserId)
            .Select(g => (UserId: g.Key, Quantity: Planned(g, upgrades)
                .SelectMany(u => u.Requirements ?? []).Where(r => r.Name == material).Sum(r => r.Quantity)))
            .Where(m => m.Quantity > 0)
            .OrderByDescending(m => m.Quantity)
            .ToList();
        var text = string.Join(", ", members.Take(max).Select(m => $"{MentionUtils.MentionUser(m.UserId)} {m.Quantity}"));
        return members.Count > max ? $"{text} and {members.Count - max} more" : text;
    }

    private static IEnumerable<GzwUpgrade> Planned(IEnumerable<GzwHideoutPlan> plans, IReadOnlyList<GzwUpgrade> upgrades) =>
        plans.Join(upgrades, p => p.UpgradeId, u => u.Id, (_, u) => u);

    private static IEnumerable<GzwHideoutPlan> Sorted(IEnumerable<GzwHideoutPlan> plan) =>
        plan.OrderBy(p => p.UpgradeTitle, StringComparer.OrdinalIgnoreCase);

    private static string Lines(IReadOnlyList<GzwRequirement> materials, int cash)
    {
        var lines = materials.Select(m => $"{m.Quantity} {GzwEmbeds.Escape(m.Name)}");
        if (cash > 0) lines = lines.Append("$" + cash.ToString("N0", CultureInfo.InvariantCulture));
        return string.Join('\n', lines);
    }
}
