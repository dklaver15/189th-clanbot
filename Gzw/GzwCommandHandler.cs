using ClanGuardBot.Services;
using Discord;
using Discord.WebSocket;
using Microsoft.Extensions.Logging;

namespace ClanGuardBot.Handlers;

/// <summary>
/// Gray Zone Warfare lookups, open to everyone with public replies:
///
///   /gzw-task   — a task's vendor, location, objectives and briefing.
///   /gzw-key    — what a key or keycard opens, its sell price and its region.
///   /gzw-vendor — what a vendor buys and sells, and the stock at a rank.
///   /gzw-map    — a region's map, landing zones, tasks and keys, or the whole island.
///
/// Data from <see cref="GzwDataService"/>. Exact door locations are only on GZW Tac
/// Map, whose terms rule out bots and scraping, so replies link there instead.
/// </summary>
public sealed class GzwCommandHandler
{
    public const string TaskCommandName = "gzw-task";
    public const string KeyCommandName = "gzw-key";
    public const string VendorCommandName = "gzw-vendor";
    public const string MapCommandName = "gzw-map";

    private const string NameOption = "name";
    private const string RankOption = "rank";
    private const string RegionOption = "region";
    private const string TacMapUrl = "https://gzwtacmap.com/maps/lamang";
    private const int MaxVendorRank = 4;
    private const int MaxChoices = 25;
    private const int MaxSuggestions = 10;

    // Discord drops an autocomplete answer after 3 seconds.
    private static readonly TimeSpan AutocompleteWait = TimeSpan.FromSeconds(2);

    private readonly GzwDataService _data;
    private readonly ILogger<GzwCommandHandler> _logger;

    public GzwCommandHandler(GzwDataService data, ILogger<GzwCommandHandler> logger)
    {
        _data = data;
        _logger = logger;
    }

    public void Register(DiscordSocketClient client)
    {
        client.SlashCommandExecuted += OnSlashCommandAsync;
        client.AutocompleteExecuted += OnAutocompleteAsync;
        _ = Task.Run(_data.WarmUpAsync);
    }

    public static SlashCommandProperties BuildTaskCommand() =>
        Command(TaskCommandName, "Look up a Gray Zone Warfare task", "Task name, vendor or location").Build();

    public static SlashCommandProperties BuildKeyCommand() =>
        Command(KeyCommandName, "Look up what a Gray Zone Warfare key opens", "Key name or location").Build();

    public static SlashCommandProperties BuildVendorCommand()
    {
        var rank = new SlashCommandOptionBuilder()
            .WithName(RankOption)
            .WithDescription("List the items that unlock at this vendor rank, with prices")
            .WithType(ApplicationCommandOptionType.Integer)
            .WithRequired(false);
        for (var i = 1; i <= MaxVendorRank; i++) rank.AddChoice($"Rank {i}", i);

        return Command(VendorCommandName, "Look up a Gray Zone Warfare vendor and what they sell", "Vendor name")
            .AddOption(rank)
            .Build();
    }

    public static SlashCommandProperties BuildMapCommand() =>
        new SlashCommandBuilder()
            .WithName(MapCommandName)
            .WithDescription("Show a Gray Zone Warfare map with its landing zones, tasks and keys")
            .AddOption(LookupOption(RegionOption, "Region name. Leave blank for the whole island.", required: false))
            .Build();

    private static SlashCommandBuilder Command(string name, string description, string nameDescription) =>
        new SlashCommandBuilder()
            .WithName(name)
            .WithDescription(description)
            .AddOption(LookupOption(NameOption, nameDescription, required: true));

    private static SlashCommandOptionBuilder LookupOption(string name, string description, bool required) =>
        new SlashCommandOptionBuilder()
            .WithName(name)
            .WithDescription(description)
            .WithType(ApplicationCommandOptionType.String)
            .WithRequired(required)
            .WithMaxLength(100)
            .WithAutocomplete(true);

    private static bool IsOurs(string commandName) =>
        commandName is TaskCommandName or KeyCommandName or VendorCommandName or MapCommandName;

    private Task OnSlashCommandAsync(SocketSlashCommand command)
    {
        // Off the gateway thread, since a cold cache waits on the network.
        if (IsOurs(command.Data.Name))
            _ = Task.Run(() => HandleCommandAsync(command));
        return Task.CompletedTask;
    }

