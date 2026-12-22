using System.Net;
using ClanGuardBot.Handlers;
using ClanGuardBot.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace ClanGuardBot.Tests;

public class GzwTests
{
    private static readonly GzwTask FolderTask = new("a-small-favor", "A Small Favor", "Turncoat", "Fort Narith",
        Briefing: "Bring me folder number 00616",
        Objectives: "Shred the folder and report back to Turncoat. Locate the folder in Fort Narith HQ Locate the folder in Fort Narith HQ",
        Alternate: "No Escape");

    private static readonly GzwKey[] Keys =
    {
        new("a102-key", "A102 Key", "Unlocks door A102 in Fort Narith"),
        new("fort-narith-armory-key", "Fort Narith Armory Key", "Unlocks door armory in Fort Narith"),
        new("hunters-paradise-key", "Hunter’s Paradise Key", SellPrice: "$60", SellPriceSource: "gzwitems.com"),
    };

    [Fact]
    public void ParsePage_reads_snake_case_records_and_page_count()
    {
        var (tasks, pages, version) = GzwDataService.ParsePage<GzwTask>("""
            {"data":[{"id":"x","name":"X","location":"Ban Pa , Tiger Bay","vendor_rank_required":"Rank 2","task_type":"Contract","image":"https://i"}],
             "page":1,"perPage":100,"total":272,"totalPages":3,"dataVersion":"v1"}
            """);

        Assert.Equal(3, pages);
        Assert.Equal("v1", version);
        Assert.Equal(new GzwTask("x", "X", Location: "Ban Pa, Tiger Bay", TaskType: "Contract", VendorRankRequired: "Rank 2"), Assert.Single(tasks));
    }

    [Fact]
    public void SplitObjectives_breaks_up_steps_and_drops_repeats()
    {
        Assert.Equal(
            new[] { "Shred the folder and report back to Turncoat.", "Locate the folder in Fort Narith HQ" },
            GzwEmbeds.SplitObjectives(FolderTask.Objectives));

        Assert.Equal(new[] { "Locate the sample" },
            GzwEmbeds.SplitObjectives("Locate the sample Icon Item name Provided Amount Notes ELISA Testing Kit 1"));

        Assert.Equal(new[] { "Find the notes", "Read and Report the Vietnamese Report", "Read and Report the Diary" },
            GzwEmbeds.SplitObjectives("Find the notes Read and Report the Vietnamese Report Read and Report the Diary"));

        Assert.Equal(new[] { "Upgrade the workshop Compute Capacity +9" },
            GzwEmbeds.SplitObjectives("Upgrade the workshop Compute Capacity +9 Compute Capacity +9"));

        Assert.Empty(GzwEmbeds.SplitObjectives(null));
    }

    [Fact]
    public void DropRepeatedSentences_undoubles_a_briefing()
    {
        Assert.Equal("Find the kit. Good luck.",
            GzwEmbeds.DropRepeatedSentences("Find the kit. Good luck. Find the kit. Good luck."));
    }

    [Fact]
    public void Find_ranks_name_matches_first_and_searches_details()
    {
        Assert.Equal(new[] { "Fort Narith Armory Key", "A102 Key" },
            GzwSearch.Find(Keys, "fort narith").Select(k => k.Name));
        Assert.Equal("Fort Narith Armory Key", Assert.Single(GzwSearch.Find(Keys, "armory narith")).Name);
        Assert.Equal("Hunter’s Paradise Key", Assert.Single(GzwSearch.Find(Keys, "hunter's")).Name);
        Assert.Equal(3, GzwSearch.Find(Keys, "").Count());
        Assert.Empty(GzwSearch.Find(Keys, "bunker"));
    }

