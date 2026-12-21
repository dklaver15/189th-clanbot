using ClanGuardBot.Data;
using ClanGuardBot.Handlers;
using ClanGuardBot.Models;
using ClanGuardBot.Services;
using Discord;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace ClanGuardBot.Tests;

public sealed class GzwTrackerTests : IDisposable
{
    private const ulong Guild = 1, Alice = 10, Bob = 11, Cara = 12, Dan = 13, Eve = 14;
    private static readonly DateTime Now = new(2026, 12, 21, 20, 0, 0, DateTimeKind.Utc);

    private static readonly GzwTask Favor = new("a-small-favor", "A Small Favor", "Turncoat", "Fort Narith");
    private static readonly GzwTask Stroll = new("fort-narith-stroll", "Fort Narith Stroll", "Handshake", "Fort Narith");
    private static readonly GzwTask Recon = new("first-recon", "First Recon", "Handshake", "Fort Narith, Tiger Bay");
    private static readonly GzwTask Cleaner = new("the-cleaner", "The Cleaner", "Handshake", "Lamang Island");
    private static readonly GzwTask[] Tasks = { Favor, Stroll, Recon, Cleaner };
    private static readonly GzwRegion[] Regions =
        { new("fort-narith", "Fort Narith", LzCallsign: "DELTA"), new("tiger-bay", "Tiger Bay", LzCallsign: "JULIET") };

    private readonly TestDb _db = new();

    public void Dispose() => _db.Dispose();

    private async Task MarkAsync(ulong user, GzwTask task, GzwTaskStatus status = GzwTaskStatus.Needed)
    {
        using var db = _db.NewContext();
        await GzwTrackerStore.ToggleAsync(db, Guild, user, task, status, Now);
    }

    [Fact]
    public async Task Marking_moves_between_states_and_the_same_button_undoes_it()
    {
        using var db = _db.NewContext();
        Assert.Equal(GzwTaskStatus.Needed, await GzwTrackerStore.ToggleAsync(db, Guild, Alice, Favor, GzwTaskStatus.Needed, Now));
        Assert.Equal(GzwTaskStatus.Done, await GzwTrackerStore.ToggleAsync(db, Guild, Alice, Favor, GzwTaskStatus.Done, Now));
        Assert.Equal(GzwTaskStatus.Done, Assert.Single(await GzwTrackerStore.ForMemberAsync(db, Guild, Alice)).Status);
        Assert.Null(await GzwTrackerStore.ToggleAsync(db, Guild, Alice, Favor, GzwTaskStatus.Done, Now));
        Assert.Empty(await GzwTrackerStore.ForMemberAsync(db, Guild, Alice));
    }

    [Fact]
    public async Task Finishing_only_touches_the_members_own_picks()
    {
        await MarkAsync(Alice, Favor);
        await MarkAsync(Alice, Stroll);
        await MarkAsync(Bob, Favor);

        using var db = _db.NewContext();
        await GzwTrackerStore.FinishAsync(db, Guild, Alice, [Favor.Id], Now);

        Assert.Equal(new[] { (Alice, Stroll.Id), (Bob, Favor.Id) },
            (await GzwTrackerStore.NeededAsync(db, Guild)).Select(n => (n.UserId, n.TaskId)).Order());
    }

    [Fact]
    public async Task Pings_are_on_until_turned_off()
    {
        using var db = _db.NewContext();
        await GzwTrackerStore.SetPingsAsync(db, Guild, Alice, on: false);
        await GzwTrackerStore.SetPingsAsync(db, Guild, Alice, on: false);
        Assert.Equal(new[] { Alice }, await GzwTrackerStore.PingsOffAsync(db, Guild));

        await GzwTrackerStore.SetPingsAsync(db, Guild, Alice, on: true);
        Assert.Empty(await GzwTrackerStore.PingsOffAsync(db, Guild));
    }

    [Fact]
    public async Task Squad_holds_four_and_passes_the_lead_on()
    {
        using var db = _db.NewContext();
        var squad = await GzwTrackerStore.StartSquadAsync(db, Guild, 5, Favor, Alice, Now);

        Assert.Equal(GzwJoinResult.AlreadyIn, await GzwTrackerStore.JoinAsync(db, squad, Alice, Now));
        foreach (var user in new[] { Bob, Cara, Dan })
            Assert.Equal(GzwJoinResult.Joined, await GzwTrackerStore.JoinAsync(db, squad, user, Now));
        Assert.Equal(GzwJoinResult.Full, await GzwTrackerStore.JoinAsync(db, squad, Eve, Now));

        Assert.True(await GzwTrackerStore.LeaveAsync(db, squad, Alice, Now));
        Assert.False(await GzwTrackerStore.LeaveAsync(db, squad, Alice, Now));
        Assert.Equal(new[] { Bob, Cara, Dan }, await GzwTrackerStore.SquadMembersAsync(db, squad.Id));
    }

