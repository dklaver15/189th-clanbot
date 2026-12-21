using System.Text;
using ClanGuardBot.Models;
using Discord;

namespace ClanGuardBot.Services;

/// <summary>Embeds and buttons for the Gray Zone Warfare task tracker and squad posts.</summary>
public static class GzwTrackerEmbeds
{
    // Custom ids: gzw:need|done|squad:<taskId>, gzw:join|leave|close:<squadId>,
    // gzw:pings:on|off and gzw:finish.
    public const string IdPrefix = "gzw:";
    public const string FinishId = IdPrefix + "finish";

    private const int MaxListLength = 3500;
    private const int MaxMenuOptions = 25;
    private const int MaxTopTasks = 10;
    private const int MaxNamesPerTask = 8;

    public static MessageComponent TaskButtons(GzwTask task) =>
        new ComponentBuilder()
            .WithButton("I need this", $"{IdPrefix}need:{task.Id}", ButtonStyle.Primary)
            .WithButton("Done", $"{IdPrefix}done:{task.Id}", ButtonStyle.Secondary)
            .WithButton("Find squad", $"{IdPrefix}squad:{task.Id}", ButtonStyle.Success)
            .Build();

    /// <summary>
    /// A member's needed tasks by region, so one trip can cover several.
    /// <paramref name="othersNeeding"/> says how many other members need a task.
    /// </summary>
    public static Embed BuildList(
        string title,
        IReadOnlyList<GzwMemberTask> marked,
        IReadOnlyList<GzwTask> tasks,
        IReadOnlyList<GzwRegion> regions,
        Func<string, int> othersNeeding)
    {
        var needed = marked.Where(m => m.Status == GzwTaskStatus.Needed).ToList();
        var sb = new StringBuilder();

        if (needed.Count == 0)
            sb.Append("No tasks marked as needed. Look one up with `/gzw-task` and press **I need this**.\n\n");

        var byId = tasks.DistinctBy(t => t.Id).ToDictionary(t => t.Id);
        var shown = 0;
        foreach (var region in needed
            .Select(m => byId.GetValueOrDefault(m.TaskId) ?? new GzwTask(m.TaskId, m.TaskName))
            .GroupBy(t => RegionHeading(GzwRegions.Find(t.Location, regions)))
            .OrderBy(g => g.Key.Order).ThenBy(g => g.Key.Name, StringComparer.Ordinal))
        {
            var block = new StringBuilder("**").Append(GzwEmbeds.Escape(region.Key.Name)).Append("**\n");
            foreach (var task in region.OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase))
            {
                block.Append("• ").Append(GzwEmbeds.Escape(task.Name));
                if (task.Vendor is not null) block.Append(" (").Append(GzwEmbeds.Escape(task.Vendor)).Append(')');
                if (othersNeeding(task.Id) is > 0 and var others)
                    block.Append(others == 1 ? ", 1 other needs it" : $", {others} others need it");
                block.Append('\n');
            }
            if (sb.Length + block.Length > MaxListLength) break;
            sb.Append(block).Append('\n');
            shown += region.Count();
        }
        if (shown < needed.Count) sb.Append($"…and {needed.Count - shown} more.\n\n");

