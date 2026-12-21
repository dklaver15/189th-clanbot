using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Discord;

namespace ClanGuardBot.Services;

/// <summary>
/// Embeds for the Gray Zone Warfare lookups. The text comes from the game's wiki
/// under CC BY-SA 3.0, so each embed links its source page and ends with
/// <see cref="Credit"/>.
/// </summary>
public static partial class GzwEmbeds
{
    /// <summary>Attribution the wiki's license asks for, as Discord markdown.</summary>
    public const string Credit =
        "-# Data: [Gray Zone Warfare Wiki](https://gray-zone-warfare.fandom.com/wiki/Gray_Zone_Warfare_Wiki) " +
        "([CC BY-SA 3.0](https://creativecommons.org/licenses/by-sa/3.0/)) " +
        "via [GZW Data](https://gzw-data.dev), reformatted";

    private const string PriceCredit = "-# Sell price: [GZW Items](https://gzwitems.com)";
    private const string PriceCreditSource = "gzwitems.com";

    private const int MaxDescription = 4096;
    private const int MaxBriefing = 1200;
    private const int MaxObjectives = 2000;

    private static readonly Color Olive = new(0x6B7B3A);

    private static readonly string[] CategoriesFirst = { "Weapons", "Ammo", "Magazines" };

    private static readonly Dictionary<string, string> CategoryNames = new()
    {
        ["assault_scope"] = "Assault scopes",
        ["charging_handle"] = "Charging handles",
        ["drink"] = "Drinks",
        ["face_mask"] = "Face masks",
        ["hat"] = "Hats",
        ["iron_sight"] = "Iron sights",
        ["items"] = "Other",
        ["magnifier"] = "Magnifiers",
        ["receiver"] = "Receivers",
    };

    public static Embed BuildTask(GzwTask task)
    {
        var sb = new StringBuilder();

        var steps = SplitObjectives(task.Objectives);
        if (steps.Count > 0)
        {
            var list = string.Join('\n', steps.Select(s => "• " + Escape(s)));
            sb.Append("**Objectives**\n").Append(Truncate(list, MaxObjectives)).Append("\n\n");
        }

        if (!string.IsNullOrWhiteSpace(task.Briefing))
            sb.Append("**Briefing**\n").Append(Truncate(Escape(DropRepeatedSentences(task.Briefing)), MaxBriefing)).Append("\n\n");

        if (sb.Length == 0)
            sb.Append("The wiki has no objectives or briefing for this task yet.\n\n");

        var embed = Start("📋 " + task.Name, task.Name, sb.Append(Credit));

        var vendor = task.Vendor;
        if (vendor is not null && task.VendorRankRequired is { } rank) vendor += $" ({rank.ToLowerInvariant()})";
        AddField(embed, "Vendor", vendor);
        AddField(embed, "Location", task.Location);
        AddField(embed, "Type", task.TaskType);
        AddField(embed, "Faction", task.Faction);
        if (task.HiddenTask is "Yes" or "True") AddField(embed, "Hidden task", "Yes");
        if (task.Alternate != "N/A") AddField(embed, "Alternate task", task.Alternate);
        return embed.Build();
    }

    public static Embed BuildKey(GzwKey key)
    {
        var sb = new StringBuilder(string.IsNullOrWhiteSpace(key.Usage)
            ? "The wiki has no usage notes for this key yet."
            : Escape(key.Usage));

        sb.Append("\n\n").Append(Credit);
        if (key.SellPrice is not null && key.SellPriceSource == PriceCreditSource)
            sb.Append('\n').Append(PriceCredit);

        var embed = Start("🔑 " + key.Name, key.Name, sb);
        AddField(embed, "Location", key.Town);
        AddField(embed, "Map coordinates", key.MapLocation);
        AddField(embed, "Inside", key.RoomContains);
        AddField(embed, "Sells for", key.SellPrice);
        return embed.Build();
    }

    /// <summary>Who the vendor is, and how many items of each kind unlock at each rank.</summary>
    public static Embed BuildVendor(GzwVendor vendor, IReadOnlyList<GzwStock> stock, int taskCount)
    {
        var sb = new StringBuilder();
        if (vendor.Detail.Length > 0) sb.Append("**Name:** ").Append(Escape(vendor.Detail)).Append('\n');
        if (vendor.Sells is not null) sb.Append("**Sells:** ").Append(Escape(vendor.Sells)).Append('\n');
        if (vendor.Buys is not null) sb.Append("**Buys:** ").Append(Escape(vendor.Buys)).Append('\n');
        if (taskCount > 0) sb.Append("**Tasks:** ").Append(taskCount).Append('\n');
        if (stock.Count > 0) sb.Append("\nPick a `rank` to see those items and their prices.\n");

        var embed = Start("🛒 " + vendor.Name, vendor.Name, sb.Append('\n').Append(Credit));
        foreach (var rank in stock.GroupBy(s => s.Rank).OrderBy(g => g.Key))
        {
            var kinds = ByCategory(rank).Select(c => $"{c.Key} {c.Count()}");
            embed.AddField($"Rank {rank.Key}: {Items(rank.Count())}", Truncate(string.Join(" · ", kinds), 1024));
        }
        return embed.Build();
    }