    [Fact]
    public void Exact_takes_an_id_or_a_full_name()
    {
        Assert.Same(Keys[0], GzwSearch.Exact(Keys, "a102-key"));
        Assert.Same(Keys[0], GzwSearch.Exact(Keys, "a102 KEY"));
        Assert.Same(Keys[2], GzwSearch.Exact(Keys, "hunter's paradise key"));
        Assert.Null(GzwSearch.Exact(Keys, "a102"));
    }

    [Fact]
    public void Task_embed_links_its_wiki_page_and_credits_the_source()
    {
        var embed = GzwEmbeds.BuildTask(FolderTask);

        Assert.Equal("https://gray-zone-warfare.fandom.com/wiki/A_Small_Favor", embed.Url);
        Assert.Contains("• Locate the folder in Fort Narith HQ\n", embed.Description);
        Assert.EndsWith(GzwEmbeds.Credit, embed.Description);
        Assert.Equal(new[] { "Vendor", "Location", "Alternate task" }, embed.Fields.Select(f => f.Name));
    }

    [Fact]
    public void Key_embed_credits_GZW_Items_only_for_its_prices()
    {
        Assert.Contains("gzwitems.com", GzwEmbeds.BuildKey(Keys[2]).Description);
        Assert.DoesNotContain("gzwitems.com", GzwEmbeds.BuildKey(Keys[0]).Description);
        Assert.DoesNotContain("gzwitems.com", GzwEmbeds.BuildKey(Keys[2] with { SellPriceSource = null }).Description);
    }

    [Fact]
    public void Vendor_embeds_count_and_list_stock_by_rank()
    {
        var gunny = new GzwVendor("gunny", "Gunny", "Anton Jackson", "Weapons", "Weapons");
        var stock = new GzwStock[]
        {
            new("Bandage", "Gunny", 1, "medical"),
            new("M4A1", "Gunny", 1, "weapons", "$1,200"),
            new("AK-12", "Gunny", 2, "weapons", "$850"),
        };

        var overview = GzwEmbeds.BuildVendor(gunny, stock, taskCount: 53);
        Assert.Equal("Rank 1: 2 items", overview.Fields[0].Name);
        Assert.Equal("Weapons 1 · Medical 1", overview.Fields[0].Value);

        var rank1 = GzwEmbeds.BuildVendorRank(gunny, 1, stock);
        Assert.Contains("**Weapons:** M4A1 $1,200\n**Medical:** Bandage\n", rank1.Description);
        Assert.DoesNotContain("AK-12", rank1.Description);
    }

    [Fact]
    public void Vendor_rank_embed_says_when_items_do_not_fit()
    {
        var stock = Enumerable.Range(0, 40)
            .Select(i => new GzwStock(new string('x', 200), "Gunny", 1, $"category_{i}")).ToList();

        var embed = GzwEmbeds.BuildVendorRank(new GzwVendor("gunny", "Gunny"), 1, stock);

        Assert.Matches(@"…and \d+ more on the wiki", embed.Description);
        Assert.EndsWith(GzwEmbeds.Credit, embed.Description);
    }

    private const string Wiki = "https://static.wikia.nocookie.net/gray-zone-warfare/images/";

    private static readonly GzwRegion Narith = new("fort-narith", "Fort Narith", "3", "LAF Soldiers", "DELTA",
        "Little description of the POI without too much extra things",
        Wiki + "9/9c/Fort_Narith_Zoomed_Map.png/revision/latest/scale-to-width-down/200?cb=20240505142709");
    private static readonly GzwRegion PhaLang = new("pha-lang", "Pha Lang", "1", "Rebels", "ALPHA",
        Image: Wiki + "f/f7/ST_Trashed_Campsite_1_overview.png/revision/latest/scale-to-width-down/200?cb=1");
    private static readonly GzwRegion Airfield = new("pha-lang-airfield", "Pha Lang Airfield", "2", "Rebels", "GOLF");
    private static readonly GzwRegion Hunters = new("hunters-paradise", "Hunter's Paradise", "2", "Rebels", "INDIA,OSCAR");
    private static readonly GzwRegion[] Regions = { Narith, PhaLang, Airfield, Hunters };

