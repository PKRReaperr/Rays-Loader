namespace RaysLoader.Services;

/// <summary>
/// Lets one gallery-dl process at a time use Bunkr, and remembers how long the site asked to be
/// left alone. Inspections and downloads share one gate, because the site counts them together.
/// </summary>
public sealed class BunkrRequestGate
{
    private readonly BunkrInspectionLimits _limits;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly Func<TimeSpan> _now;

    private readonly SemaphoreSlim _turn = new(1, 1);
    // Only used while holding the turn.
    private TimeSpan _cooldownEnd;

    public BunkrRequestGate()
        // Counts from the start of Windows, so that changing the clock cannot stretch a cooldown.
        : this(new BunkrInspectionLimits(), Task.Delay, () => TimeSpan.FromMilliseconds(Environment.TickCount64)) { }

    internal BunkrRequestGate(BunkrInspectionLimits limits, Func<TimeSpan, CancellationToken, Task> delay, Func<TimeSpan> now)
    {
        _limits = limits;
        _delay = delay;
        _now = now;
    }

    /// <summary>Waits for the turn. Everything below needs it, and <see cref="Leave"/> gives it back.</summary>
    internal Task EnterAsync(CancellationToken cancellationToken) => _turn.WaitAsync(cancellationToken);

    internal void Leave() => _turn.Release();

    /// <summary>What is left of the cooldown when that is too long to wait for, and otherwise null.</summary>
    internal TimeSpan? ExcessiveCooldown => _cooldownEnd - _now() is var wait && wait > _limits.MaximumWait ? wait : null;

    /// <summary>Waits until the site may be asked again, and for at least the given time.</summary>
    internal async Task WaitAsync(TimeSpan minimum, CancellationToken cancellationToken)
    {
        var cooldown = _cooldownEnd - _now();
        if (cooldown < minimum) cooldown = AddJitter(minimum);
        if (cooldown > TimeSpan.Zero) await _delay(cooldown, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Starts a cooldown if the site asked for one during a run. That holds for the next link too,
    /// however the run ended, which includes a cancelled one. Only a run without a problem has
    /// recovered from it.
    /// </summary>
    internal void RunEnded(GalleryDlDiagnostics diagnostics, bool recovered)
    {
        if (recovered || (diagnostics.Problem is not Models.BunkrInspectionProblem.RateLimited && !(diagnostics.RetryAfter > TimeSpan.Zero))) return;

        var cooldown = diagnostics.RetryAfter is { } asked && asked > TimeSpan.Zero ? asked : _limits.DefaultCooldown;
        if (cooldown > _limits.MaximumCooldown) cooldown = _limits.MaximumCooldown;
        var wait = AddJitter(cooldown);
        // Jitter alone must not make a wait too long to be worth it.
        if (cooldown <= _limits.MaximumWait && wait > _limits.MaximumWait) wait = _limits.MaximumWait;
        _cooldownEnd = _now() + wait;
    }

    /// <summary>Adds up to a fifth, never less than the given time.</summary>
    private static TimeSpan AddJitter(TimeSpan time) => time * (1 + (Random.Shared.NextDouble() / 5));
}
