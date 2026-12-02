using ClanGuardBot.Models;
using ClanGuardBot.Services;
using Microsoft.EntityFrameworkCore;

namespace ClanGuardBot.Tests;

public class VideoQueueStoreTests
{
    private static readonly DateTime Now = new(2026, 11, 19, 12, 0, 0, DateTimeKind.Utc);

    /// <summary>Seeds n Uploading rows (ids 1..n) and queues each in order.</summary>
    private static async Task<TestDb> QueuedAsync(int n)
    {
        var test = new TestDb();
        await using var db = test.NewContext();
        for (var i = 1; i <= n; i++)
            db.VideoSubmissions.Add(new VideoSubmission
            {
                GuildId = 1, ChannelId = 5, MessageId = (ulong)(10 * i), AttachmentIndex = 0,
                FileName = $"c{i}.mp4", Status = VideoSubmissionStatus.Uploading,
                UploadedByUserId = 77, UploadedByName = "m", UploadStartedUtc = Now,
            });
        await db.SaveChangesAsync();
        foreach (var row in await db.VideoSubmissions.AsNoTracking().OrderBy(v => v.Id).ToListAsync())
            await VideoQueueStore.TryQueueAsync(db, row.Id, $"f{row.Id}.mp4", Now);
        return test;
    }

    private static async Task<int[]> OrderAsync(TestDb test)
    {
        await using var db = test.NewContext();
        return (await VideoQueueStore.ListAsync(db, 1)).Select(v => v.Id).ToArray();
    }

    private static async Task<int?[]> PositionsAsync(TestDb test)
    {
        await using var db = test.NewContext();
        return (await VideoQueueStore.ListAsync(db, 1)).Select(v => v.QueuePosition).ToArray();
    }

    private static async Task<VideoSubmission> RowAsync(TestDb test, int id)
    {
        await using var db = test.NewContext();
        return await db.VideoSubmissions.AsNoTracking().SingleAsync(v => v.Id == id);
    }

    [Fact]
    public async Task Queueing_appends_at_the_end()
    {
        using var test = await QueuedAsync(3);
        Assert.Equal(new int?[] { 1, 2, 3 }, await PositionsAsync(test));
        var row = await RowAsync(test, 3);
        Assert.Equal("f3.mp4", row.QueuedFilePath);
        Assert.Equal(Now, row.QueuedUtc);
    }

    [Fact]
    public async Task Queueing_a_row_not_uploading_is_refused()
    {
        using var test = await QueuedAsync(1);
        await using var db = test.NewContext();
        Assert.Null(await VideoQueueStore.TryQueueAsync(db, 1, "again.mp4", Now));
        Assert.Null(await VideoQueueStore.TryQueueAsync(db, 99, "none.mp4", Now));
        Assert.Equal("f1.mp4", (await RowAsync(test, 1)).QueuedFilePath);
    }

    [Fact]
    public async Task Move_up_down_top_keep_positions_contiguous()
    {
        using var test = await QueuedAsync(3);
        await using var db = test.NewContext();

        Assert.True(await VideoQueueStore.MoveAsync(db, 3, QueueMove.Top));
        Assert.Equal(new[] { 3, 1, 2 }, await OrderAsync(test));
        Assert.Equal(new int?[] { 1, 2, 3 }, await PositionsAsync(test));

        Assert.True(await VideoQueueStore.MoveAsync(db, 3, QueueMove.Down));
        Assert.Equal(new[] { 1, 3, 2 }, await OrderAsync(test));

        Assert.True(await VideoQueueStore.MoveAsync(db, 2, QueueMove.Up));
        Assert.Equal(new[] { 1, 2, 3 }, await OrderAsync(test));

        Assert.False(await VideoQueueStore.MoveAsync(db, 1, QueueMove.Up));
        Assert.False(await VideoQueueStore.MoveAsync(db, 1, QueueMove.Top));
        Assert.False(await VideoQueueStore.MoveAsync(db, 3, QueueMove.Down));
        Assert.Equal(new int?[] { 1, 2, 3 }, await PositionsAsync(test));
    }

    [Fact]
    public async Task Nothing_moves_above_a_locked_head()
    {
        using var test = await QueuedAsync(3);
        await using var db = test.NewContext();
        Assert.NotNull(await VideoQueueStore.TryLockAsync(db, 1, Now));

        Assert.True(await VideoQueueStore.MoveAsync(db, 3, QueueMove.Top));
        Assert.Equal(new[] { 1, 3, 2 }, await OrderAsync(test));
        Assert.False(await VideoQueueStore.MoveAsync(db, 3, QueueMove.Up));
        Assert.False(await VideoQueueStore.MoveAsync(db, 3, QueueMove.Top));
        Assert.Equal(new[] { 1, 3, 2 }, await OrderAsync(test));
    }

