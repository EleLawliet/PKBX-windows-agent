namespace Pkbx.Protocol;

/// <summary>Persists the last <c>seq</c> handed out. Must survive restarts, or the server answers 409 <c>stale_seq</c>.</summary>
public interface ISeqStore
{
    long Load();
    void Save(long value);
}

/// <summary>
/// The device's single message counter, shared by both transports (protocol §5 rule 1).
/// The value is saved before it is handed out, so a crash can skip numbers but never repeat one.
/// </summary>
public sealed class SeqCounter(ISeqStore store)
{
    private readonly Lock _gate = new();
    private long _last = store.Load();

    public long Next()
    {
        lock (_gate)
        {
            var value = _last + 1;
            store.Save(value);
            _last = value;
            return value;
        }
    }

    /// <summary>Never go below what the server already accepted (e.g. after restoring an old backup).</summary>
    public void AtLeast(long value)
    {
        lock (_gate)
        {
            if (value <= _last) return;
            store.Save(value);
            _last = value;
        }
    }
}

public sealed class InMemorySeqStore(long value = 0) : ISeqStore
{
    private long _value = value;
    public long Load() => Interlocked.Read(ref _value);
    public void Save(long value) => Interlocked.Exchange(ref _value, value);
}
