using System.Text.Json;
using ClanGuardBot.Models;
using Discord;
using Discord.WebSocket;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ClanGuardBot.Services;

/// <summary>
/// Announces in <see cref="BotConfig.WardogsGoldChannelId"/> when the day's
/// WARDOGS gold price comes in lower than the day before.
///
/// ── Timing ──
/// The game sets one price a day at 00:00 UTC, and the source picks it up within
/// minutes. Until today's price is in, this checks every 5 minutes (30 after the
/// first two hours, in case the game is late); once it is, it sleeps until just
/// after the next midnight, waking at least hourly to keep the
/// <c>/wardogs-gold</c> cache warm.
///
/// ── Once a day ──
/// The last day looked at is saved to <c>data/wardogs-gold.json</c>, so a restart
/// never posts the same drop twice. Only today's price is ever announced: after an
/// outage that spans midnight, the missed day is skipped rather than posted late.
///
/// ── Gating ──
/// Idle without an API key. With <see cref="BotConfig.WardogsGoldEnabled"/> off
/// or no channel, it still refreshes the cache but announces nothing, and leaves
/// the day unmarked so turning it on later that day still posts.
/// </summary>
public sealed class WardogsGoldAnnouncer : BackgroundService
{
    private static readonly TimeSpan StartupGrace = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan FastPoll = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan SlowPoll = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan FastPollWindow = TimeSpan.FromHours(2);
    private static readonly TimeSpan MaxSleep = TimeSpan.FromHours(1);
    private static readonly TimeSpan AfterMidnight = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan NotConfiguredPoll = TimeSpan.FromHours(1);

    private readonly WardogsGoldService _gold;
    private readonly DiscordSocketClient _client;
    private readonly BotConfig _config;
    private readonly ILogger<WardogsGoldAnnouncer> _logger;

    private readonly string _statePath =
        Path.Combine(AppContext.BaseDirectory, "data", "wardogs-gold.json");

    private DateOnly? _lastEvaluated;

    public WardogsGoldAnnouncer(
        WardogsGoldService gold,
        DiscordSocketClient client,
        IOptions<BotConfig> config,
        ILogger<WardogsGoldAnnouncer> logger)
    {
        _gold = gold;
        _client = client;
        _config = config.Value;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        LoadState();

        // Wait for the gateway so GetChannel resolves.
        while (_client.ConnectionState != ConnectionState.Connected)
        {
            try { await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken); }
            catch (OperationCanceledException) { return; }
        }

        try { await Task.Delay(StartupGrace, stoppingToken); }
        catch (OperationCanceledException) { return; }

        _logger.LogInformation("WardogsGoldAnnouncer started (configured: {Configured}, enabled: {Enabled})",
            _gold.IsConfigured, _config.WardogsGoldEnabled);

        while (!stoppingToken.IsCancellationRequested)
        {
            TimeSpan next;
            try
            {
                next = await TickAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "WardogsGoldAnnouncer tick failed; retrying shortly");
                next = FastPoll;
            }

            try { await Task.Delay(next, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>One check. Returns how long to wait before the next.</summary>
    private async Task<TimeSpan> TickAsync(CancellationToken ct)
    {
        if (!_gold.IsConfigured) return NotConfiguredPoll;

        var nowUtc = DateTime.UtcNow;
        var today = DateOnly.FromDateTime(nowUtc);

        var snapshot = await _gold.RefreshAsync(ct);
        if (snapshot is null) return FastPoll;

        if (snapshot.Latest.Day < today)
            return nowUtc.TimeOfDay < FastPollWindow ? FastPoll : SlowPoll;

        if (WardogsGold.IsNewToday(snapshot, today, _lastEvaluated)
            && _config.WardogsGoldEnabled && _config.WardogsGoldChannelId != 0)
        {
            if (WardogsGold.IsDrop(snapshot))
            {
                if (_client.GetChannel(_config.WardogsGoldChannelId) is not IMessageChannel channel)
                {
                    _logger.LogWarning("WardogsGoldAnnouncer: channel {Channel} is not reachable",
                        _config.WardogsGoldChannelId);
                    return FastPoll;
                }

                var chart = WardogsGoldChartRenderer.TryRender(snapshot, _logger);
                if (chart is null)
                {
                    await channel.SendMessageAsync(embed: WardogsGoldEmbeds.BuildDrop(snapshot));
                }
                else
                {
                    using var png = new MemoryStream(chart);
                    await channel.SendFileAsync(png, WardogsGoldChartRenderer.FileName,
                        embed: WardogsGoldEmbeds.BuildDrop(snapshot, withChart: true));
                }
                _logger.LogInformation("Announced gold price drop to {Price} for {Day}",
                    snapshot.Latest.Price, snapshot.Latest.Day);
            }

            _lastEvaluated = snapshot.Latest.Day;
            SaveState();
        }

        var untilMidnight = nowUtc.Date.AddDays(1) + AfterMidnight - nowUtc;
        return untilMidnight < MaxSleep ? untilMidnight : MaxSleep;
    }

    private sealed record State(DateOnly? LastEvaluatedDay);

    private void LoadState()
    {
        try
        {
            if (!File.Exists(_statePath)) return;
            _lastEvaluated = JsonSerializer.Deserialize<State>(File.ReadAllText(_statePath))?.LastEvaluatedDay;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "WardogsGoldAnnouncer: failed to load state, starting fresh");
        }
    }

    private void SaveState()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_statePath)!);
            File.WriteAllText(_statePath, JsonSerializer.Serialize(new State(_lastEvaluated)));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "WardogsGoldAnnouncer: failed to persist state");
        }
    }
}
