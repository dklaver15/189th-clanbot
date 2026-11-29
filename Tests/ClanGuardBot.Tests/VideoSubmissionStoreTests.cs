using ClanGuardBot.Models;
using ClanGuardBot.Services;
using Microsoft.EntityFrameworkCore;

namespace ClanGuardBot.Tests;

public class VideoSubmissionStoreTests
{
    private const ulong UploadChannel = 500;
    private const ulong ClipChannel   = 600;

    /// <summary>A clip forwarded to the upload channel; one row per video.</summary>
    private static VideoSubmission Forwarded(
        ulong replyId, ulong originalId, int index, VideoSubmissionStatus status = VideoSubmissionStatus.Pending) => new()
    {
        GuildId = 1, ChannelId = UploadChannel, MessageId = replyId, AttachmentIndex = index,
        KeptOriginal = true, OriginalChannelId = ClipChannel, OriginalMessageId = originalId,
        FileName = $"clip{index}.mp4", Status = status,
    };

    /// <summary>
    /// A row from before forwarding: a repost, or, when keptOriginal, a reply left in
    /// place under an oversized clip (the migration set its OriginalChannelId to the
    /// clip channel, where both messages are).
    /// </summary>
    private static VideoSubmission Legacy(
        ulong buttonMessageId, ulong originalId, int index, bool keptOriginal,
        VideoSubmissionStatus status = VideoSubmissionStatus.Pending) => new()
    {
        GuildId = 1, ChannelId = ClipChannel, MessageId = buttonMessageId, AttachmentIndex = index,
        KeptOriginal = keptOriginal, OriginalMessageId = originalId,
        OriginalChannelId = keptOriginal ? ClipChannel : null,
        FileName = $"clip{index}.mp4", Status = status,
    };

    private static UploadSettings AsVideo() => new(VideoSubmissionKind.Video, ShortLayout.FullViewZoom, 0, null, "Clip");

    private static async Task SeedAsync(TestDb test, params VideoSubmission[] rows)
    {
        await using var db = test.NewContext();
        db.VideoSubmissions.AddRange(rows);
        await db.SaveChangesAsync();
    }

    private static async Task<VideoSubmission> RowAsync(TestDb test, ulong messageId, int index)
    {
        await using var db = test.NewContext();
        return await db.VideoSubmissions.AsNoTracking()
            .SingleAsync(v => v.MessageId == messageId && v.AttachmentIndex == index);
    }

    // ─── TryClaimAsync ───────────────────────────────────────────────

    [Fact]
    public async Task TryClaim_first_click_wins_and_a_second_click_loses()
    {
        using var test = new TestDb();
        await SeedAsync(test, Forwarded(10, 100, 0));
        var now = DateTime.UtcNow;

        await using (var db = test.NewContext())
            Assert.True(await VideoSubmissionStore.TryClaimAsync(db, 10, 0, 7, "Alice", now, AsVideo()));
        await using (var db = test.NewContext())
            Assert.False(await VideoSubmissionStore.TryClaimAsync(db, 10, 0, 8, "Bob", now, AsVideo()));

        var row = await RowAsync(test, 10, 0);
        Assert.Equal(VideoSubmissionStatus.Uploading, row.Status);
        Assert.Equal(7ul, row.UploadedByUserId);
        Assert.Equal("Alice", row.UploadedByName);
    }

    [Fact]
    public async Task TryClaim_records_the_hashtags()
    {
        using var test = new TestDb();
        await SeedAsync(test, Forwarded(10, 100, 0), Forwarded(10, 100, 1));
        var tagged = AsVideo() with { Hashtags = ["Battlefield", "clutch"] };

        await using (var db = test.NewContext())
        {
            Assert.True(await VideoSubmissionStore.TryClaimAsync(db, 10, 0, 7, "Alice", DateTime.UtcNow, tagged));
            Assert.True(await VideoSubmissionStore.TryClaimAsync(db, 10, 1, 7, "Alice", DateTime.UtcNow, AsVideo()));
        }

        Assert.Equal("#Battlefield #clutch", (await RowAsync(test, 10, 0)).Hashtags);
        Assert.Null((await RowAsync(test, 10, 1)).Hashtags);
    }

    [Fact]
    public async Task TryClaim_refuses_a_video_whose_original_was_deleted()
    {
        using var test = new TestDb();
        await SeedAsync(test, Forwarded(10, 100, 0, VideoSubmissionStatus.OriginalDeleted));

        await using var db = test.NewContext();
        Assert.False(await VideoSubmissionStore.TryClaimAsync(db, 10, 0, 7, "Alice", DateTime.UtcNow, AsVideo()));
    }