    [Fact]
    public async Task A_locked_row_cannot_move_or_be_removed()
    {
        using var test = await QueuedAsync(2);
        await using var db = test.NewContext();
        Assert.NotNull(await VideoQueueStore.TryLockAsync(db, 1, Now));
        Assert.Null(await VideoQueueStore.TryLockAsync(db, 1, Now));

        Assert.False(await VideoQueueStore.MoveAsync(db, 1, QueueMove.Down));
        Assert.Null(await VideoQueueStore.RemoveAsync(db, 1, VideoSubmissionStatus.Pending));

        var row = await RowAsync(test, 1);
        Assert.Equal(VideoSubmissionStatus.Queued, row.Status);
        Assert.Equal(1, row.QueuePosition);
        Assert.Equal(new[] { 1, 2 }, await OrderAsync(test));
    }

    [Fact]
    public async Task Remove_renumbers_and_returns_the_file()
    {
        using var test = await QueuedAsync(3);
        await using (var db = test.NewContext())
            Assert.Equal("f2.mp4", await VideoQueueStore.RemoveAsync(db, 2, VideoSubmissionStatus.Pending));

        Assert.Equal(new[] { 1, 3 }, await OrderAsync(test));
        Assert.Equal(new int?[] { 1, 2 }, await PositionsAsync(test));
        var row = await RowAsync(test, 2);
        Assert.Equal(VideoSubmissionStatus.Pending, row.Status);
        Assert.Null(row.QueuePosition);
        Assert.Null(row.QueuedFilePath);
        Assert.Null(row.QueuedUtc);
        Assert.Null(row.UploadedByUserId);
        Assert.Null(row.UploadedByName);
    }

    [Fact]
    public async Task Remove_as_original_deleted_keeps_the_uploader()
    {
        using var test = await QueuedAsync(1);
        await using (var db = test.NewContext())
            Assert.Equal("f1.mp4", await VideoQueueStore.RemoveAsync(db, 1, VideoSubmissionStatus.OriginalDeleted, "gone"));

        var row = await RowAsync(test, 1);
        Assert.Equal(VideoSubmissionStatus.OriginalDeleted, row.Status);
        Assert.Equal("gone", row.LastError);
        Assert.Equal(77ul, row.UploadedByUserId);
    }

    [Fact]
    public async Task Move_on_a_removed_row_is_refused()
    {
        using var test = await QueuedAsync(3);
        await using var db = test.NewContext();
        await VideoQueueStore.RemoveAsync(db, 2, VideoSubmissionStatus.Pending);

        Assert.False(await VideoQueueStore.MoveAsync(db, 2, QueueMove.Top));
        Assert.Null(await VideoQueueStore.RemoveAsync(db, 2, VideoSubmissionStatus.Pending));
        Assert.Equal(new[] { 1, 3 }, await OrderAsync(test));
        Assert.Equal(new int?[] { 1, 2 }, await PositionsAsync(test));
    }

    [Fact]
    public async Task Complete_marks_uploaded_and_renumbers()
    {
        using var test = await QueuedAsync(3);
        await using var db = test.NewContext();
        Assert.Equal(1, (await VideoQueueStore.HeadAsync(db, 1))!.Id);
        Assert.NotNull(await VideoQueueStore.TryLockAsync(db, 1, Now));

        Assert.Equal("f1.mp4", await VideoQueueStore.CompleteAsync(db, 1, "yt1", Now.AddMinutes(2)));

        var row = await RowAsync(test, 1);
        Assert.Equal(VideoSubmissionStatus.Uploaded, row.Status);
        Assert.Equal("yt1", row.YouTubeVideoId);
        Assert.Equal(Now.AddMinutes(2), row.UploadedUtc);
        Assert.Null(row.LastError);
        Assert.Null(row.QueuePosition);
        Assert.Null(row.QueuedFilePath);
        Assert.Null(row.SlotUploadStartedUtc);
        Assert.Equal(new[] { 2, 3 }, await OrderAsync(test));
        Assert.Equal(new int?[] { 1, 2 }, await PositionsAsync(test));
        Assert.Null(await VideoQueueStore.CompleteAsync(db, 1, "yt1", Now));
        Assert.Null(await VideoQueueStore.CompleteAsync(db, 2, "yt2", Now));
    }