    private async Task HandleCommandAsync(SocketSlashCommand command)
    {
        try
        {
            switch (command.Data.Name)
            {
                case TaskCommandName:
                    await LookupAsync(command, _data.GetTasksAsync(), t => Task.FromResult<Reply?>(new(GzwEmbeds.BuildTask(t))));
                    break;
                case KeyCommandName:
                    await LookupAsync(command, _data.GetKeysAsync(), k => BuildKeyAsync(command, k));
                    break;
                case VendorCommandName:
                    await LookupAsync(command, _data.GetVendorsAsync(), v => BuildVendorAsync(command, v));
                    break;
                case MapCommandName:
                    await LookupAsync(command, _data.GetRegionsAsync(), r => BuildMapAsync(command, r),
                        regions => BuildIslandAsync(command, regions));
                    break;
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error handling /{Command}", command.Data.Name);
            try { await ReplyAsync(command, "Something went wrong with that lookup. Try again in a bit."); }
            catch { /* interaction expired */ }
        }
    }

    private sealed record Reply(Embed Embed, MessageComponent? Buttons = null);

    /// <summary>
    /// Finds the record named in the command's text option and posts what
    /// <paramref name="build"/> makes of it. <paramref name="blank"/> answers when
    /// that option was left out.
    /// </summary>
    private async Task LookupAsync<T>(
        SocketSlashCommand command,
        Task<IReadOnlyList<T>?> load,
        Func<T, Task<Reply?>> build,
        Func<IReadOnlyList<T>, Task<Reply?>>? blank = null)
        where T : class, IGzwRecord
    {
        await DeferUnlessReadyAsync(command, load);

        if (await load is not { } records)
        {
            await ReplyAsync(command, "Couldn't get the Gray Zone Warfare data right now. Try again in a few minutes.");
            return;
        }

        var query = command.Data.Options.Select(o => o.Value).OfType<string>().FirstOrDefault()?.Trim() ?? "";
        if (query.Length == 0 && blank is not null)
        {
            await SendAsync(command, await blank(records));
            return;
        }

        var match = GzwSearch.Exact(records, query);
        if (match is null)
        {
            var found = GzwSearch.Find(records, query).ToList();
            if (found.Count != 1)
            {
                await ReplyAsync(command, NoSingleMatch(query, found));
                return;
            }
            match = found[0];
        }

        await SendAsync(command, await build(match));
    }

    // Null means the builder already told the caller what went wrong.
    private static Task SendAsync(SocketSlashCommand command, Reply? reply) =>
        reply is null ? Task.CompletedTask : ReplyAsync(command, embed: reply.Embed, buttons: reply.Buttons);

    // Cached data answers at once; only a cold fetch needs the "thinking" state.
    private static Task DeferUnlessReadyAsync(SocketSlashCommand command, params Task[] loads) =>
        command.HasResponded || loads.All(l => l.IsCompleted) ? Task.CompletedTask : command.DeferAsync();

    private static MessageComponent LinkButton(string label, string url) =>
        new ComponentBuilder().WithButton(label, style: ButtonStyle.Link, url: url).Build();

    private async Task<Reply?> BuildKeyAsync(SocketSlashCommand command, GzwKey key)
    {
        var loadRegions = _data.GetRegionsAsync();
        var loadTasks = _data.GetTasksAsync();
        await DeferUnlessReadyAsync(command, loadRegions, loadTasks);

        var regions = await loadRegions ?? [];
        var region = GzwRegions.ForKey(key, regions);
        var tasks = region is null ? [] : GzwRegions.TasksIn(region, await loadTasks ?? [], regions);
        return new(GzwEmbeds.BuildKey(key, region, tasks), LinkButton("Find the door on GZW Tac Map", TacMapUrl + "/keys"));
    }

    private async Task<Reply?> BuildMapAsync(SocketSlashCommand command, GzwRegion region)
    {
        var loadRegions = _data.GetRegionsAsync();
        var loadTasks = _data.GetTasksAsync();
        var loadKeys = _data.GetKeysAsync();
        var loadPages = _data.GetPagesAsync();
        await DeferUnlessReadyAsync(command, loadRegions, loadTasks, loadKeys, loadPages);

        var regions = await loadRegions ?? [];
        var embed = GzwEmbeds.BuildMap(region,
            GzwRegions.TasksIn(region, await loadTasks ?? [], regions),
            GzwRegions.KeysIn(region, await loadKeys ?? [], regions),
            GzwRegions.IslandMapUrl(await loadPages));
        return new(embed, LinkButton("Open interactive map", TacMapUrl));
    }

    private async Task<Reply?> BuildIslandAsync(SocketSlashCommand command, IReadOnlyList<GzwRegion> regions)
    {
        var loadPages = _data.GetPagesAsync();
        await DeferUnlessReadyAsync(command, loadPages);

        return new(GzwEmbeds.BuildIsland(regions, GzwRegions.IslandMapUrl(await loadPages)),
            LinkButton("Open interactive map", TacMapUrl));
    }

    private async Task<Reply?> BuildVendorAsync(SocketSlashCommand command, GzwVendor vendor)
    {
        var loadStock = _data.GetVendorStockAsync();
        var loadTasks = _data.GetTasksAsync();
        await DeferUnlessReadyAsync(command, loadStock, loadTasks);

        var stock = (await loadStock)?.Where(s => s.Vendor == vendor.Name).ToList();
        var rank = command.Data.Options.FirstOrDefault(o => o.Name == RankOption)?.Value is long r ? (int?)r : null;

        if (rank is null)
        {
            var tasks = (await loadTasks)?.Count(t => t.Vendor == vendor.Name) ?? 0;
            return new(GzwEmbeds.BuildVendor(vendor, stock ?? [], tasks));
        }

        if (stock is null)
        {
            await ReplyAsync(command, "Couldn't get the vendor stock right now. Try again in a few minutes.");
            return null;
        }

        if (stock.All(s => s.Rank != rank))
        {
            await ReplyAsync(command, $"The wiki lists nothing for {vendor.Name} at rank {rank}.");
            return null;
        }

        return new(GzwEmbeds.BuildVendorRank(vendor, rank.Value, stock));
    }

    private static string NoSingleMatch<T>(string query, IReadOnlyList<T> found) where T : IGzwRecord
    {
        if (found.Count == 0)
            return $"Nothing matches \"{Format.Sanitize(query)}\". Try fewer words, or pick from the list as you type.";

        var names = string.Join('\n', found.Take(MaxSuggestions).Select(r => "• " + r.Name));
        var more = found.Count > MaxSuggestions ? $"\n…and {found.Count - MaxSuggestions} more" : "";
        return $"{found.Count} matches for \"{Format.Sanitize(query)}\". Which one did you mean?\n{names}{more}";
    }

    /// <summary>Text is a problem report, so only the caller sees it; embeds are public.</summary>
    private static Task ReplyAsync(
        SocketSlashCommand command, string? text = null, Embed? embed = null, MessageComponent? buttons = null) =>
        command.HasResponded
            ? command.FollowupAsync(text, embed: embed, components: buttons,
                ephemeral: embed is null, allowedMentions: AllowedMentions.None)
            : command.RespondAsync(text, embed: embed, components: buttons,
                ephemeral: embed is null, allowedMentions: AllowedMentions.None);

    private Task OnAutocompleteAsync(SocketAutocompleteInteraction interaction)
    {
        if (IsOurs(interaction.Data.CommandName))
            _ = Task.Run(() => HandleAutocompleteAsync(interaction));
        return Task.CompletedTask;
    }

    private async Task HandleAutocompleteAsync(SocketAutocompleteInteraction interaction)
    {
        try
        {
            var typed = interaction.Data.Current?.Value?.ToString() ?? "";
            var results = interaction.Data.CommandName switch
            {
                TaskCommandName => await ChoicesAsync(_data.GetTasksAsync(), typed),
                KeyCommandName => await ChoicesAsync(_data.GetKeysAsync(), typed),
                VendorCommandName => await ChoicesAsync(_data.GetVendorsAsync(), typed),
                MapCommandName => await ChoicesAsync(_data.GetRegionsAsync(), typed),
                _ => [],
            };
            await interaction.RespondAsync(results);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "GZW autocomplete failed");
            try { await interaction.RespondAsync(Array.Empty<AutocompleteResult>()); }
            catch { /* expired */ }
        }
    }

    private static async Task<IEnumerable<AutocompleteResult>> ChoicesAsync<T>(
        Task<IReadOnlyList<T>?> load, string typed) where T : IGzwRecord
    {
        var records = await load.WaitAsync(AutocompleteWait);
        return GzwSearch.Find(records ?? [], typed).Take(MaxChoices).Select(ToChoice).ToList();
    }

    internal static AutocompleteResult ToChoice<T>(T record) where T : IGzwRecord
    {
        var label = record.Detail.Length == 0 ? record.Name : $"{record.Name} ({record.Detail})";
        return new AutocompleteResult(GzwEmbeds.Truncate(label, 100), record.Id);
    }
}