    [Fact]
    public async Task TryClaim_records_what_the_clip_goes_up_as_and_the_form()
    {
        using var test = new TestDb();
        await SeedAsync(test, Forwarded(10, 100, 0));

        await using (var db = test.NewContext())
            Assert.True(await VideoSubmissionStore.TryClaimAsync(db, 10, 0, 7, "Alice", DateTime.UtcNow,
                new UploadSettings(VideoSubmissionKind.Short, ShortLayout.CenterCrop, 5, 15, "Nice shot")));

        var row = await RowAsync(test, 10, 0);
        Assert.Equal(VideoSubmissionKind.Short, row.Kind);
        Assert.Equal(ShortLayout.CenterCrop, row.ShortLayout);
        Assert.Equal(5, row.TrimStartSeconds);
        Assert.Equal(15, row.TrimEndSeconds);
        Assert.Equal("Nice shot", row.Title);
    }

    [Fact]
    public async Task TryClaim_as_a_video_stores_no_short_layout()
    {
        using var test = new TestDb();
        await SeedAsync(test, Forwarded(10, 100, 0));

        await using (var db = test.NewContext())
            await VideoSubmissionStore.TryClaimAsync(db, 10, 0, 7, "Alice", DateTime.UtcNow,
                new UploadSettings(VideoSubmissionKind.Video, ShortLayout.CenterCrop, 0, null, "t"));

        var row = await RowAsync(test, 10, 0);
        Assert.Equal(VideoSubmissionKind.Video, row.Kind);
        Assert.Null(row.ShortLayout);
        Assert.Equal(0, row.TrimStartSeconds);
        Assert.Null(row.TrimEndSeconds);
    }

    // ─── MarkOriginalDeletedAsync ────────────────────────────────────

    [Fact]
    public async Task MarkOriginalDeleted_marks_only_the_pending_videos_of_that_post()
    {
        using var test = new TestDb();
        await SeedAsync(test,
            Forwarded(10, 100, 0),
            Forwarded(10, 100, 1, VideoSubmissionStatus.Uploading),
            Forwarded(10, 100, 2, VideoSubmissionStatus.Uploaded),
            Forwarded(20, 200, 0));

        IReadOnlyList<(ulong ChannelId, ulong MessageId)> replies;
        await using (var db = test.NewContext())
            replies = (await VideoSubmissionStore.MarkOriginalDeletedAsync(db, 100)).Replies;

        Assert.Equal(new[] { (UploadChannel, 10ul) }, replies);
        Assert.Equal(VideoSubmissionStatus.OriginalDeleted, (await RowAsync(test, 10, 0)).Status);
        Assert.Equal(VideoSubmissionStatus.Uploading,       (await RowAsync(test, 10, 1)).Status);
        Assert.Equal(VideoSubmissionStatus.Uploaded,        (await RowAsync(test, 10, 2)).Status);
        Assert.Equal(VideoSubmissionStatus.Pending,         (await RowAsync(test, 20, 0)).Status);
    }

    [Fact]
    public async Task MarkOriginalDeleted_leaves_old_reposts_alone()
    {
        using var test = new TestDb();
        await SeedAsync(test, Legacy(31, 301, 0, keptOriginal: false));

        await using (var db = test.NewContext())
            Assert.Empty((await VideoSubmissionStore.MarkOriginalDeletedAsync(db, 301)).Replies);

        Assert.Equal(VideoSubmissionStatus.Pending, (await RowAsync(test, 31, 0)).Status);
    }

    [Fact]
    public async Task MarkOriginalDeleted_marks_an_in_place_reply_under_an_oversized_clip()
    {
        using var test = new TestDb();
        await SeedAsync(test, Legacy(30, 300, 0, keptOriginal: true));

        IReadOnlyList<(ulong ChannelId, ulong MessageId)> replies;
        await using (var db = test.NewContext())
            replies = (await VideoSubmissionStore.MarkOriginalDeletedAsync(db, 300)).Replies;

        Assert.Equal(new[] { (ClipChannel, 30ul) }, replies);
        Assert.Equal(VideoSubmissionStatus.OriginalDeleted, (await RowAsync(test, 30, 0)).Status);
    }

