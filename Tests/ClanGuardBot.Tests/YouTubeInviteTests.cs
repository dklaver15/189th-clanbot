using ClanGuardBot.Models;
using ClanGuardBot.Services;

namespace ClanGuardBot.Tests;

/// <summary>Which tracked Discord invite the YouTube description carries.</summary>
public class YouTubeInviteTests
{
    private const ulong Guild = 1;

    private static InviteSource Source(string code, string label = "YouTube", bool active = true, bool vanity = false,
        int daysAgo = 0, ulong guild = Guild) => new()
    {
        GuildId = guild,
        Code = code,
        Label = label,
        IsActive = active,
        IsVanity = vanity,
        CreatedAt = new DateTime(2026, 11, 20, 0, 0, 0, DateTimeKind.Utc).AddDays(-daysAgo),
    };

    private static async Task<string?> FindAsync(string label, params InviteSource[] rows)
    {
        using var test = new TestDb();
        await using var db = test.NewContext();
        db.InviteSources.AddRange(rows);
        await db.SaveChangesAsync();
        return await YouTubeInvite.FindUrlAsync(db, Guild, label);
    }

    [Fact]
    public async Task The_newest_active_invite_wins() =>
        Assert.Equal("https://discord.gg/new", await FindAsync("YouTube", Source("old", daysAgo: 5), Source("new")));

    [Fact]
    public async Task Revoked_vanity_and_other_labels_are_ignored() =>
        Assert.Equal("https://discord.gg/good", await FindAsync("YouTube",
            Source("good", daysAgo: 9),
            Source("revoked", active: false),
            Source("vanity", vanity: true),
            Source("web", label: "Website"),
            Source("elsewhere", guild: 2)));

    [Fact]
    public async Task The_label_match_ignores_case() =>
        Assert.Equal("https://discord.gg/abc", await FindAsync("YouTube", Source("abc", label: "youtube")));

    [Fact]
    public async Task No_match_gives_null() =>
        Assert.Null(await FindAsync("YouTube", Source("web", label: "Website")));
}
