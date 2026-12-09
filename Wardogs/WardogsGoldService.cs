using ClanGuardBot.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ClanGuardBot.Services;

/// <summary>
/// Client for the WARDOGS gold price, from wardogserverlist.com's public API
/// (<c>GET /api/gold-bars</c>). That site reads the in-game Gold Exchange from
/// Bulkhead's backend once an hour (every 5 minutes just after the 00:00 UTC
/// reset) and keeps every day it has seen. Powers <c>/wardogs-gold</c> and
/// <see cref="WardogsGoldAnnouncer"/>.
///
/// ── Terms ──
/// Needs a server API key (<see cref="BotConfig.WardogsGoldApiKey"/>) in an
/// <c>X-API-Key</c> header. The data is CC BY 4.0: every place it is shown
/// carries <see cref="Credit"/>. Their docs ask clients to cache and poll no
/// faster than every few minutes; the source itself caches for ~5 minutes.
///
/// ── Caching ──
/// One snapshot shared by every surface. <see cref="RefreshAsync"/> is for the
/// background announcer; <see cref="GetForCommandAsync"/> answers from the cache
/// straight away and only touches the network when nothing is cached yet.
/// </summary>
public sealed class WardogsGoldService
{
    private const string Endpoint = "https://wardogserverlist.com/api/gold-bars";

    /// <summary>Attribution the data's CC BY 4.0 licence asks for, as Discord markdown.</summary>
    public const string Credit =
        "Server data: [WARDOGS Server List](https://wardogserverlist.com) " +
        "([CC BY 4.0](https://creativecommons.org/licenses/by/4.0/))";

    private static readonly TimeSpan CommandMaxAge = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan ColdFetchTimeout = TimeSpan.FromSeconds(10);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<WardogsGoldService> _logger;
    private readonly BotConfig _config;

    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private volatile GoldSnapshot? _cached;
    private DateTime _fetchedAtUtc = DateTime.MinValue;

    public WardogsGoldService(
        IHttpClientFactory httpClientFactory,
        ILogger<WardogsGoldService> logger,
        IOptions<BotConfig> config)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
        _config = config.Value;
    }

    /// <summary>True when an API key is set; without one the feature is idle.</summary>
    public bool IsConfigured => !string.IsNullOrWhiteSpace(_config.WardogsGoldApiKey);

    /// <summary>
    /// Fetches the latest prices and updates the cache. Returns null (and keeps the
    /// old cache) on any failure; the reason is logged.
    /// </summary>
    public async Task<GoldSnapshot?> RefreshAsync(CancellationToken ct = default)
    {
        if (!IsConfigured) return null;

        await _refreshGate.WaitAsync(ct);
        try
        {
            var http = _httpClientFactory.CreateClient();
            http.Timeout = TimeSpan.FromSeconds(15);

            using var req = new HttpRequestMessage(HttpMethod.Get, Endpoint);
            req.Headers.UserAgent.ParseAdd("ClanGuardBot/1.0 (Discord bot for the 189th clan)");
            req.Headers.Add("X-API-Key", _config.WardogsGoldApiKey.Trim());

            using var resp = await http.SendAsync(req, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
            {
                // 401 bad key, 403 browser key used from a bot, 429 rate limited,
                // 503 no price read yet. The body names the error; it never echoes the key.
                _logger.LogWarning("Gold price API returned {Status}: {Body}",
                    (int)resp.StatusCode, body.Length > 300 ? body[..300] : body);
                return null;
            }

            var snapshot = WardogsGold.Parse(body);
            if (snapshot is null)
            {
                _logger.LogWarning("Gold price API answer had no prices");
                return null;
            }

            _cached = snapshot;
            _fetchedAtUtc = DateTime.UtcNow;
            return snapshot;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Gold price API fetch failed");
            return null;
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    /// <summary>
    /// The snapshot for a slash command. Returns the cache at once (refreshing in
    /// the background if it is older than a few minutes) so a slow API never holds
    /// up the gateway; waits on the network, briefly, only when nothing is cached.
    /// </summary>
    public async Task<GoldSnapshot?> GetForCommandAsync()
    {
        var cached = _cached;
        if (cached is not null)
        {
            if (DateTime.UtcNow - _fetchedAtUtc > CommandMaxAge)
                _ = Task.Run(() => RefreshAsync());
            return cached;
        }

        using var cts = new CancellationTokenSource(ColdFetchTimeout);
        try { return await RefreshAsync(cts.Token); }
        catch (OperationCanceledException) { return null; }
    }
}