    [Fact]
    public async Task MarkOriginalDeleted_returns_nothing_when_nothing_was_pending()
    {
        using var test = new TestDb();
        await SeedAsync(test, Forwarded(10, 100, 0, VideoSubmissionStatus.Uploaded));

        await using var db = test.NewContext();
        Assert.Empty((await VideoSubmissionStore.MarkOriginalDeletedAsync(db, 100)).Replies);
    }

    private static VideoSubmission QueuedRow(ulong replyId, ulong originalId, int position, bool locked = false)
    {
        var row = Forwarded(replyId, originalId, 0, VideoSubmissionStatus.Queued);
        row.QueuePosition = position;
        row.QueuedFilePath = $"q{replyId}.mp4";
        row.SlotUploadStartedUtc = locked ? DateTime.UtcNow : null;
        return row;
    }

    [Fact]
    public async Task Deleting_a_post_drops_its_queued_clip()
    {
        using var test = new TestDb();
        await SeedAsync(test, QueuedRow(10, 100, 1), QueuedRow(20, 200, 2));

        OriginalDeletedResult result;
        await using (var db = test.NewContext())
            result = await VideoSubmissionStore.MarkOriginalDeletedAsync(db, 100);

        Assert.Equal(new[] { (UploadChannel, 10ul) }, result.Replies);
        var gone = await RowAsync(test, 10, 0);
        Assert.Equal(new[] { (gone.Id, "q10.mp4") }, result.QueuedFiles);
        Assert.Equal(VideoSubmissionStatus.OriginalDeleted, gone.Status);
        Assert.Null(gone.QueuePosition);
        Assert.Null(gone.QueuedFilePath);
        Assert.Equal(1, (await RowAsync(test, 20, 0)).QueuePosition);
    }

    [Fact]
    public async Task A_clip_uploading_at_its_slot_is_not_dropped()
    {
        using var test = new TestDb();
        await SeedAsync(test, QueuedRow(10, 100, 1, locked: true));

        OriginalDeletedResult result;
        await using (var db = test.NewContext())
            result = await VideoSubmissionStore.MarkOriginalDeletedAsync(db, 100);

        Assert.Empty(result.QueuedFiles);
        Assert.Empty(result.Replies);
        var row = await RowAsync(test, 10, 0);
        Assert.Equal(VideoSubmissionStatus.Queued, row.Status);
        Assert.Equal(1, row.QueuePosition);
    }

    [Fact]
    public async Task A_post_with_a_pending_and_a_locked_queued_clip_only_drops_the_pending_one()
    {
        using var test = new TestDb();
        var locked = QueuedRow(20, 100, 1, locked: true);
        locked.AttachmentIndex = 0;
        var pending = Forwarded(10, 100, 0);
        await SeedAsync(test, locked, pending);

        OriginalDeletedResult result;
        await using (var db = test.NewContext())
            result = await VideoSubmissionStore.MarkOriginalDeletedAsync(db, 100);

        Assert.Equal(new[] { (UploadChannel, 10ul) }, result.Replies);
        Assert.Empty(result.QueuedFiles);
        Assert.Equal(VideoSubmissionStatus.OriginalDeleted, (await RowAsync(test, 10, 0)).Status);
        var row = await RowAsync(test, 20, 0);
        Assert.Equal(VideoSubmissionStatus.Queued, row.Status);
        Assert.Equal(1, row.QueuePosition);
    }

    // ─── ReleaseFailedUploadAsync ────────────────────────────────────

    [Fact]
    public async Task ReleaseFailedUpload_returns_an_uploading_video_to_pending_with_the_error()
    {
        using var test = new TestDb();
        await SeedAsync(test, Forwarded(10, 100, 0, VideoSubmissionStatus.Uploading));

        await using (var db = test.NewContext())
            Assert.Equal(1, await VideoSubmissionStore.ReleaseFailedUploadAsync(db, 10, 0, "quota", originalDeleted: false));

        var row = await RowAsync(test, 10, 0);
        Assert.Equal(VideoSubmissionStatus.Pending, row.Status);
        Assert.Equal("quota", row.LastError);
    }

    [Fact]
    public async Task ReleaseFailedUpload_marks_the_video_deleted_when_the_original_is_gone()
    {
        using var test = new TestDb();
        await SeedAsync(test, Forwarded(10, 100, 0, VideoSubmissionStatus.Uploading));

        await using (var db = test.NewContext())
            await VideoSubmissionStore.ReleaseFailedUploadAsync(db, 10, 0, "gone", originalDeleted: true);

        Assert.Equal(VideoSubmissionStatus.OriginalDeleted, (await RowAsync(test, 10, 0)).Status);
    }

