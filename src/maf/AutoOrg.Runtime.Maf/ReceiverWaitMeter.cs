using System.Diagnostics;

namespace AutoOrg.Runtime.Maf;

/// <summary>Counts deliveries waiting for their receiver's lock and records how long each waited.</summary>
internal sealed class ReceiverWaitMeter(string orgName)
{
    private long _waiting;

    public long Waiting => Volatile.Read(ref _waiting);

    /// <summary>Starts one wait. Dispose it once the receiver is held or the wait failed.</summary>
    public IDisposable Begin(string targetKind)
    {
        Interlocked.Increment(ref _waiting);
        OrgTelemetry.DeliveryWaiters.Add(1, Tags(targetKind));
        return new Wait(this, targetKind);
    }

    private KeyValuePair<string, object?>[] Tags(string targetKind) => [new("org.name", orgName), new("target.kind", targetKind)];

    private sealed class Wait(ReceiverWaitMeter meter, string targetKind) : IDisposable
    {
        private readonly long _start = Stopwatch.GetTimestamp();

        public void Dispose()
        {
            OrgTelemetry.DeliveryReceiverWait.Record(Stopwatch.GetElapsedTime(_start).TotalSeconds, meter.Tags(targetKind));
            OrgTelemetry.DeliveryWaiters.Add(-1, meter.Tags(targetKind));
            Interlocked.Decrement(ref meter._waiting);
        }
    }
}