    /// <summary>Everything that unlocks at one vendor rank, with prices.</summary>
    public static Embed BuildVendorRank(GzwVendor vendor, int rank, IReadOnlyList<GzwStock> stock)
    {
        var atRank = stock.Where(s => s.Rank == rank).ToList();
        var ending = "\n" + Credit;
        var sb = new StringBuilder($"{Items(atRank.Count)} unlocked at rank {rank}.\n\n");

        var shown = 0;
        foreach (var category in ByCategory(atRank))
        {
            var items = category
                .OrderBy(s => s.Item, StringComparer.OrdinalIgnoreCase)
                .Select(s => Escape(s.Item) + (s.BuyPrice is null ? "" : $" {s.BuyPrice}"));
            var line = $"**{category.Key}:** {string.Join(", ", items)}\n";
            if (sb.Length + line.Length + ending.Length + 40 > MaxDescription) break;
            sb.Append(line);
            shown += category.Count();
        }
        if (shown < atRank.Count) sb.Append($"…and {atRank.Count - shown} more on the wiki.\n");

        return Start($"🛒 {vendor.Name}: rank {rank}", vendor.Name, sb.Append(ending)).Build();
    }

    /// <summary>
    /// The API flattens a task's nested objective list into one run of text and
    /// repeats the sub-steps. This breaks it back up where a new instruction
    /// starts and drops the repeats.
    /// </summary>
    internal static IReadOnlyList<string> SplitObjectives(string? objectives)
    {
        if (string.IsNullOrWhiteSpace(objectives)) return [];

        // One wiki page's item table leaks into its objectives.
        var table = objectives.IndexOf(" Icon Item name", StringComparison.Ordinal);
        if (table >= 0) objectives = objectives[..table];

        return StepStart().Split(objectives)
            .Select(s => RepeatedPhrase().Replace(s.Trim(), "$1"))
            .Where(s => s.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    [GeneratedRegex(@"(?<!\band)\s+(?=(?:Access|Acquire|Activate|Ascertain|Assess|Boot up|Bring|Check|Clarify|Collect|Confirm|Copy|Decipher|Deliver|Determine|Disable|Disconnect|Eliminate|Ensure|Establish|Explore|Extract|Find|Gain|Gather|Go|Hack|Hand over|Head to|Initiate|Inspect|Investigate|Leave|Locate|Mark|Neutralize|Pick|Place|Plant|Provide|Read|Refrain|Report(?= [a-z])|Retrieve|Scout|Search|Secure|Shred|Survey|Take|Uncover|Upgrade|Use|Wait until)\s)")]
    private static partial Regex StepStart();

    [GeneratedRegex(@"\b(.{8,}) \1(?!\S)")]
    private static partial Regex RepeatedPhrase();

    /// <summary>Many briefings come back with their whole text doubled.</summary>
    internal static string DropRepeatedSentences(string text) =>
        string.Join(' ', SentenceEnd().Split(text.Trim()).Distinct());

    [GeneratedRegex(@"(?<=[.!?])\s+")]
    private static partial Regex SentenceEnd();

    private static IEnumerable<IGrouping<string, GzwStock>> ByCategory(IEnumerable<GzwStock> stock) =>
        stock.GroupBy(s => CategoryName(s.Category))
            .OrderBy(g => Array.IndexOf(CategoriesFirst, g.Key) is >= 0 and var i ? i : g.Key == "Other" ? 99 : 50)
            .ThenBy(g => g.Key, StringComparer.Ordinal);

    private static string CategoryName(string category)
    {
        if (CategoryNames.TryGetValue(category, out var name)) return name;
        name = category.Replace('_', ' ');
        return name.Length == 0 ? "Other" : char.ToUpper(name[0], CultureInfo.InvariantCulture) + name[1..];
    }

    private static string Items(int count) => count == 1 ? "1 item" : $"{count} items";

    private static EmbedBuilder Start(string title, string wikiPage, StringBuilder description) =>
        new EmbedBuilder()
            .WithTitle(Truncate(title, EmbedBuilder.MaxTitleLength))
            .WithUrl("https://gray-zone-warfare.fandom.com/wiki/" + Uri.EscapeDataString(wikiPage.Replace(' ', '_')))
            .WithColor(Olive)
            .WithDescription(description.ToString());

    private static void AddField(EmbedBuilder embed, string name, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
            embed.AddField(name, Truncate(Escape(value), 1024), inline: true);
    }

    private static string Escape(string s) => MarkdownChars().Replace(s, @"\$0");

    [GeneratedRegex(@"[\\*_~`|]")]
    private static partial Regex MarkdownChars();

    internal static string Truncate(string s, int max) => s.Length <= max ? s : s[..(max - 1)].TrimEnd() + "…";
}
