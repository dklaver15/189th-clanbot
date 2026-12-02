namespace ClanGuardBot.Services;

/// <summary>
/// Lets one side cut another's timed wait short. Signals sent while nobody waits
/// collapse into one, which wakes the next wait straight away.
/// </summary>
internal sealed class WakeSignal
{
    private readonly SemaphoreSlim _signal = new(0, 1);

    /// <summary>Wakes the current or next wait.</summary>
    public void Signal()
    {
        try
        {
            _signal.Release();
        }
        catch (SemaphoreFullException)
        {
            // Already signalled.
        }
    }

    /// <summary>Waits up to <paramref name="timeout"/>. True when a signal ended the wait early.</summary>
    public Task<bool> WaitAsync(TimeSpan timeout, CancellationToken ct) => _signal.WaitAsync(timeout, ct);
}
