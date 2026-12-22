using System.Text.Json;
using ClanGuardBot.Services;

namespace ClanGuardBot.Tests;

public class GzwFeedTests
{
    private static readonly GzwFeedRecord Favor = new("favor", "A Small Favor", "Turncoat", "Fort Narith");
    private static readonly GzwFeedRecord Stroll = new("stroll", "Fort Narith Stroll", "Handshake", "Fort Narith");
    private static readonly GzwFeedRecord Ak = Offer("ak", "AK-12", 3, "$850");

    private static GzwFeedRecord Offer(string id, string item, int? rank, string? price) =>
        new(id, item + " (Turncoat)", "Turncoat", Type: "Assault Rifle", Item: item, Rank: rank, BuyPrice: price);

    private static Dictionary<string, IReadOnlyList<GzwFeedRecord>> Data(
        GzwFeedRecord[] tasks, params GzwFeedRecord[] stock) =>
        new() { ["tasks"] = tasks, [GzwFeed.StockDataset] = stock };

    [Fact]
    public void First_run_only_sets_the_baseline()
    {
        var (state, sections) = GzwFeed.Compare(null, "v1", Data([Favor], Ak));

        Assert.Empty(sections);
        Assert.Equal("v1", state.Version);
        Assert.Equal(new[] { "favor" }, state.Seen["tasks"]);
        Assert.Equal(new GzwOffer(3, "$850"), state.Offers["ak"]);
    }

    [Fact]
    public void New_records_are_reported_once_even_if_they_vanish_in_between()
    {
        var (v1, _) = GzwFeed.Compare(null, "v1", Data([Favor]));

        var (v2, added) = GzwFeed.Compare(v1, "v2", Data([Favor, Stroll], Ak));
        Assert.Equal(new[] { "New tasks", "New in vendor stock" }, added.Select(s => s.Title));
        Assert.Equal("Fort Narith Stroll (Handshake, Fort Narith)", Assert.Single(added[0].Lines));
        Assert.Equal("AK-12 (Turncoat, rank 3, $850)", Assert.Single(added[1].Lines));

        var (v3, _) = GzwFeed.Compare(v2, "v3", Data([Favor]));
        Assert.Empty(GzwFeed.Compare(v3, "v4", Data([Favor, Stroll], Ak)).Sections);
    }

    [Fact]
    public void Types_that_say_nothing_are_left_out()
    {
        var data = Data([]);
        data["keys"] = data["weapons"] = [];
        var (v1, _) = GzwFeed.Compare(null, "v1", data);
        data["keys"] = [new("a102", "A102 Key", Type: "Key")];
        data["weapons"] = [new("ak-12", "AK-12", Type: "Assault Rifle", Caliber: "5.45x39mm")];

        Assert.Equal(new[] { "AK-12 (Assault Rifle, 5.45x39mm)", "A102 Key" },
            GzwFeed.Compare(v1, "v2", data).Sections.SelectMany(s => s.Lines));
    }

    [Fact]
    public void A_newly_watched_dataset_starts_quietly()
    {
        var (v1, _) = GzwFeed.Compare(null, "v1", Data([Favor]));
        var data = Data([Favor]);
        data["weapons"] = [new("ak-12", "AK-12")];

        Assert.Empty(GzwFeed.Compare(v1, "v2", data).Sections);
    }

    [Fact]
    public void Price_and_rank_changes_are_reported_but_blanks_are_not()
    {
        var (v1, _) = GzwFeed.Compare(null, "v1", Data([], Ak));

        var (v2, blank) = GzwFeed.Compare(v1, "v2", Data([], Offer("ak", "AK-12", null, null)));
        Assert.Empty(blank);

        var (_, changed) = GzwFeed.Compare(v2, "v3", Data([], Offer("ak", "AK-12", 4, "$900")));
        Assert.Equal("AK-12 (Turncoat): $850 → $900", Assert.Single(changed.Single(s => s.Title == "Price changes").Lines));
        Assert.Equal("AK-12 (Turncoat): rank 3 → 4", Assert.Single(changed.Single(s => s.Title == "Vendor rank changes").Lines));
    }

    [Fact]
    public void State_survives_being_saved()
    {
        var (v1, _) = GzwFeed.Compare(null, "v1", Data([Favor], Ak));
        var loaded = JsonSerializer.Deserialize<GzwFeedState>(JsonSerializer.Serialize(v1));

        Assert.Empty(GzwFeed.Compare(loaded, "v2", Data([Favor], Ak)).Sections);
        Assert.Single(GzwFeed.Compare(loaded, "v2", Data([Favor, Stroll], Ak)).Sections);
    }

    [Fact]
    public void Post_caps_long_sections_and_always_fits()
    {
        var sections = GzwFeed.Watched
            .Select(w => new GzwFeedSection(w.Title, Enumerable.Range(0, 300).Select(i => $"{i} {new string('x', 150)}").ToList()))
            .Append(new GzwFeedSection("Price changes", ["AK-12 (Turncoat): $850 → $900"]))
            .Append(new GzwFeedSection("Vendor rank changes", ["AK-12 (Turncoat): rank 3 → 4"]))
            .ToList();

        var text = GzwFeed.BuildPost(sections).Description;
        Assert.True(text.Length <= 4096);
        Assert.All(sections, s => Assert.Contains($"**{s.Title} ({s.Lines.Count})**", text));
        Assert.EndsWith(GzwEmbeds.Credit, text);

        var small = GzwFeed.BuildPost([new("New tasks", Enumerable.Range(1, 12).Select(i => $"Task {i}").ToList())]).Description;
        Assert.Contains("• Task 10\n…and 2 more\n", small);
    }
}
