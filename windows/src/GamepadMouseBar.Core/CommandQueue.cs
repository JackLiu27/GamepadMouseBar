using System.Collections.Concurrent;

namespace GamepadMouseBar.Core;

/// <summary>
/// Single-owner command queue: any thread posts, the owning (engine) thread drains at the start of
/// each tick. Engine state is only ever mutated on the owning thread.
/// </summary>
public sealed class CommandQueue
{
    readonly ConcurrentQueue<Action> _queue = new();

    public int Count => _queue.Count;

    public void Post(Action command) => _queue.Enqueue(command);

    /// <summary>
    /// Runs the commands queued so far. Commands posted while draining run on the next drain, so a
    /// command that re-posts itself cannot starve the tick. Returns how many ran.
    /// </summary>
    public int Drain(Action<Exception>? onError = null)
    {
        int budget = _queue.Count;
        int ran = 0;
        while (ran < budget && _queue.TryDequeue(out var command))
        {
            ran++;
            try { command(); }
            catch (Exception ex) { onError?.Invoke(ex); }
        }
        return ran;
    }
}
