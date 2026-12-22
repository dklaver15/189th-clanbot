using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;

namespace ClanGuardBot.Services;

/// <summary>
/// Client for the Gray Zone Warfare reference data at gzw-data.dev, a fan-made,
/// keyless, read-only API built from the Gray Zone Warfare Wiki. Powers
/// the <c>/gzw-*</c> commands and <see cref="GzwFeedService"/>.
///
/// Each dataset is fetched whole and cached, so lookups and autocomplete run in
/// memory. An old copy keeps being served while it refreshes or if the API is down.
/// </summary>
public sealed class GzwDataService
{
    private const string BaseUrl = "https://gzw-data.dev/api/v1/";
    private const int PageSize = 100;
    private const int MaxPages = 50;

    private static readonly TimeSpan MaxAge = TimeSpan.FromHours(6);
    private static readonly TimeSpan RetryAfterFailure = TimeSpan.FromMinutes(2);

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
    };

    private sealed class Slot
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public volatile object? Records;
        public long NextFetchTicks;
    }

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<GzwDataService> _logger;
    private readonly ConcurrentDictionary<string, Slot> _slots = new();

    public GzwDataService(IHttpClientFactory httpClientFactory, ILogger<GzwDataService> logger)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    public Task<IReadOnlyList<GzwTask>?> GetTasksAsync() => GetAsync<GzwTask>("tasks");
    public Task<IReadOnlyList<GzwKey>?> GetKeysAsync() => GetAsync<GzwKey>("keys");
    public Task<IReadOnlyList<GzwRegion>?> GetRegionsAsync() => GetAsync<GzwRegion>("regions");
    public Task<IReadOnlyList<GzwPage>?> GetPagesAsync() => GetAsync<GzwPage>("game_systems");
    public Task<IReadOnlyList<GzwUpgrade>?> GetUpgradesAsync() => GetAsync<GzwUpgrade>("hideout_modules");
    public Task<IReadOnlyList<GzwVendor>?> GetVendorsAsync() => GetAsync<GzwVendor>("vendors");
    public Task<IReadOnlyList<GzwStock>?> GetVendorStockAsync() => GetAsync<GzwStock>("vendor_stock");

    /// <summary>Loads every dataset the commands use, so the first autocomplete is instant.</summary>
    public Task WarmUpAsync() =>
        Task.WhenAll(GetTasksAsync(), GetKeysAsync(), GetRegionsAsync(), GetPagesAsync(),
            GetVendorsAsync(), GetVendorStockAsync(), GetUpgradesAsync());

    /// <summary>
    /// The dataset, from cache when there is one. Only waits on the network when
    /// nothing is cached yet; null means it couldn't be loaded.
    /// </summary>
    private async Task<IReadOnlyList<T>?> GetAsync<T>(string dataset)
    {
        var slot = _slots.GetOrAdd(dataset, _ => new Slot());
        var due = DateTime.UtcNow.Ticks >= Interlocked.Read(ref slot.NextFetchTicks);

        if (slot.Records is IReadOnlyList<T> cached)
        {
            if (due) _ = Task.Run(() => RefreshAsync<T>(dataset, slot));
            return cached;
        }

        if (due) await RefreshAsync<T>(dataset, slot);
        return slot.Records as IReadOnlyList<T>;
    }

    private async Task RefreshAsync<T>(string dataset, Slot slot)
    {
        await slot.Gate.WaitAsync();
        try
        {
            if (DateTime.UtcNow.Ticks < Interlocked.Read(ref slot.NextFetchTicks)) return;

            var wait = RetryAfterFailure;
            try
            {
                var records = await FetchAllAsync<T>(dataset);
                if (records.Count == 0) throw new InvalidDataException($"{dataset} came back empty");
                slot.Records = records;
                wait = MaxAge;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "GZW Data: couldn't load {Dataset}", dataset);
            }
            Interlocked.Exchange(ref slot.NextFetchTicks, (DateTime.UtcNow + wait).Ticks);
        }
        finally
        {
            slot.Gate.Release();
        }
    }

    /// <summary>The version of the wiki data the API is serving.</summary>
    public async Task<string> FetchVersionAsync(CancellationToken ct = default)
    {
        using var http = CreateClient();
        using var json = JsonDocument.Parse(await GetStringAsync(http, "version", ct));
        return json.RootElement.GetProperty("data").GetProperty("dataVersion").GetString()
            ?? throw new JsonException("No dataVersion");
    }

    /// <summary>
    /// A whole dataset straight from the API, all of it from <paramref name="version"/>.
    /// Throws when a page is from another version, which happens for a few minutes
    /// after an update while the API's own cache catches up.
    /// </summary>
    public Task<IReadOnlyList<T>> FetchVersionedAsync<T>(string dataset, string version, CancellationToken ct = default) =>
        FetchAllAsync<T>(dataset, version, ct);

    /// <summary>Makes the next lookup of each dataset refresh it. The old copy is served meanwhile.</summary>
    public void ExpireCache()
    {
        foreach (var slot in _slots.Values) Interlocked.Exchange(ref slot.NextFetchTicks, 0);
    }

    private HttpClient CreateClient()
    {
        var http = _httpClientFactory.CreateClient();
        http.Timeout = TimeSpan.FromSeconds(15);
        http.DefaultRequestHeaders.UserAgent.ParseAdd("ClanGuardBot/1.0");
        return http;
    }

    private static async Task<string> GetStringAsync(HttpClient http, string path, CancellationToken ct)
    {
        using var resp = await http.GetAsync(BaseUrl + path, ct);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsStringAsync(ct);
    }

    private async Task<IReadOnlyList<T>> FetchAllAsync<T>(
        string dataset, string? version = null, CancellationToken ct = default)
    {
        using var http = CreateClient();
        var records = new List<T>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var (data, totalPages, pageVersion) = ParsePage<T>(
                await GetStringAsync(http, $"{dataset}?page={page}&per_page={PageSize}", ct));
            if (version is not null && pageVersion != version)
                throw new InvalidDataException($"{dataset} is at {pageVersion}, expected {version}");
            records.AddRange(data);
            if (data.Count == 0 || page >= totalPages) break;
        }
        return records;
    }

    internal static (IReadOnlyList<T> Data, int TotalPages, string? Version) ParsePage<T>(string body)
    {
        // Stray spaces left behind where the wiki had links.
        body = body.Replace(" , ", ", ").Replace(" . ", ". ").Replace(" .\"", ".\"").Replace(" 's ", "'s ");

        var page = JsonSerializer.Deserialize<Page<T>>(body, Json)
            ?? throw new JsonException("Empty response");
        return (page.Data ?? [], page.TotalPages, page.DataVersion);
    }

    private sealed record Page<T>(
        [property: JsonPropertyName("data")] List<T>? Data,
        [property: JsonPropertyName("totalPages")] int TotalPages = 1,
        [property: JsonPropertyName("dataVersion")] string? DataVersion = null);
}