    [Fact]
    public async Task Squad_closes_when_empty_or_after_12_hours()
    {
        using var db = _db.NewContext();
        var emptied = await GzwTrackerStore.StartSquadAsync(db, Guild, 5, Favor, Alice, Now);
        await GzwTrackerStore.LeaveAsync(db, emptied, Alice, Now);
        Assert.False(GzwTrackerStore.IsOpen(emptied, Now));

        var old = await GzwTrackerStore.StartSquadAsync(db, Guild, 5, Favor, Alice, Now);
        Assert.True(GzwTrackerStore.IsOpen(old, Now.AddHours(11)));
        Assert.Equal(GzwJoinResult.Closed, await GzwTrackerStore.JoinAsync(db, old, Bob, Now.AddHours(12)));
    }

    [Fact]
    public async Task Open_squad_is_found_only_while_posted_with_room()
    {
        using var db = _db.NewContext();
        var squad = await GzwTrackerStore.StartSquadAsync(db, Guild, 5, Favor, Alice, Now);
        Assert.Null(await GzwTrackerStore.FindOpenSquadAsync(db, Guild, Favor.Id, Now));

        squad.MessageId = 99;
        await db.SaveChangesAsync();
        Assert.Equal(squad.Id, (await GzwTrackerStore.FindOpenSquadAsync(db, Guild, Favor.Id, Now))!.Id);
        Assert.Null(await GzwTrackerStore.FindOpenSquadAsync(db, Guild, Stroll.Id, Now));
        Assert.Null(await GzwTrackerStore.FindOpenSquadAsync(db, Guild, Favor.Id, Now.AddHours(13)));

        foreach (var user in new[] { Bob, Cara, Dan }) await GzwTrackerStore.JoinAsync(db, squad, user, Now);
        Assert.Null(await GzwTrackerStore.FindOpenSquadAsync(db, Guild, Favor.Id, Now));
    }

    [Fact]
    public async Task Pings_cool_down_per_task_and_per_member()
    {
        using var db = _db.NewContext();
        Assert.True(await GzwTrackerStore.MayPingAsync(db, Guild, Favor.Id, Alice, Now));
        await GzwTrackerStore.StartSquadAsync(db, Guild, 5, Favor, Alice, Now);

        Assert.False(await GzwTrackerStore.MayPingAsync(db, Guild, Favor.Id, Bob, Now.AddMinutes(59)));
        Assert.True(await GzwTrackerStore.MayPingAsync(db, Guild, Favor.Id, Bob, Now.AddMinutes(61)));
        Assert.True(await GzwTrackerStore.MayPingAsync(db, Guild, Recon.Id, Alice, Now));

        await GzwTrackerStore.StartSquadAsync(db, Guild, 5, Stroll, Alice, Now);
        await GzwTrackerStore.StartSquadAsync(db, Guild, 5, Cleaner, Alice, Now);
        Assert.False(await GzwTrackerStore.MayPingAsync(db, Guild, Recon.Id, Alice, Now));
        Assert.True(await GzwTrackerStore.MayPingAsync(db, Guild, Recon.Id, Bob, Now));
    }

    private static GzwMemberTask Marked(GzwTask task, GzwTaskStatus status = GzwTaskStatus.Needed, ulong user = Alice) =>
        new() { GuildId = Guild, UserId = user, TaskId = task.Id, TaskName = task.Name, Status = status, UpdatedAtUtc = Now };

    [Fact]
    public void List_groups_by_region_and_keeps_tasks_the_wiki_dropped()
    {
        var gone = new GzwTask("gone", "Gone Task");
        var text = GzwTrackerEmbeds.BuildList("Tasks",
            [Marked(Favor), Marked(Recon), Marked(gone), Marked(Stroll, GzwTaskStatus.Done)],
            Tasks, Regions, id => id == Favor.Id ? 2 : id == Recon.Id ? 1 : 0).Description;

        Assert.StartsWith(
            "**Fort Narith**\n• A Small Favor (Turncoat), 2 others need it\n\n" +
            "**Several regions**\n• First Recon (Handshake), 1 other needs it\n\n" +
            "**Elsewhere**\n• Gone Task\n\n**Done:** 1 of 4", text);
    }

    [Fact]
    public void List_components_offer_at_most_25_tasks_to_finish()
    {
        var many = Enumerable.Range(0, 40).Select(i => Marked(new GzwTask($"t{i}", $"Task {i}"))).ToList();
        var menu = GzwTrackerEmbeds.ListComponents(many, pingsOn: true).Components
            .OfType<ActionRowComponent>().SelectMany(r => r.Components).OfType<SelectMenuComponent>().Single();
        Assert.Equal(25, menu.Options.Count);
        Assert.Equal(25, menu.MaxValues);

        var button = GzwTrackerEmbeds.ListComponents([], pingsOn: false).Components
            .OfType<ActionRowComponent>().SelectMany(r => r.Components).OfType<ButtonComponent>().Single();
        Assert.Equal("gzw:pings:on", button.CustomId);
    }

