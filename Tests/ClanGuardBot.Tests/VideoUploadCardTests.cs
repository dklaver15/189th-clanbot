using System.Net;
using ClanGuardBot.Handlers;
using ClanGuardBot.Models;
using Discord;
using Discord.Net;

namespace ClanGuardBot.Tests;

public class VideoUploadCardTests
{
    private static VideoSubmission Video(
        int index, VideoSubmissionStatus status = VideoSubmissionStatus.Pending, string? youtubeId = null,
        VideoSubmissionKind kind = VideoSubmissionKind.Video) => new()
    {
        GuildId = 1, ChannelId = 500, MessageId = 10, AttachmentIndex = index, Kind = kind,
        KeptOriginal = true, OriginalChannelId = 600, OriginalMessageId = 100,
        PosterUserId = 42, Status = status, YouTubeVideoId = youtubeId,
    };

    private static List<List<ButtonComponent>> Rows(MessageComponent c) =>
        c.Components.OfType<ActionRowComponent>()
            .Select(r => r.Components.OfType<ButtonComponent>().ToList())
            .ToList();

    private static List<ButtonComponent> Buttons(MessageComponent c) => Rows(c).SelectMany(r => r).ToList();

    private static ButtonComponent One(VideoSubmission v) => Assert.Single(Buttons(VideoUploadCard.BuildComponents([v])));

    [Fact]
    public void A_single_pending_video_gets_one_unnumbered_upload_button()
    {
        var b = One(Video(0));
        Assert.Equal("Upload", b.Label);
        Assert.Equal("vidup:0", b.CustomId);
        Assert.Equal(ButtonStyle.Primary, b.Style);
        Assert.False(b.IsDisabled);
    }

    [Fact]
    public void A_clip_posted_in_the_upload_channel_has_no_channel_or_jump_link()
    {
        var v = Video(0);
        v.OriginalChannelId = v.ChannelId;
        Assert.Equal("🎬 Clip by <@42>", VideoUploadCard.BuildText(v, originalDeleted: false));
    }

    [Fact]
    public void An_uploading_video_gets_a_disabled_button()
    {
        var b = One(Video(0, VideoSubmissionStatus.Uploading));
        Assert.Equal("Uploading…", b.Label);
        Assert.True(b.IsDisabled);
    }

    [Fact]
    public void An_uploading_short_says_making_short()
    {
        var b = One(Video(0, VideoSubmissionStatus.Uploading, kind: VideoSubmissionKind.Short));
        Assert.Equal("Making Short…", b.Label);
        Assert.True(b.IsDisabled);
    }

    [Fact]
    public void An_uploaded_video_gets_a_watch_link()
    {
        var b = One(Video(0, VideoSubmissionStatus.Uploaded, "abc"));
        Assert.Equal("Watch on YouTube", b.Label);
        Assert.Equal(ButtonStyle.Link, b.Style);
        Assert.Equal("https://youtu.be/abc", b.Url);
    }

    [Fact]
    public void An_uploaded_short_gets_a_watch_short_link()
    {
        var b = One(Video(0, VideoSubmissionStatus.Uploaded, "xyz", VideoSubmissionKind.Short));
        Assert.Equal("Watch Short", b.Label);
        Assert.Equal(ButtonStyle.Link, b.Style);
        Assert.Equal("https://youtube.com/shorts/xyz", b.Url);
    }

    [Fact]
    public void A_video_whose_original_was_deleted_gets_a_disabled_original_deleted_button()
    {
        var b = One(Video(0, VideoSubmissionStatus.OriginalDeleted));
        Assert.Equal("Original deleted", b.Label);
        Assert.Equal(ButtonStyle.Secondary, b.Style);
        Assert.True(b.IsDisabled);
        Assert.Equal("vidup:0", b.CustomId);
    }

    [Fact]
    public void A_queued_video_gets_a_disabled_queued_button()
    {
        var b = One(Video(0, VideoSubmissionStatus.Queued));
        Assert.Equal("Queued", b.Label);
        Assert.Equal(ButtonStyle.Secondary, b.Style);
        Assert.True(b.IsDisabled);
    }

