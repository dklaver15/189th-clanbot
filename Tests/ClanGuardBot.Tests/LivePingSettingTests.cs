using ClanGuardBot.Services;

namespace ClanGuardBot.Tests;

public class LivePingSettingTests
{
    [Fact]
    public async Task The_live_ping_is_off_until_someone_turns_it_on()
    {
        using var test = new TestDb();
        await using var db = test.NewContext();

        Assert.False(await LivePingSetting.IsOnAsync(db));
    }

    [Fact]
    public async Task Turning_the_live_ping_on_and_off_is_saved()
    {
        using var test = new TestDb();
        await using (var db = test.NewContext())
            await LivePingSetting.SetAsync(db, on: true);
        await using (var db = test.NewContext())
            Assert.True(await LivePingSetting.IsOnAsync(db));

        await using (var db = test.NewContext())
            await LivePingSetting.SetAsync(db, on: false);
        await using (var db = test.NewContext())
            Assert.False(await LivePingSetting.IsOnAsync(db));
    }
}