    [Fact]
    public async Task ReleaseFailedUpload_leaves_a_video_that_is_not_uploading_alone()
    {
        using var test = new TestDb();
        await SeedAsync(test, Forwarded(10, 100, 0, VideoSubmissionStatus.Uploaded));

        await using (var db = test.NewContext())
            Assert.Equal(0, await VideoSubmissionStore.ReleaseFailedUploadAsync(db, 10, 0, "late", originalDeleted: true));

        Assert.Equal(VideoSubmissionStatus.Uploaded, (await RowAsync(test, 10, 0)).Status);
    }

    [Fact]
    public async Task ReleaseFailedUpload_keeps_at_most_500_characters_of_the_error()
    {
        using var test = new TestDb();
        await SeedAsync(test, Forwarded(10, 100, 0, VideoSubmissionStatus.Uploading));

        await using (var db = test.NewContext())
            await VideoSubmissionStore.ReleaseFailedUploadAsync(db, 10, 0, new string('x', 900), originalDeleted: false);

        Assert.Equal(500, (await RowAsync(test, 10, 0)).LastError!.Length);
    }

    // ─── CountVideosAsync ────────────────────────────────────────────

    [Fact]
    public async Task CountVideos_counts_every_video_of_the_post()
    {
        using var test = new TestDb();
        await SeedAsync(test, Forwarded(10, 100, 0), Forwarded(10, 100, 1), Forwarded(20, 200, 0));

        await using var db = test.NewContext();
        Assert.Equal(2, await VideoSubmissionStore.CountVideosAsync(db, 10));
    }

    // ─── NothingLeftToUploadAsync ────────────────────────────────────

    [Fact]
    public async Task NothingLeftToUpload_when_every_video_lost_its_original()
    {
        using var test = new TestDb();
        await SeedAsync(test,
            Forwarded(10, 100, 0, VideoSubmissionStatus.OriginalDeleted),
            Forwarded(10, 100, 1, VideoSubmissionStatus.OriginalDeleted));

        await using var db = test.NewContext();
        Assert.True(await VideoSubmissionStore.NothingLeftToUploadAsync(db, 10));
    }

    [Theory]
    [InlineData(VideoSubmissionStatus.Uploaded)]   // the reply carries its YouTube link
    [InlineData(VideoSubmissionStatus.Uploading)]  // it may still reach YouTube
    [InlineData(VideoSubmissionStatus.Pending)]    // a clip removed from a post that's still up
    public async Task Something_is_left_while_any_video_has_not_lost_its_original(VideoSubmissionStatus other)
    {
        using var test = new TestDb();
        await SeedAsync(test,
            Forwarded(10, 100, 0, VideoSubmissionStatus.OriginalDeleted),
            Forwarded(10, 100, 1, other));

        await using var db = test.NewContext();
        Assert.False(await VideoSubmissionStore.NothingLeftToUploadAsync(db, 10));
    }

    [Fact]
    public async Task Something_is_left_for_a_message_without_rows()
    {
        using var test = new TestDb();

        await using var db = test.NewContext();
        Assert.False(await VideoSubmissionStore.NothingLeftToUploadAsync(db, 10));
    }

    // ─── TryMarkPingedAsync ──────────────────────────────────────────

    [Fact]
    public async Task TryMarkPinged_only_once()
    {
        using var test = new TestDb();
        await SeedAsync(test, Forwarded(10, 100, 0, VideoSubmissionStatus.Uploaded));
        var id = (await RowAsync(test, 10, 0)).Id;
        var now = DateTime.UtcNow;

        await using (var db = test.NewContext())
            Assert.True(await VideoSubmissionStore.TryMarkPingedAsync(db, id, now));
        await using (var db = test.NewContext())
            Assert.False(await VideoSubmissionStore.TryMarkPingedAsync(db, id, now));

        Assert.NotNull((await RowAsync(test, 10, 0)).PosterPingedUtc);
    }

    [Fact]
    public async Task TryMarkPinged_ignores_rows_not_uploaded()
    {
        using var test = new TestDb();
        await SeedAsync(test, Forwarded(10, 100, 0, VideoSubmissionStatus.Pending));
        var id = (await RowAsync(test, 10, 0)).Id;

        await using (var db = test.NewContext())
            Assert.False(await VideoSubmissionStore.TryMarkPingedAsync(db, id, DateTime.UtcNow));

        Assert.Null((await RowAsync(test, 10, 0)).PosterPingedUtc);
    }
}
