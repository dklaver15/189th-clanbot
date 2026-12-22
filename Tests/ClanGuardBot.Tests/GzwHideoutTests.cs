using ClanGuardBot.Data;
using ClanGuardBot.Handlers;
using ClanGuardBot.Models;
using ClanGuardBot.Services;
using Discord;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace ClanGuardBot.Tests;

public class GzwHideoutTests
{
    private const ulong Guild = 1, Alice = 10, Bob = 11;

    private static readonly GzwUpgrade Heat3 = Upgrade("heat-3", "Laboratory", "Heat Source", 3, "+ 2 Heat control",
        ("Steel", 10), ("Burner Head", 2), ("Dollars", 40000));
    private static readonly GzwUpgrade Heat1 = Upgrade("heat-1", "Laboratory", "Heat Source", 1, "+ x Heat control",
        ("Steel", 3), ("Wood", 1));
    private static readonly GzwUpgrade LabStorage = Upgrade("lab-1", "Laboratory", "Storage Equipment", 1, null, ("Steel", 1));
    private static readonly GzwUpgrade ShopStorage = Upgrade("shop-1", "Electronics Workshop", "Storage Equipment", 1, null, ("Wood", 1));
    private static readonly GzwUpgrade[] Upgrades = { Heat3, Heat1, LabStorage, ShopStorage };

    private static GzwUpgrade Upgrade(
        string id, string room, string module, int level, string? function, params (string, int)[] needs) =>
        new(id, room, module, level, needs.Select(n => new GzwRequirement(n.Item1, n.Item2)).ToList(), function);

    private static GzwHideoutPlan Plan(ulong user, GzwUpgrade upgrade) =>
        new() { GuildId = Guild, UserId = user, UpgradeId = upgrade.Id, UpgradeTitle = upgrade.Title };

    [Fact]
    public void ParsePage_reads_nested_requirements()
    {
        var (upgrades, _, _) = GzwDataService.ParsePage<GzwUpgrade>("""
            {"data":[{"name":"Safety Level 1 (Laboratory)","id":"laboratory-safety-level-1","room":"Laboratory","module":"Safety",
              "level":1,"requirements":[{"name":"PC Fan","quantity":2}],"requirements_text":"2 PC Fan","function":"+ x Safety"}],"totalPages":1}
            """);

        var upgrade = Assert.Single(upgrades);
        Assert.Equal("Safety level 1 (Laboratory)", upgrade.Title);
        Assert.Equal(new GzwRequirement("PC Fan", 2), Assert.Single(upgrade.Requirements!));
    }

    [Fact]
    public void Stations_keep_the_same_name_in_two_rooms_apart()
    {
        var stations = GzwHideout.Stations(Upgrades);
        Assert.Equal(3, stations.Count);
        Assert.Equal(new[] { 1, 3 }, GzwSearch.Resolve(stations, "heat").Match!.Levels.Select(l => l.Level));

        var (match, problem) = GzwSearch.Resolve(stations, "storage equipment");
        Assert.Null(match);
        Assert.Contains("Storage Equipment (Laboratory)", problem);
    }

    [Fact]
    public void Shopping_list_adds_up_and_splits_out_cash()
    {
        var (materials, cash) = GzwHideout.ShoppingList([Heat1, Heat3]);
        Assert.Equal(new GzwRequirement[] { new("Steel", 13), new("Burner Head", 2), new("Wood", 1) }, materials);
        Assert.Equal(40000, cash);
        Assert.DoesNotContain(GzwHideout.Materials(Upgrades), m => m.Name == GzwHideout.Cash);
    }