        sb.Append($"**Done:** {marked.Count - needed.Count} of {tasks.Count}\n\n").Append(GzwEmbeds.Credit);
        return Start(title, sb);
    }

    /// <summary>The menu to finish tasks and the ping switch, for a member's own list.</summary>
    public static MessageComponent ListComponents(IReadOnlyList<GzwMemberTask> marked, bool pingsOn)
    {
        var builder = new ComponentBuilder();

        var needed = marked
            .Where(m => m.Status == GzwTaskStatus.Needed)
            .OrderBy(m => m.TaskName, StringComparer.OrdinalIgnoreCase)
            .Take(MaxMenuOptions).ToList();
        if (needed.Count > 0)
        {
            var menu = new SelectMenuBuilder()
                .WithCustomId(FinishId)
                .WithPlaceholder("Mark tasks as done")
                .WithMinValues(1)
                .WithMaxValues(needed.Count);
            foreach (var task in needed) menu.AddOption(GzwEmbeds.Truncate(task.TaskName, 100), task.TaskId);
            builder.WithSelectMenu(menu);
        }

        return builder
            .WithButton(pingsOn ? "Turn squad pings off" : "Turn squad pings on",
                $"{IdPrefix}pings:{(pingsOn ? "off" : "on")}", ButtonStyle.Secondary, row: 1)
            .Build();
    }

    /// <summary>The tasks the most members need. Null when nobody has marked any.</summary>
    public static Embed? BuildMostNeeded(IReadOnlyList<GzwMemberTask> needed, IReadOnlyList<GzwTask> tasks)
    {
        if (needed.Count == 0) return null;

        var byId = tasks.DistinctBy(t => t.Id).ToDictionary(t => t.Id);
        var sb = new StringBuilder("Run `/gzw-squad-up` with one of these to find a squad.\n\n");
        foreach (var group in needed
            .GroupBy(n => n.TaskId)
            .OrderByDescending(g => g.Count()).ThenBy(g => g.First().TaskName, StringComparer.OrdinalIgnoreCase)
            .Take(MaxTopTasks))
        {
            var detail = byId.GetValueOrDefault(group.Key)?.Detail ?? "";
            sb.Append("**").Append(GzwEmbeds.Escape(group.First().TaskName)).Append("**");
            if (detail.Length > 0) sb.Append(" (").Append(GzwEmbeds.Escape(detail)).Append(')');
            sb.Append('\n').AppendJoin(", ", group.Take(MaxNamesPerTask).Select(n => MentionUtils.MentionUser(n.UserId)));
            if (group.Count() > MaxNamesPerTask) sb.Append($" and {group.Count() - MaxNamesPerTask} more");
            sb.Append("\n\n");
        }
        return Start("🎯 Most needed tasks", sb.Append(GzwEmbeds.Credit));
    }

    /// <summary>A squad post. <paramref name="members"/> starts with the leader.</summary>
    public static Embed BuildSquad(
        GzwSquad squad, GzwTask task, IReadOnlyList<ulong> members, IReadOnlyList<GzwRegion> regions, bool open)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < GzwTrackerStore.SquadSize; i++)
        {
            if (i < members.Count)
                sb.Append($"{i + 1}. {MentionUtils.MentionUser(members[i])}{(i == 0 ? " (leader)" : "")}\n");
            else if (open)
                sb.Append($"{i + 1}. *Open*\n");
        }

        if (open)
        {
            sb.Append('\n').Append(CanShare(task)
                ? "Don't accept this task in game yet. Once you're squadded up, the leader can accept it for everyone."
                : "The game doesn't let squads share this task, so everyone has to accept it themselves.");
            var closes = new DateTimeOffset(
                DateTime.SpecifyKind(squad.CreatedAtUtc + GzwTrackerStore.SquadOpenFor, DateTimeKind.Utc));
            sb.Append($"\n\nCloses <t:{closes.ToUnixTimeSeconds()}:R>.");
        }
        sb.Append("\n\n").Append(GzwEmbeds.Credit);

        var embed = GzwEmbeds.Start((open ? "🪖 Squad up: " : "🔒 Squad closed: ") + task.Name, task.Name, sb);
        GzwEmbeds.AddField(embed, "Vendor", task.Vendor);
        GzwEmbeds.AddField(embed, "Location", task.Location);
        if (GzwRegions.Find(task.Location, regions) is [var region])
            GzwEmbeds.AddField(embed, "Landing zones", GzwEmbeds.LandingZones(region));
        return embed.Build();
    }

    public static MessageComponent SquadButtons(GzwSquad squad, int memberCount, bool open) =>
        !open
            ? new ComponentBuilder().Build()
            : new ComponentBuilder()
                .WithButton("Join", $"{IdPrefix}join:{squad.Id}", ButtonStyle.Success,
                    disabled: memberCount >= GzwTrackerStore.SquadSize)
                .WithButton("Leave", $"{IdPrefix}leave:{squad.Id}", ButtonStyle.Secondary)
                .WithButton("Close", $"{IdPrefix}close:{squad.Id}", ButtonStyle.Danger)
                .Build();

    /// <summary>
    /// The message for a new join: it pings the leader, or the whole squad once
    /// it's full. Null when everyone it would ping has pings off.
    /// </summary>
    public static (string Text, List<ulong> Pings)? BuildJoinNotice(
        GzwSquad squad, IReadOnlyList<ulong> members, ulong joined, IReadOnlySet<ulong> pingsOff, string postUrl)
    {
        var full = members.Count >= GzwTrackerStore.SquadSize;
        var pings = (full ? members : members.Take(1)).Where(m => !pingsOff.Contains(m)).ToList();
        if (pings.Count == 0) return null;

        var task = $"[{GzwEmbeds.Escape(squad.TaskName)}](<{postUrl}>)";
        var text = full
            ? $"{string.Join(' ', members.Select(MentionUtils.MentionUser))} Your squad for {task} is full. Time to deploy!"
            : $"{MentionUtils.MentionUser(members[0])}, {MentionUtils.MentionUser(joined)} joined your squad for {task} " +
              $"({members.Count} of {GzwTrackerStore.SquadSize}).";
        return (text, pings);
    }

    // Patch 0.4.5's squad task sharing leaves out boss and Chameleon tasks.
    internal static bool CanShare(GzwTask task) =>
        !task.Name.StartsWith("Like a Boss", StringComparison.OrdinalIgnoreCase)
        && !task.Name.StartsWith("Chameleon", StringComparison.OrdinalIgnoreCase);

    private static (int Order, string Name) RegionHeading(List<GzwRegion> regions) => regions.Count switch
    {
        0 => (2, "Elsewhere"),
        1 => (0, regions[0].Name),
        _ => (1, "Several regions"),
    };

    private static Embed Start(string title, StringBuilder description) =>
        new EmbedBuilder()
            .WithTitle(GzwEmbeds.Truncate(title, EmbedBuilder.MaxTitleLength))
            .WithColor(GzwEmbeds.Olive)
            .WithDescription(description.ToString())
            .Build();
}