    [Fact]
    public void Several_videos_are_numbered_in_attachment_order()
    {
        // Attachment 2 is a screenshot (no row), and the rows arrive out of order.
        var buttons = Buttons(VideoUploadCard.BuildComponents([Video(3), Video(0), Video(1, VideoSubmissionStatus.OriginalDeleted)]));
        Assert.Equal(new[] { "Upload #1", "Original deleted #2", "Upload #3" }, buttons.Select(b => b.Label));
        Assert.Equal(new[] { "vidup:0", "vidup:1", "vidup:3" }, buttons.Select(b => b.CustomId));
    }

    [Fact]
    public void Ten_videos_fill_two_rows_of_five()
    {
        var rows = Rows(VideoUploadCard.BuildComponents(Enumerable.Range(0, 10).Select(i => Video(i)).ToList()));
        Assert.Equal(new[] { 5, 5 }, rows.Select(r => r.Count));
        Assert.Equal("Upload #10", rows[1][4].Label);
    }

    [Fact]
    public void The_text_names_the_poster_and_channel_and_links_the_post()
    {
        Assert.Equal(
            "🎬 Clip by <@42> in <#600> · [Jump to post](https://discord.com/channels/1/600/100)",
            VideoUploadCard.BuildText(Video(0), originalDeleted: false));
    }

    [Fact]
    public void The_text_gains_the_deleted_line_when_the_original_is_gone()
    {
        Assert.Equal(
            "🎬 Clip by <@42> in <#600> · [Jump to post](https://discord.com/channels/1/600/100)\n" +
            "🗑️ Original post deleted, so this clip can't be uploaded.",
            VideoUploadCard.BuildText(Video(0), originalDeleted: true));
    }

    [Fact]
    public void A_card_without_a_forward_says_so()
    {
        var text = VideoUploadCard.BuildText(Video(0), originalDeleted: false, tooBig: true);
        Assert.Contains("[Jump to post](", text);
        Assert.EndsWith("\n" + VideoUploadCard.TooBigLine, text);
    }

    [Fact]
    public void The_too_big_line_follows_the_deleted_line()
    {
        var text = VideoUploadCard.BuildText(Video(0), originalDeleted: true, tooBig: true);
        Assert.EndsWith(VideoUploadCard.OriginalDeletedLine + "\n" + VideoUploadCard.TooBigLine, text);
    }

    [Theory]
    [InlineData(8, 2)]
    [InlineData(10, 2)]
    public void Eight_and_ten_clips_each_get_a_button(int clips, int rowCount)
    {
        var rows = Rows(VideoUploadCard.BuildComponents(Enumerable.Range(0, clips).Select(i => Video(i)).ToList()));
        Assert.Equal(rowCount, rows.Count);
        Assert.Equal(clips, rows.Sum(r => r.Count));
        Assert.Equal("Upload #8", rows[1][2].Label);
    }

    [Theory]
    [InlineData(40005, true)]
    [InlineData(50013, false)]
    public void Only_the_size_refusal_counts_as_too_large(int code, bool expected)
    {
        var ex = new HttpException(HttpStatusCode.BadRequest, request: null!, discordCode: (DiscordErrorCode)code);
        Assert.Equal(expected, VideoRepostHandler.IsForwardTooLarge(ex));
    }

    [Fact]
    public void BuildLiveText_names_the_member_and_links_a_Short()
    {
        var v = Video(0, VideoSubmissionStatus.Uploaded, "xyz", VideoSubmissionKind.Short);
        Assert.Equal("<@42> your clip is live on YouTube: https://youtube.com/shorts/xyz", VideoUploadCard.BuildLiveText(v));
    }

    [Fact]
    public void BuildLiveText_links_a_video()
    {
        var v = Video(0, VideoSubmissionStatus.Uploaded, "abc");
        Assert.Equal("<@42> your clip is live on YouTube: https://youtu.be/abc", VideoUploadCard.BuildLiveText(v));
    }
}