    [Fact]
    public void Station_embed_lists_each_level()
    {
        var station = GzwHideout.Stations(Upgrades).Single(s => s.Name == "Heat Source (Laboratory)");
        var embed = GzwHideoutEmbeds.BuildStation(station);

        Assert.Equal("3 Steel\n1 Wood\n*Gives Heat control*", embed.Fields[0].Value);
        Assert.Equal("10 Steel\n2 Burner Head\n$40,000\n*Gives +2 Heat control*", embed.Fields[1].Value);
        Assert.Equal(new[] { "gzwh:plan:heat-1", "gzwh:plan:heat-3" },
            GzwHideoutEmbeds.StationButtons(station).Components.OfType<ActionRowComponent>().Single()
                .Components.OfType<ButtonComponent>().Select(b => b.CustomId));
    }

    [Fact]
    public void Plan_embed_totals_everything_and_keeps_upgrades_the_wiki_dropped()
    {
        var plan = new[] { Plan(Alice, Heat3), Plan(Alice, Heat1), Plan(Alice, Heat1 with { Id = "gone", Module = "Old" }) };
        var text = GzwHideoutEmbeds.BuildPlan(plan, Upgrades).Description;

        Assert.StartsWith("**Planned (3)**\n• Heat Source level 1 (Laboratory)\n• Heat Source level 3 (Laboratory)\n• Old level 1", text);
        Assert.Contains("13 Steel\n2 Burner Head\n1 Wood\n$40,000\n", text);

        Assert.Contains("Nothing planned", GzwHideoutEmbeds.BuildPlan([], Upgrades).Description);
        Assert.Null(GzwHideoutEmbeds.PlanMenu([]));
    }

    [Fact]
    public void Clan_materials_show_who_needs_how_many()
    {
        var plans = new[] { Plan(Alice, Heat1), Plan(Bob, Heat3), Plan(Bob, LabStorage) };

        Assert.Contains("**14 Steel**: <@11> 11, <@10> 3\n", GzwHideoutEmbeds.BuildClanMaterials(plans, Upgrades)!.Description);
        Assert.Null(GzwHideoutEmbeds.BuildClanMaterials([], Upgrades));

        var steel = GzwHideout.Materials(Upgrades).Single(m => m.Name == "Steel");
        var text = GzwHideoutEmbeds.BuildMaterial(steel, plans, Upgrades).Description;
        Assert.StartsWith("**Needed now**\n<@11> 11, <@10> 3\n\n**Used in** (14 to build everything)\n• Heat Source level 1 (Laboratory): 3\n", text);
        Assert.Contains("Nobody has planned", GzwHideoutEmbeds.BuildMaterial(steel, [], Upgrades).Description);
    }

    [Fact]
    public async Task Plans_toggle_and_only_the_owner_can_finish_them()
    {
        using var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();
        await using var db = new BotDbContext(new DbContextOptionsBuilder<BotDbContext>().UseSqlite(connection).Options);
        await db.Database.MigrateAsync();

        Assert.True(await GzwHideoutStore.ToggleAsync(db, Guild, Alice, Heat1));
        Assert.False(await GzwHideoutStore.ToggleAsync(db, Guild, Alice, Heat1));
        Assert.True(await GzwHideoutStore.ToggleAsync(db, Guild, Alice, Heat1));
        Assert.True(await GzwHideoutStore.ToggleAsync(db, Guild, Bob, Heat1));

        Assert.Equal(1, await GzwHideoutStore.RemoveAsync(db, Guild, Alice, [Heat1.Id, Heat3.Id]));
        Assert.Equal(Bob, Assert.Single(await GzwHideoutStore.AllAsync(db, Guild)).UserId);
    }

    [Fact]
    public void Commands_build_and_button_ids_do_not_clash_with_the_tracker()
    {
        Assert.False(GzwHideoutHandler.BuildHideoutCommand().Options.Value.Single().IsRequired);
        Assert.True(GzwHideoutHandler.BuildMaterialsCommand().Options.Value.Single().IsAutocomplete);
        Assert.False(GzwHideoutEmbeds.IdPrefix.StartsWith(GzwTrackerEmbeds.IdPrefix, StringComparison.Ordinal));
    }
}
