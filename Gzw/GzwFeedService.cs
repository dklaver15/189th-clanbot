using System.Text.Json;
using ClanGuardBot.Models;
using Discord;
using Discord.WebSocket;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ClanGuardBot.Services;

/// <summary>
/// Posts in <see cref="BotConfig.GzwChannelId"/> when the Gray Zone Warfare wiki
/// data gains tasks, weapons, keys and so on, or a vendor's price or rank changes.
///
/// Checks the API's data version every hour and only downloads the data when that
/// has moved. The API reports changes as counts alone, so the bot compares the
/// data itself, against what it saved in <c>data/gzw-feed.json</c>. The first run
/// just saves that baseline.
/// </summary>
public sealed class GzwFeedService : BackgroundService
{
    private static readonly TimeSpan StartupGrace = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    private readonly GzwDataService _data;
    private readonly DiscordSocketClient _client;
    private readonly BotConfig _config;
    private readonly ILogger<GzwFeedService> _logger;

    private readonly string _statePath = Path.Combine(AppContext.BaseDirectory, "data", "gzw-feed.json");

    public GzwFeedService(
        GzwDataService data, DiscordSocketClient client, IOptions<BotConfig> config, ILogger<GzwFeedService> logger)
    {
        _data = data;
        _client = client;
        _config = config.Value;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_config.GzwFeedEnabled || _config.GzwChannelId == 0)
        {
            _logger.LogInformation("GzwFeedService: disabled or no channel; idle");
            return;
        }

        try
        {
            while (_client.ConnectionState != ConnectionState.Connected)
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            await Task.Delay(StartupGrace, stoppingToken);

            while (true)
            {
                try
                {
                    await CheckAsync(stoppingToken);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    _logger.LogWarning(ex, "GZW data feed check failed; trying again in an hour");
                }
                await Task.Delay(Interval, stoppingToken);
            }
        }
        catch (OperationCanceledException) { /* shutting down */ }
    }

    private async Task CheckAsync(CancellationToken ct)
    {
        var before = LoadState();
        var version = await _data.FetchVersionAsync(ct);
        if (version == before?.Version && GzwFeed.Watched.All(w => before.Seen.ContainsKey(w.Dataset))) return;

        // Let the lookup commands pick up the new data now too.
        _data.ExpireCache();

        var data = new Dictionary<string, IReadOnlyList<GzwFeedRecord>>();
        foreach (var (dataset, _) in GzwFeed.Watched)
            data[dataset] = await _data.FetchVersionedAsync<GzwFeedRecord>(dataset, version, ct);

        var (after, sections) = GzwFeed.Compare(before, version, data);
        if (sections.Count > 0)
        {
            if (_client.GetChannel(_config.GzwChannelId) is not IMessageChannel channel)
                throw new InvalidOperationException($"GZW channel {_config.GzwChannelId} is not reachable");
            await channel.SendMessageAsync(embed: GzwFeed.BuildPost(sections));
        }

        SaveState(after);
        _logger.LogInformation("GZW data is at {Version}; posted {Count} section(s)", version, sections.Count);
    }

    /// <summary>
    /// Null when nothing is saved yet. A damaged file also starts over, which
    /// costs one update's post instead of stopping the feed for good.
    /// </summary>
    private GzwFeedState? LoadState()
    {
        if (!File.Exists(_statePath)) return null;
        try
        {
            return JsonSerializer.Deserialize<GzwFeedState>(File.ReadAllText(_statePath));
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "GZW data feed: saved state is unreadable, starting a new baseline");
            return null;
        }
    }

    private void SaveState(GzwFeedState state)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_statePath)!);
        var temp = _statePath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(state));
        File.Move(temp, _statePath, overwrite: true);
    }
}
