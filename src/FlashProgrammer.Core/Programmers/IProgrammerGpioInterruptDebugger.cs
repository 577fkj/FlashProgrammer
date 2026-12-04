using System.Threading.Channels;

namespace FlashProgrammer.Core.Programmers;

public enum GpioInterruptEdge : byte { Falling = 0, Rising = 1, Both = 2 }
public sealed record GpioInterruptPin(byte Pin, GpioInterruptEdge Edge);
public sealed record GpioInterruptSettings(GpioInterruptPin? Int0 = null, GpioInterruptPin? Int1 = null)
{
    public byte PinMask
    {
        get
        {
            if (Int0 is null && Int1 is null) throw new ArgumentException("Select at least one GPIO interrupt source.");
            foreach (GpioInterruptPin pin in new[] { Int0, Int1 }.OfType<GpioInterruptPin>())
                if (pin.Pin > 7 || !Enum.IsDefined(pin.Edge)) throw new ArgumentOutOfRangeException(nameof(PinMask));
            if (Int0 is not null && Int1 is not null && Int0.Pin == Int1.Pin)
                throw new ArgumentException("The two GPIO interrupt sources must use different pins.");
            return (byte)((Int0 is null ? 0 : 1 << Int0.Pin) | (Int1 is null ? 0 : 1 << Int1.Pin));
        }
    }
}

/// <summary>Raw eight-byte SDK status; Timestamp is the host callback time, not the hardware edge time.</summary>
public sealed record GpioInterruptEvent(Guid SessionId, DateTimeOffset Timestamp, byte[] RawStatus);

public interface IGpioInterruptSubscription : IAsyncDisposable
{
    Guid SessionId { get; }
    long DroppedEvents { get; }
    IAsyncEnumerable<GpioInterruptEvent> ReadEventsAsync(CancellationToken token = default);
}

public interface IProgrammerGpioInterruptDebugger
{
    bool CanWatchGpioInterrupts { get; }
    Task<IGpioInterruptSubscription> StartGpioInterruptsAsync(GpioInterruptSettings settings,
        CancellationToken token = default);
}

public sealed record GpioPinDescription(byte Pin, int PackagePin, string Functions);

public interface IProgrammerGpioPinMap
{
    IReadOnlyList<GpioPinDescription> GpioPins { get; }
}

/// <summary>Callback-safe, nonblocking queue. Overflow drops the new event and increments DroppedEvents.</summary>
public sealed class GpioInterruptBuffer(Guid sessionId)
{
    public const int Capacity = 256;
    private readonly Channel<GpioInterruptEvent> events = Channel.CreateBounded<GpioInterruptEvent>(
        new BoundedChannelOptions(Capacity) { FullMode = BoundedChannelFullMode.Wait, AllowSynchronousContinuations = false });
    private long dropped;
    private int completed;
    public long DroppedEvents => Interlocked.Read(ref dropped);

    public void Publish(ReadOnlySpan<byte> rawStatus)
    {
        if (rawStatus.Length != 8) throw new ArgumentException("GPIO interrupt status must contain eight bytes.", nameof(rawStatus));
        if (Volatile.Read(ref completed) != 0) return;
        var entry = new GpioInterruptEvent(sessionId, DateTimeOffset.UtcNow, rawStatus.ToArray());
        if (!events.Writer.TryWrite(entry)) Interlocked.Increment(ref dropped);
    }

    public IAsyncEnumerable<GpioInterruptEvent> ReadEventsAsync(CancellationToken token = default)
        => events.Reader.ReadAllAsync(token);

    public void Complete(Exception? error = null)
    {
        Interlocked.Exchange(ref completed, 1);
        events.Writer.TryComplete(error);
    }
}
