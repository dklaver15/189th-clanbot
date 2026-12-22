namespace ClanGuardBot.Services;

public sealed record GzwRequirement(string Name, int Quantity);

/// <summary>One level of a hideout station, as the API lists it.</summary>
public sealed record GzwUpgrade(
    string Id,
    string Room,
    string Module,
    int Level,
    IReadOnlyList<GzwRequirement>? Requirements = null,
    string? Function = null)
{
    public string Title => $"{Module} level {Level} ({Room})";
}

/// <summary>A hideout station with all its levels.</summary>
public sealed record GzwStation(string Name, IReadOnlyList<GzwUpgrade> Levels) : IGzwRecord
{
    public string Id => Name;
    public string Detail => "";
}

/// <summary>A material upgrades need, and which ones.</summary>
public sealed record GzwMaterial(string Name, IReadOnlyList<(GzwUpgrade Upgrade, int Quantity)> Uses) : IGzwRecord
{
    public string Id => Name;
    public string Detail => "";
    public int Total => Uses.Sum(u => u.Quantity);
}

/// <summary>Stations, materials and shopping lists worked out from the upgrade list.</summary>
public static class GzwHideout
{
    /// <summary>The wiki lists an upgrade's cash cost as a material with this name.</summary>
    public const string Cash = "Dollars";

    // The room is part of the name because two rooms have Storage Equipment.
    public static IReadOnlyList<GzwStation> Stations(IEnumerable<GzwUpgrade> upgrades) =>
        upgrades
            .GroupBy(u => $"{u.Module} ({u.Room})")
            .Select(g => new GzwStation(g.Key, g.OrderBy(u => u.Level).ToList()))
            .ToList();

    public static IReadOnlyList<GzwMaterial> Materials(IEnumerable<GzwUpgrade> upgrades) =>
        upgrades
            .SelectMany(u => (u.Requirements ?? []).Where(r => r.Name != Cash).Select(r => (Upgrade: u, r.Name, r.Quantity)))
            .GroupBy(x => x.Name)
            .Select(g => new GzwMaterial(g.Key, g.Select(x => (x.Upgrade, x.Quantity)).ToList()))
            .ToList();

    /// <summary>Everything the upgrades need added up, the largest amounts first.</summary>
    public static (IReadOnlyList<GzwRequirement> Materials, int Cash) ShoppingList(IEnumerable<GzwUpgrade> upgrades)
    {
        var totals = upgrades
            .SelectMany(u => u.Requirements ?? [])
            .GroupBy(r => r.Name)
            .ToDictionary(g => g.Key, g => g.Sum(r => r.Quantity));
        totals.Remove(Cash, out var cash);
        return (totals
            .Select(t => new GzwRequirement(t.Key, t.Value))
            .OrderByDescending(r => r.Quantity).ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
            .ToList(), cash);
    }
}