    [Fact]
    public async Task UnlockAll_keeps_rows_queued()
    {
        using var test = await QueuedAsync(1);
        await using var db = test.NewContext();
        await VideoQueueStore.TryLockAsync(db, 1, Now);

        Assert.Equal(1, await VideoQueueStore.UnlockAllAsync(db));

        var row = await RowAsync(test, 1);
        Assert.Equal(VideoSubmissionStatus.Queued, row.Status);
        Assert.Equal(1, row.QueuePosition);
        Assert.Null(row.SlotUploadStartedUtc);
    }

    [Fact]
    public async Task UnlockAfterFailure_counts_attempts()
    {
        using var test = await QueuedAsync(1);
        await using var db = test.NewContext();
        await VideoQueueStore.TryLockAsync(db, 1, Now);

        await VideoQueueStore.UnlockAfterFailureAsync(db, 1, new string('x', 600));

        var row = await RowAsync(test, 1);
        Assert.Null(row.SlotUploadStartedUtc);
        Assert.Equal(1, row.QueueUploadAttempts);
        Assert.Equal(500, row.LastError!.Length);
        Assert.Equal(VideoSubmissionStatus.Queued, row.Status);
    }

    [Fact]
    public async Task Each_guild_has_its_own_queue()
    {
        using var test = await QueuedAsync(2);
        await using var db = test.NewContext();
        db.VideoSubmissions.Add(new VideoSubmission
        {
            GuildId = 2, ChannelId = 5, MessageId = 900, AttachmentIndex = 0,
            FileName = "g2.mp4", Status = VideoSubmissionStatus.Uploading,
        });
        await db.SaveChangesAsync();
        var other = await db.VideoSubmissions.AsNoTracking().SingleAsync(v => v.GuildId == 2);

        Assert.Equal(1, await VideoQueueStore.TryQueueAsync(db, other.Id, "g2.mp4", Now));
        await VideoQueueStore.RemoveAsync(db, 1, VideoSubmissionStatus.Pending);

        Assert.Equal(new int?[] { 1 }, await PositionsAsync(test));
        Assert.Equal(1, (await RowAsync(test, other.Id)).QueuePosition);
        Assert.Single(await VideoQueueStore.ListAsync(db, 2));
    }

    [Fact]
    public async Task Remove_as_pending_resets_attempts_and_the_claim()
    {
        using var test = await QueuedAsync(1);
        await using (var db = test.NewContext())
        {
            await VideoQueueStore.TryLockAsync(db, 1, Now);
            await VideoQueueStore.UnlockAfterFailureAsync(db, 1, "boom");
            await VideoQueueStore.RemoveAsync(db, 1, VideoSubmissionStatus.Pending);
        }

        var row = await RowAsync(test, 1);
        Assert.Equal(0, row.QueueUploadAttempts);
        Assert.Null(row.UploadStartedUtc);
        Assert.Null(row.SlotUploadStartedUtc);
    }

