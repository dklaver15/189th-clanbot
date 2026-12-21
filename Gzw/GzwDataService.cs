using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;

namespace ClanGuardBot.Services;

/// <summary>
/// Client for the Gray Zone Warfare reference data at gzw-data.dev, a fan-made,
/// keyless, read-only API built from the Gray Zone Warfare Wiki. Powers
/// <c>/gzw-task</c>, <c>/gzw-key</c>, <c>/gzw-vendor</c> and <c>/gzw-map</c>.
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
    public Task<IReadOnlyList<GzwVendor>?> GetVendorsAsync() => GetAsync<GzwVendor>("vendors");
    public Task<IReadOnlyList<GzwStock>?> GetVendorStockAsync() => GetAsync<GzwStock>("vendor_stock");

    /// <summary>Loads every dataset the commands use, so the first autocomplete is instant.</summary>
    public Task WarmUpAsync() =>
        Task.WhenAll(GetTasksAsync(), GetKeysAsync(), GetRegionsAsync(), GetPagesAsync(),
            GetVendorsAsync(), GetVendorStockAsync());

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
                slot.Records = await FetchAllAsync<T>(dataset);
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

    private async Task<IReadOnlyList<T>> FetchAllAsync<T>(string dataset)
    {
        using var http = _httpClientFactory.CreateClient();
        http.Timeout = TimeSpan.FromSeconds(15);

        var records = new List<T>();
        for (var page = 1; page <= MaxPages; page++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{BaseUrl}{dataset}?page={page}&per_page={PageSize}");
            req.Headers.UserAgent.ParseAdd("ClanGuardBot/1.0");

            using var resp = await http.SendAsync(req);
            resp.EnsureSuccessStatusCode();

            var (data, totalPages) = ParsePage<T>(await resp.Content.ReadAsStringAsync());
            records.AddRange(data);
            if (data.Count == 0 || page >= totalPages) break;
        }

        if (records.Count == 0) throw new InvalidDataException($"{dataset} came back empty");
        return records;
    }

    internal static (IReadOnlyList<T> Data, int TotalPages) ParsePage<T>(string body)
    {
        // Stray spaces left behind where the wiki had links.
        body = body.Replace(" , ", ", ").Replace(" . ", ". ").Replace(" .\"", ".\"").Replace(" 's ", "'s ");

        var page = JsonSerializer.Deserialize<Page<T>>(body, Json)
            ?? throw new JsonException("Empty response");
        return (page.Data ?? [], page.TotalPages);
    }

    private sealed record Page<T>(
        [property: JsonPropertyName("data")] List<T>? Data,
        [property: JsonPropertyName("totalPages")] int TotalPages = 1);
}
