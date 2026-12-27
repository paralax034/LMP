namespace LMP.Core.Helpers;

/// <summary>Closes admission immediately; the final operation releases resources without blocking the caller.</summary>
internal sealed class OperationLifetime
{
    private readonly Lock _sync = new();
    private int _active;
    private bool _closed;
    private Action? _releaseAfterDrain;

    public bool IsClosed => Volatile.Read(ref _closed);

    /// <summary>Allocation-free operation guard; use once in a using declaration.</summary>
    internal readonly struct Lease(OperationLifetime? owner) : IDisposable
    {
        public bool IsHeld => owner != null;
        public void Dispose() => owner?.Exit();
    }

    public Lease Enter() => TryEnter() ? new(this) : default;

    public bool TryEnter()
    {
        lock (_sync)
        {
            if (_closed) return false;
            _active++;
            return true;
        }
    }

    public void Exit()
    {
        Action? release;
        lock (_sync)
        {
            if (--_active != 0) return;
            release = _releaseAfterDrain;
            _releaseAfterDrain = null;
        }
        release?.Invoke();
    }

    public void Close(Action release)
    {
        lock (_sync)
        {
            if (_closed) return;
            Volatile.Write(ref _closed, true);
            if (_active != 0)
            {
                _releaseAfterDrain = release;
                return;
            }
        }
        release();
    }
}