    [Fact]
    public async Task Remove_refuses_a_status_it_cannot_set()
    {
        using var test = await QueuedAsync(1);
        await using var db = test.NewContext();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => VideoQueueStore.RemoveAsync(db, 1, VideoSubmissionStatus.Uploaded));
    }

    [Fact]
    public async Task Recording_the_youtube_id_keeps_the_clip_locked_in_the_queue()
    {
        using var test = await QueuedAsync(2);
        await using var db = test.NewContext();
        Assert.False(await VideoQueueStore.RecordYouTubeIdAsync(db, 1, "yt1")); // not locked
        await VideoQueueStore.TryLockAsync(db, 1, Now);

        Assert.True(await VideoQueueStore.RecordYouTubeIdAsync(db, 1, "yt1"));
        Assert.False(await VideoQueueStore.RecordYouTubeIdAsync(db, 1, "yt-other"));

        var row = await RowAsync(test, 1);
        Assert.Equal(VideoSubmissionStatus.Queued, row.Status);
        Assert.Equal("yt1", row.YouTubeVideoId);
        Assert.NotNull(row.SlotUploadStartedUtc);
        Assert.Null(await VideoQueueStore.RemoveAsync(db, 1, VideoSubmissionStatus.Pending));
        Assert.False(await VideoQueueStore.MoveAsync(db, 1, QueueMove.Down));
    }

    [Fact]
    public async Task A_clip_already_on_youtube_is_completed_rather_than_uploaded()
    {
        using var test = await QueuedAsync(2);
        await using var db = test.NewContext();
        Assert.False(VideoQueueStore.AlreadyOnYouTube(await RowAsync(test, 1)));
        await VideoQueueStore.TryLockAsync(db, 1, Now);
        await VideoQueueStore.RecordYouTubeIdAsync(db, 1, "yt1");

        var row = await RowAsync(test, 1);
        Assert.True(VideoQueueStore.AlreadyOnYouTube(row));
        Assert.Equal(new[] { 1 }, (await VideoQueueStore.ListAlreadyOnYouTubeAsync(db)).Select(v => v.Id));

        Assert.Equal("f1.mp4", await VideoQueueStore.CompleteAsync(db, 1, row.YouTubeVideoId!, Now));
        Assert.False(VideoQueueStore.AlreadyOnYouTube(await RowAsync(test, 1)));
        Assert.Empty(await VideoQueueStore.ListAlreadyOnYouTubeAsync(db));
        Assert.Equal(new int?[] { 1 }, await PositionsAsync(test));
    }

    [Fact]
    public async Task UnlockAll_leaves_a_clip_already_on_youtube_locked()
    {
        using var test = await QueuedAsync(2);
        await using var db = test.NewContext();
        await VideoQueueStore.TryLockAsync(db, 1, Now);
        await VideoQueueStore.TryLockAsync(db, 2, Now);
        await VideoQueueStore.RecordYouTubeIdAsync(db, 1, "yt1");

        Assert.Equal(1, await VideoQueueStore.UnlockAllAsync(db));

        Assert.NotNull((await RowAsync(test, 1)).SlotUploadStartedUtc);
        Assert.Null((await RowAsync(test, 2)).SlotUploadStartedUtc);
    }

    [Fact]
    public async Task The_slot_index_skips_clips_uploading_now()
    {
        using var test = await QueuedAsync(3);
        await using var db = test.NewContext();
        var queue = await VideoQueueStore.ListAsync(db, 1);
        Assert.Equal(0, VideoQueueStore.SlotIndex(queue, 1));
        Assert.Equal(2, VideoQueueStore.SlotIndex(queue, 3));
        Assert.Equal(3, VideoQueueStore.SlotIndex(queue, 4));

        await VideoQueueStore.TryLockAsync(db, 1, Now);
        queue = await VideoQueueStore.ListAsync(db, 1);
        Assert.Equal(0, VideoQueueStore.SlotIndex(queue, 2));
        Assert.Equal(2, VideoQueueStore.SlotIndex(queue, 4));
    }

    [Fact]
    public async Task Next_to_upload_skips_a_clip_uploading_now()
    {
        using var test = await QueuedAsync(3);
        await using var db = test.NewContext();
        await VideoQueueStore.TryLockAsync(db, 1, Now);

        Assert.Equal(1, (await VideoQueueStore.HeadAsync(db, 1))!.Id);
        Assert.Equal(2, (await VideoQueueStore.NextToUploadAsync(db, 1))!.Id);
    }

    [Fact]
    public async Task Next_to_upload_includes_a_locked_clip_already_on_youtube()
    {
        using var test = await QueuedAsync(2);
        await using var db = test.NewContext();
        await VideoQueueStore.TryLockAsync(db, 1, Now);
        await VideoQueueStore.RecordYouTubeIdAsync(db, 1, "yt1");

        Assert.Equal(1, (await VideoQueueStore.NextToUploadAsync(db, 1))!.Id);
    }

    [Fact]
    public async Task Next_to_upload_is_null_when_every_clip_is_uploading()
    {
        using var test = await QueuedAsync(1);
        await using var db = test.NewContext();
        await VideoQueueStore.TryLockAsync(db, 1, Now);

        Assert.Null(await VideoQueueStore.NextToUploadAsync(db, 1));
    }

    [Fact]
    public async Task Stuck_uploads_are_locks_older_than_the_cutoff_and_not_on_youtube()
    {
        using var test = await QueuedAsync(4);
        await using var db = test.NewContext();
        await VideoQueueStore.TryLockAsync(db, 1, Now.AddHours(-2));
        await VideoQueueStore.TryLockAsync(db, 2, Now);
        await VideoQueueStore.TryLockAsync(db, 3, Now.AddHours(-2));
        await VideoQueueStore.RecordYouTubeIdAsync(db, 3, "yt3");

        var stuck = await VideoQueueStore.StuckUploadsAsync(db, 1, Now.AddHours(-1));

        Assert.Equal(new[] { 1 }, stuck.Select(v => v.Id));
    }
}