    [Fact]
    public void Find_reads_every_region_and_keeps_the_airfield_apart_from_the_town()
    {
        Assert.Equal(new[] { Airfield }, GzwRegions.Find("Pha Lang Airfield", Regions));
        Assert.Equal(new[] { Narith, PhaLang }, GzwRegions.Find("Pha Lang, North of Fort Narith", Regions));
        Assert.Equal(new[] { Hunters }, GzwRegions.Find("hunter’s paradise", Regions));
        Assert.Equal(new[] { Hunters }, GzwRegions.Find("Sunset Chalet", Regions));
        Assert.Empty(GzwRegions.Find("Lamang Island", Regions));
        Assert.Empty(GzwRegions.Find(null, Regions));
    }

    [Fact]
    public void ForKey_trusts_the_name_over_the_description()
    {
        Assert.Equal(Narith, GzwRegions.ForKey(new("k", "Fort Narith HQ Key", "Unlocks a door in Pha Lang"), Regions));
        Assert.Equal(PhaLang, GzwRegions.ForKey(new("k", "Office Key", "Unlocks a door in Pha Lang"), Regions));
        Assert.Null(GzwRegions.ForKey(new("k", "School Room Key", "Unlocks a door on Lamang Island"), Regions));
    }

    [Fact]
    public void MapUrl_takes_maps_only_and_keeps_the_version()
    {
        Assert.Equal(
            Wiki + "9/9c/Fort_Narith_Zoomed_Map.png/revision/latest/scale-to-width-down/3000?cb=20240505142709",
            GzwRegions.MapUrl(Narith));
        Assert.Null(GzwRegions.MapUrl(PhaLang));
        Assert.Null(GzwRegions.MapUrl(Airfield));
    }

    [Fact]
    public void IslandMapUrl_follows_the_wiki_and_has_a_fallback()
    {
        var pages = new GzwPage[]
        {
            new("locations", Wiki + "8/8b/Other_Map.png/revision/latest?cb=1"),
            new("lamang-island", Wiki + "a/aa/New_Island_Map.jpg/revision/latest/scale-to-width-down/200?cb=2"),
        };

        Assert.Equal(Wiki + "a/aa/New_Island_Map.jpg/revision/latest/scale-to-width-down/3000?cb=2",
            GzwRegions.IslandMapUrl(pages));
        Assert.Contains("Lamang_Island_Map.jpg", GzwRegions.IslandMapUrl(null));
        Assert.Contains("Lamang_Island_Map.jpg", GzwRegions.IslandMapUrl([new("lamang-island")]));
    }

    [Fact]
    public void Key_embed_adds_its_region_tasks_and_map()
    {
        var tasks = Enumerable.Range(1, 12).Select(i => new GzwTask($"t{i}", $"Task {i}")).ToList();
        var embed = GzwEmbeds.BuildKey(Keys[0], Narith, tasks);

        Assert.Equal("Delta", embed.Fields.Single(f => f.Name == "Landing zones").Value);
        Assert.EndsWith("Task 10 and 2 more in `/gzw-map`", embed.Fields.Single(f => f.Name == "Tasks in Fort Narith").Value);
        Assert.Equal(GzwRegions.MapUrl(Narith), embed.Image!.Value.Url);

        var unplaced = GzwEmbeds.BuildKey(Keys[0]);
        Assert.Empty(unplaced.Fields);
        Assert.Null(unplaced.Image);
    }

    [Fact]
    public void Map_embed_lists_tasks_and_keys_and_falls_back_to_the_island()
    {
        var embed = GzwEmbeds.BuildMap(Narith, new[] { FolderTask }, new[] { Keys[0] }, "https://island");
        Assert.StartsWith("**Tasks (1)**\nTurncoat: A Small Favor\n\n**Keys (1)**\nA102 Key\n", embed.Description);
        Assert.Equal(GzwRegions.MapUrl(Narith), embed.Image!.Value.Url);

        var noMap = GzwEmbeds.BuildMap(Hunters, [], [], "https://island");
        Assert.Contains("whole island", noMap.Description);
        Assert.Equal("https://island", noMap.Image!.Value.Url);
        Assert.Equal("India, Oscar", noMap.Fields.Single(f => f.Name == "Landing zones").Value);
    }

