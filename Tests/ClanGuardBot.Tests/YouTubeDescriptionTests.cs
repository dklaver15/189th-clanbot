using System.Text;
using ClanGuardBot.Handlers;
using ClanGuardBot.Models;
using ClanGuardBot.Services;

namespace ClanGuardBot.Tests;

/// <summary>What goes into a YouTube upload's description and tags.</summary>
public class YouTubeDescriptionTests
{
    [Fact]
    public void Hashtags_go_on_their_own_last_line() =>
        Assert.Equal("Nice shot\n\nClip by Syrup.\n\n#Battlefield #Shorts",
            YouTubeUploadService.ComposeDescription("Nice shot\n\nClip by Syrup.", ["Battlefield", "Shorts"]));

    [Fact]
    public void No_hashtags_means_no_extra_line() =>
        Assert.Equal("Clip by Syrup.", YouTubeUploadService.ComposeDescription(" Clip by <Syrup>. ", []));

    [Fact]
    public void A_long_description_is_cut_above_the_hashtags()
    {
        var d = YouTubeUploadService.ComposeDescription(new string('é', 4000), ["Battlefield", "Shorts"]);
        Assert.InRange(Encoding.UTF8.GetByteCount(d), 1, 5000);
        Assert.EndsWith("\n\n#Battlefield #Shorts", d);
    }

    [Fact]
    public void Tags_stop_before_500_characters()
    {
        var tags = YouTubeUploadService.BuildTags(Enumerable.Range(0, 20).Select(i => $"{i:00}" + new string('a', 38)).ToList());
        Assert.Equal(12, tags.Count);                       // 12×40 + 11 commas = 491; a 13th would be 532
        Assert.True(tags.Sum(t => t.Length) + tags.Count - 1 <= 500);
    }

    [Fact]
    public void Post_text_then_footer_then_hashtags() =>
        Assert.Equal("gg\n\nClip by Syrup.\n\nJoin: x\n\n#Battlefield",
            YouTubeUploadService.ComposeDescription("gg", "Clip by Syrup.\n\nJoin: x", ["Battlefield"]));

    [Fact]
    public void A_long_post_is_cut_before_the_footer()
    {
        var d = YouTubeUploadService.ComposeDescription(new string('é', 4000), "Join: https://discord.gg/abc", ["Shorts"]);
        Assert.InRange(Encoding.UTF8.GetByteCount(d), 1, 5000);
        Assert.EndsWith("Join: https://discord.gg/abc\n\n#Shorts", d);
    }

    private static VideoSubmission Row() => new()
    {
        PosterName = "Syrup",
        PostedUtc = new DateTime(2026, 11, 3, 0, 0, 0, DateTimeKind.Utc),
    };

    [Fact]
    public void The_footer_carries_the_credit_and_the_invite_blurb()
    {
        var footer = VideoRepostHandler.BuildFooter(Row(), "189th", new BotConfig().YouTubeDescriptionAbout, "https://discord.gg/9qgnJzCEVs");
        Assert.StartsWith("Clip by Syrup, shared in the 189th Discord on November 3, 2026.\n\n", footer);
        Assert.Contains("Join the clan on Discord: https://discord.gg/9qgnJzCEVs", footer);
        Assert.Contains("https://189th-clan.com", footer);
    }

    [Fact]
    public void The_blurb_always_uses_LF_line_endings() =>
        Assert.DoesNotContain('\r', VideoRepostHandler.BuildFooter(Row(), "189th", "One\r\n\r\nTwo {invite}", "https://discord.gg/x"));

    [Fact]
    public void A_footer_over_the_cap_is_cut_from_its_end_and_the_hashtags_survive()
    {
        var d = YouTubeUploadService.ComposeDescription("", new string('é', 4000), ["Shorts"]);
        Assert.InRange(Encoding.UTF8.GetByteCount(d), 1, 5000);
        Assert.EndsWith("\n\n#Shorts", d);
    }

    [Fact]
    public void A_blank_blurb_leaves_the_credit_line_only() =>
        Assert.Equal("Clip by Syrup, shared in the 189th Discord on November 3, 2026.",
            VideoRepostHandler.BuildFooter(Row(), "189th", "  ", "https://discord.gg/x"));
}
