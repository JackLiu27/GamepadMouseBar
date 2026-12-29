using System.Collections.Concurrent;

namespace GamepadMouseBar;

/// <summary>
/// One background thread for work that must not run on the 1000 Hz cursor thread: key sequences
/// with Thread.Sleep gaps, app launch / activation (Process enumeration, COM shortcut resolution)
/// and config file writes. FIFO, so posted work keeps its order. STA, for the WScript.Shell COM
/// object that resolves .lnk shortcuts.
/// </summary>
internal sealed class ActionWorker : IDisposable
{
    readonly BlockingCollection<(string Label, Action Work)> _queue = new();
    readonly Thread _thread;

    public ActionWorker(string name)
    {
        _thread = new Thread(Run) { IsBackground = true, Name = name };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
    }

    public void Post(string label, Action work)
    {
        try { _queue.Add((label, work)); }
        catch (InvalidOperationException) { /* shutting down */ }
    }

    void Run()
    {
        foreach (var item in _queue.GetConsumingEnumerable())
        {
            try { item.Work(); }
            catch (Exception ex) { Logger.Write("action '" + item.Label + "' failed: " + ex.Message); }
        }
    }

    /// <summary>Lets queued work finish (bounded), then stops the thread.</summary>
    public void Dispose()
    {
        _queue.CompleteAdding();
        if (Thread.CurrentThread != _thread) _thread.Join(2000);
    }
}
