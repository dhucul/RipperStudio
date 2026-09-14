namespace RipperStudio.Core.Ripping;

/// <summary>Tracks exclusive operation kinds and provides a completion barrier for shutdown.</summary>
public sealed class OperationTracker
{
    private readonly object _gate = new();
    private readonly HashSet<string> _active = [];
    private TaskCompletionSource _idle = Completed();
    private bool _stopping;

    public int Count { get { lock (_gate) return _active.Count; } }
    public bool IsBusy(string key) { lock (_gate) return _active.Contains(key); }
    public Task WhenIdle { get { lock (_gate) return _idle.Task; } }

    public IDisposable? TryBegin(string key)
    {
        lock (_gate)
        {
            if (_stopping || !_active.Add(key)) return null;
            if (_active.Count == 1) _idle = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return new Lease(this, key);
        }
    }

    /// <summary>Atomically stops admission and captures all operations that must finish.</summary>
    public Task StopAndDrain()
    {
        lock (_gate) { _stopping = true; return _idle.Task; }
    }

    private void End(string key)
    {
        lock (_gate)
        {
            if (_active.Remove(key) && _active.Count == 0) _idle.TrySetResult();
        }
    }

    private static TaskCompletionSource Completed()
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        completion.SetResult();
        return completion;
    }

    private sealed class Lease(OperationTracker owner, string key) : IDisposable
    {
        private OperationTracker? _owner = owner;
        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.End(key);
    }
}