    [Fact]
    public void Island_embed_groups_regions_by_tier()
    {
        var text = GzwEmbeds.BuildIsland(Regions, "https://island").Description;
        Assert.Contains("**Tier 2**\nHunter's Paradise: Rebels (LZ India, Oscar)\nPha Lang Airfield: Rebels (LZ Golf)\n", text);
        Assert.True(text.IndexOf("Tier 1", StringComparison.Ordinal) < text.IndexOf("Tier 3", StringComparison.Ordinal));
    }

    [Fact]
    public void Map_region_is_optional()
    {
        var option = Assert.Single(GzwCommandHandler.BuildMapCommand().Options.Value);
        Assert.False(option.IsRequired);
        Assert.True(option.IsAutocomplete);
    }

    [Fact]
    public void Vendor_rank_is_a_pick_list()
    {
        var rank = GzwCommandHandler.BuildVendorCommand().Options.Value.Single(o => o.Name == "rank");

        Assert.Equal(new[] { "Rank 1", "Rank 2", "Rank 3", "Rank 4" }, rank.Choices.Select(c => c.Name));
        Assert.Equal(new long[] { 1, 2, 3, 4 }, rank.Choices.Select(c => Convert.ToInt64(c.Value)));
        Assert.False(rank.IsRequired);
    }

    [Fact]
    public void Choices_fit_Discords_limit()
    {
        var choice = GzwCommandHandler.ToChoice(new GzwKey("k", "Key", new string('x', 200)));
        Assert.Equal(100, choice.Name.Length);
        Assert.Equal("k", choice.Value);
    }

    [Fact]
    public async Task Service_loads_every_page_once_and_backs_off_after_a_failure()
    {
        var http = new StubHttp(url => url.Contains("?page=1&")
            ? """{"data":[{"id":"a","name":"A"}],"totalPages":2}"""
            : """{"data":[{"id":"b","name":"B"}],"totalPages":2}""");
        var service = new GzwDataService(http, NullLogger<GzwDataService>.Instance);

        var loads = await Task.WhenAll(service.GetKeysAsync(), service.GetKeysAsync());
        Assert.All(loads, keys => Assert.Equal(new[] { "a", "b" }, keys!.Select(k => k.Id)));
        Assert.Equal(2, http.Calls);

        var down = new StubHttp(_ => null);
        service = new GzwDataService(down, NullLogger<GzwDataService>.Instance);
        Assert.Null(await service.GetKeysAsync());
        Assert.Null(await service.GetKeysAsync());
        Assert.Equal(1, down.Calls);
    }

    [Fact]
    public async Task Versioned_fetch_refuses_pages_from_another_version()
    {
        var http = new StubHttp(url => url.EndsWith("/version")
            ? """{"data":{"dataVersion":"v2"}}"""
            : """{"data":[],"totalPages":0,"dataVersion":"v2"}""");
        var service = new GzwDataService(http, NullLogger<GzwDataService>.Instance);

        Assert.Equal("v2", await service.FetchVersionAsync());
        Assert.Empty(await service.FetchVersionedAsync<GzwKey>("keys", "v2"));
        await Assert.ThrowsAsync<InvalidDataException>(() => service.FetchVersionedAsync<GzwKey>("keys", "v1"));
    }

    private sealed class StubHttp(Func<string, string?> answer) : HttpMessageHandler, IHttpClientFactory
    {
        public int Calls;

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            var body = answer(request.RequestUri!.ToString());
            return Task.FromResult(body is null
                ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        }
    }
}
