using ClanGuardBot.Services;

namespace ClanGuardBot.Tests;

public class WakeSignalTests
{
    private static readonly TimeSpan Long = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan Short = TimeSpan.FromMilliseconds(20);

    [Fact]
    public async Task A_signal_ends_the_wait_early()
    {
        var signal = new WakeSignal();
        var wait = signal.WaitAsync(Long, CancellationToken.None);

        signal.Signal();

        Assert.True(await wait.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task Without_a_signal_the_wait_runs_out()
    {
        var signal = new WakeSignal();
        Assert.False(await signal.WaitAsync(Short, CancellationToken.None));
    }

    [Fact]
    public async Task Signals_while_nobody_waits_wake_the_next_wait_once()
    {
        var signal = new WakeSignal();
        signal.Signal();
        signal.Signal();

        Assert.True(await signal.WaitAsync(Short, CancellationToken.None));
        Assert.False(await signal.WaitAsync(Short, CancellationToken.None));
    }
}