    [Fact]
    public void Most_needed_ranks_by_member_count()
    {
        Assert.Null(GzwTrackerEmbeds.BuildMostNeeded([], Tasks));

        var text = GzwTrackerEmbeds.BuildMostNeeded(
            [Marked(Stroll), Marked(Favor, user: Alice), Marked(Favor, user: Bob)], Tasks)!.Description;
        Assert.Contains("**A Small Favor** (Turncoat, Fort Narith)\n<@10>, <@11>\n\n**Fort Narith Stroll**", text);
    }

    [Fact]
    public void Squad_post_shows_open_spots_then_locks()
    {
        var squad = new GzwSquad { Id = 7, TaskId = Favor.Id, TaskName = Favor.Name, CreatedAtUtc = Now };

        var open = GzwTrackerEmbeds.BuildSquad(squad, Favor, [Alice, Bob], Regions, open: true);
        Assert.StartsWith("1. <@10> (leader)\n2. <@11>\n3. *Open*\n4. *Open*\n", open.Description);
        Assert.Equal("Delta", open.Fields.Single(f => f.Name == "Landing zones").Value);

        var closed = GzwTrackerEmbeds.BuildSquad(squad, Favor, [Alice], Regions, open: false);
        Assert.StartsWith("🔒", closed.Title);
        Assert.DoesNotContain("Open", closed.Description);
        Assert.Empty(GzwTrackerEmbeds.SquadButtons(squad, 1, open: false).Components);
        Assert.True(GzwTrackerEmbeds.SquadButtons(squad, 4, open: true).Components
            .OfType<ActionRowComponent>().Single().Components.OfType<ButtonComponent>().First().IsDisabled);
    }

    [Fact]
    public void Join_notice_pings_the_leader_then_the_full_squad()
    {
        var squad = new GzwSquad { Id = 7, TaskId = Favor.Id, TaskName = Favor.Name };
        var nobody = new HashSet<ulong>();

        var second = GzwTrackerEmbeds.BuildJoinNotice(squad, [Alice, Bob], Bob, nobody, "https://post")!.Value;
        Assert.Equal("<@10>, <@11> joined your squad for [A Small Favor](<https://post>) (2 of 4).", second.Text);
        Assert.Equal(new[] { Alice }, second.Pings);

        var full = GzwTrackerEmbeds.BuildJoinNotice(squad, [Alice, Bob, Cara, Dan], Dan, new HashSet<ulong> { Bob }, "https://post")!.Value;
        Assert.StartsWith("<@10> <@11> <@12> <@13> Your squad", full.Text);
        Assert.Equal(new[] { Alice, Cara, Dan }, full.Pings);

        Assert.Null(GzwTrackerEmbeds.BuildJoinNotice(squad, [Alice, Bob], Bob, new HashSet<ulong> { Alice }, "https://post"));
    }

    [Theory]
    [InlineData("A Small Favor", true)]
    [InlineData("Like a Boss - Kaptei's Glock 17", false)]
    [InlineData("Chameleon - AK-308 (HT)", false)]
    public void Boss_and_Chameleon_tasks_cannot_be_shared(string name, bool shareable) =>
        Assert.Equal(shareable, GzwTrackerEmbeds.CanShare(new GzwTask("t", name)));

    [Fact]
    public void Commands_only_work_in_the_configured_channel_and_its_threads()
    {
        Assert.True(GzwChannel.Allows(5, channelId: 5, parentId: null));
        Assert.True(GzwChannel.Allows(5, channelId: 6, parentId: 5));
        Assert.False(GzwChannel.Allows(5, channelId: 6, parentId: 7));
        Assert.False(GzwChannel.Allows(5, channelId: 6, parentId: null));
        Assert.True(GzwChannel.Allows(0, channelId: 6, parentId: null));
    }

    [Fact]
    public async Task Migrations_create_the_tracker_tables()
    {
        using var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();
        await using var db = new BotDbContext(new DbContextOptionsBuilder<BotDbContext>().UseSqlite(connection).Options);
        await db.Database.MigrateAsync();

        await GzwTrackerStore.ToggleAsync(db, Guild, Alice, Favor, GzwTaskStatus.Needed, Now);
        var squad = await GzwTrackerStore.StartSquadAsync(db, Guild, 5, Favor, Alice, Now);
        await GzwTrackerStore.SetPingsAsync(db, Guild, Alice, on: false);

        Assert.Single(await GzwTrackerStore.NeededAsync(db, Guild));
        Assert.Equal(new[] { Alice }, await GzwTrackerStore.SquadMembersAsync(db, squad.Id));
    }

    [Fact]
    public void Commands_build()
    {
        Assert.False(GzwTrackerHandler.BuildListCommand().Options.Value.Single().IsRequired);
        Assert.True(GzwTrackerHandler.BuildSquadCommand().Options.Value.Single().IsAutocomplete);
        Assert.Single(GzwTrackerEmbeds.TaskButtons(Favor).Components);
    }
}
