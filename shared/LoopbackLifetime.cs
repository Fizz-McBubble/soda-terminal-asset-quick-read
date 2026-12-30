namespace Soda.Installation;

// One short-lived service can have several paired tabs. Each tab owns its
// preparation/review window. A result awaiting collection has its own window.
internal sealed class LoopbackLifetime
{
    internal static readonly TimeSpan Preparing = TimeSpan.FromSeconds(90);
    internal static readonly TimeSpan AwaitingResult = TimeSpan.FromMinutes(2);
    internal static readonly TimeSpan Reviewing = TimeSpan.FromMinutes(5);
    internal static readonly TimeSpan Completed = TimeSpan.FromSeconds(8);

    internal object Gate { get; } = new();
    private readonly TimeProvider clock;
    private readonly long started;
    private readonly Dictionary<object, (TimeSpan Until, bool Extended)> deadlines = [];
    private TimeSpan earliestExit = Preparing;
    private bool paired, stopping;
    private int requests;
    private TimeSpan Now => clock.GetElapsedTime(started);

    internal LoopbackLifetime(TimeProvider? clock = null)
    {
        this.clock = clock ?? TimeProvider.System;
        started = this.clock.GetTimestamp();
    }

    internal void Paired(string owner)
    {
        lock (Gate)
        {
            if (!paired) { paired = true; earliestExit = TimeSpan.Zero; }
            Hold(owner, Preparing);
        }
    }

    internal void Hold(object key, TimeSpan duration)
    {
        lock (Gate) deadlines[key] = (Now + duration, false);
    }

    // A positive metadata/status response can arrive in the last second of
    // the collection window. Give its follow-up GET a chance, only once.
    internal void Offer(object key)
    {
        lock (Gate)
        {
            var next = Now + Completed;
            if (deadlines.TryGetValue(key, out var pending) && !pending.Extended && pending.Until < next)
                deadlines[key] = (next, true);
        }
    }

    internal void Finish(object key)
    {
        lock (Gate)
        {
            deadlines.Remove(key);
            earliestExit = Now + Completed;
        }
    }

    // Admission and the final idle decision share the native task gate. Once
    // shutdown wins, no request can race it and reserve a new task.
    internal bool TryEnter()
    {
        lock (Gate)
        {
            if (stopping) return false;
            requests++;
            return true;
        }
    }

    internal void Leave() { lock (Gate) requests--; }

    internal bool TryStop(Func<bool> busy)
    {
        lock (Gate)
        {
            if (stopping || requests != 0 || busy()) return false;
            var now = Now;
            foreach (var pair in deadlines)
                if (pair.Value.Until <= now) deadlines.Remove(pair.Key);
            if (now < earliestExit || deadlines.Count != 0) return false;
            return stopping = true;
        }
    }

    internal async Task WatchAsync(Func<bool> busy, CancellationTokenSource shutdown)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await timer.WaitForNextTickAsync(shutdown.Token))
                if (TryStop(busy)) { shutdown.Cancel(); return; }
        }
        catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { }
    }
}
