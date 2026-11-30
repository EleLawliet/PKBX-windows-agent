namespace Pkbx.Protocol.Tests;

// Port of `seq never repeats across restarts` (CryptoTest.kt) plus protocol §5 rule 1.
public class SeqCounterTests
{
    [Fact]
    public void Seq_never_repeats_across_restarts()
    {
        var store = new InMemorySeqStore();
        var a = new SeqCounter(store);
        Assert.Equal(1, a.Next());
        Assert.Equal(2, a.Next());
        var b = new SeqCounter(store); // process restarted
        Assert.Equal(3, b.Next());
        b.AtLeast(10);
        Assert.Equal(11, b.Next());
        b.AtLeast(5);
        Assert.Equal(12, b.Next());
    }

    [Fact]
    public void The_value_is_saved_before_it_is_handed_out()
    {
        var store = new RecordingStore();
        var counter = new SeqCounter(store);

        var seq = counter.Next();

        Assert.Equal([1L], store.Saved);
        Assert.Equal(1, seq);
    }

    [Fact]
    public void A_failed_save_hands_out_nothing_and_does_not_advance()
    {
        var store = new RecordingStore { FailNext = true };
        var counter = new SeqCounter(store);

        Assert.Throws<IOException>(() => counter.Next());
        Assert.Equal(1, counter.Next());
    }

    [Fact]
    public void AtLeast_never_lowers_and_does_not_save_when_below()
    {
        var store = new RecordingStore(start: 20);
        var counter = new SeqCounter(store);

        counter.AtLeast(5);
        counter.AtLeast(20);

        Assert.Empty(store.Saved);
        Assert.Equal(21, counter.Next());
    }

    [Fact]
    public void Concurrent_callers_never_get_the_same_seq()
    {
        var counter = new SeqCounter(new InMemorySeqStore());
        var seen = new System.Collections.Concurrent.ConcurrentBag<long>();

        Parallel.For(0, 10_000, _ => seen.Add(counter.Next()));

        Assert.Equal(10_000, seen.Distinct().Count());
        Assert.Equal(10_000, seen.Max());
    }

    private sealed class RecordingStore(long start = 0) : ISeqStore
    {
        private long _value = start;
        public List<long> Saved { get; } = [];
        public bool FailNext { get; set; }
        public long Load() => _value;

        public void Save(long value)
        {
            if (FailNext) { FailNext = false; throw new IOException("disk full"); }
            Saved.Add(value);
            _value = value;
        }
    }
}
