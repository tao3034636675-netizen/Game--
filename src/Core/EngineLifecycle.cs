namespace FullThrottleGameMode.Core;

// Serializes engine work with stop/dispose. No task join or Dispatcher wait is used.
internal sealed class EngineLifecycle
{
    internal object SyncRoot { get; } = new();
    private bool _stopped;
    private bool _disposed;
    internal bool IsStopped { get { lock (SyncRoot) return _stopped || _disposed; } }

    internal bool Run(Action action)
    {
        lock (SyncRoot)
        {
            if (_stopped || _disposed) return false;
            action();
            return true;
        }
    }

    internal void Restart(Action action)
    {
        lock (SyncRoot)
        {
            if (_disposed) return;
            _stopped = false;
            action();
        }
    }

    internal void Stop(Action restore)
    {
        lock (SyncRoot)
        {
            _stopped = true;
            restore();
        }
    }

    internal void Dispose(Action cleanup)
    {
        lock (SyncRoot)
        {
            if (_disposed) return;
            _disposed = true;
            _stopped = true;
            cleanup();
        }
    }
}

internal static class LifecycleSafety
{
    internal static void RunAll(IEnumerable<Action> actions, Action<Exception> failure)
    {
        foreach (var action in actions)
        {
            try { action(); }
            catch (Exception ex) { try { failure(ex); } catch { } }
        }
    }
}
