using System.Collections.Concurrent;
using System.Diagnostics.Tracing;

namespace MMUCS.Benchmarks;

/// <summary>
/// What the process allocates, by type: the runtime's allocation samples (an event about every 100 KB a thread allocates,
/// naming the type of the object that crossed it), added up; a large (85 KB or more) or pinned object says so, as those
/// heaps are collected only with gen 2, while the rest fill gen 0, whose collections are the frequent short pauses. A type's share of the samples is about its share of the bytes.
/// </summary>
public sealed class AllocationSampler : EventListener
{
    private readonly ConcurrentDictionary<string, (long Samples, long Bytes)> _types = new();
    private long _samples;

    protected override void OnEventSourceCreated(EventSource source)
    {
        // The GC keyword at Verbose carries GCAllocationTick.
        if (source.Name == "Microsoft-Windows-DotNETRuntime") EnableEvents(source, EventLevel.Verbose, (EventKeywords)0x1);
    }

    protected override void OnEventWritten(EventWrittenEventArgs e)
    {
        if (e.EventName == null || !e.EventName.StartsWith("GCAllocationTick") || e.Payload == null) return;
        int typeAt = e.PayloadNames.IndexOf("TypeName"), amountAt = e.PayloadNames.IndexOf("AllocationAmount64");
        if (typeAt < 0) return;
        int kindAt = e.PayloadNames.IndexOf("AllocationKind");
        uint kind = kindAt >= 0 ? Convert.ToUInt32(e.Payload[kindAt]) : 0;
        string type = (e.Payload[typeAt] as string ?? "?") + (kind switch { 0 => "", 1 => " (large)", 2 => " (pinned)", _ => $" (kind {kind})" });
        long bytes = amountAt >= 0 ? Convert.ToInt64(e.Payload[amountAt]) : 100_000;
        _types.AddOrUpdate(type, (1, bytes), (_, v) => (v.Samples + 1, v.Bytes + bytes));
        Interlocked.Increment(ref _samples);
    }

    /// <summary>Prints the <paramref name="top"/> types by bytes sampled, and clears.</summary>
    public void Print(string title, int top = 20)
    {
        var list = _types.ToArray().OrderByDescending(t => t.Value.Bytes).ToList();
        long all = list.Sum(t => t.Value.Bytes);
        Console.WriteLine($"  allocations {title}: ~{all >> 20} MB in {_samples} samples");
        foreach (var (type, (samples, bytes)) in list.Take(top))
            Console.WriteLine($"    {bytes >> 20,7} MB  {100.0 * bytes / Math.Max(1, all),5:0.0}%  {samples,6}  {type}");
        _types.Clear();
        _samples = 0;
    }
}
