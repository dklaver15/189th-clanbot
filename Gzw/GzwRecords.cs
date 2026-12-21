namespace ClanGuardBot.Services;

/// <summary>A gzw-data.dev record. <c>Name</c> is also the title of its wiki page.</summary>
public interface IGzwRecord
{
    string Id { get; }
    string Name { get; }

    /// <summary>Short context for autocomplete and search, e.g. vendor and location.</summary>
    string Detail { get; }
}

public sealed record GzwTask(
    string Id,
    string Name,
    string? Vendor = null,
    string? Location = null,
    string? Briefing = null,
    string? Objectives = null,
    string? TaskType = null,
    string? VendorRankRequired = null,
    string? Faction = null,
    string? HiddenTask = null,
    string? Alternate = null) : IGzwRecord
{
    public string Detail => string.Join(", ", new[] { Vendor, Location }.Where(s => !string.IsNullOrWhiteSpace(s)));
}

public sealed record GzwKey(
    string Id,
    string Name,
    string? Usage = null,
    string? Town = null,
    string? RoomContains = null,
    string? MapLocation = null,
    string? SellPrice = null,
    string? SellPriceSource = null) : IGzwRecord
{
    public string Detail => Usage ?? Town ?? "";
}

public sealed record GzwVendor(
    string Id,
    string Name,
    string? FullName = null,
    string? Sells = null,
    string? Buys = null) : IGzwRecord
{
    public string Detail => FullName is null or "Unknown" ? "" : FullName;
}

public sealed record GzwRegion(
    string Id,
    string Name,
    string? Tier = null,
    string? LocalsType = null,
    string? LzCallsign = null,
    string? Description = null,
    string? Image = null) : IGzwRecord
{
    public string Detail => string.Join(", ",
        new[] { Tier is null ? null : "Tier " + Tier, LocalsType }.Where(s => !string.IsNullOrWhiteSpace(s)));
}

/// <summary>A general wiki page. Only the island page is used, for its map.</summary>
public sealed record GzwPage(string Id, string? Image = null);

/// <summary>One item a vendor sells, and the vendor rank it unlocks at.</summary>
public sealed record GzwStock(string Item, string Vendor, int Rank, string Category, string? BuyPrice = null);
