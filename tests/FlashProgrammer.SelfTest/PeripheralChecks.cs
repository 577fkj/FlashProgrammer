using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using FlashProgrammer.Core.Programmers;
using FlashProgrammer.Devices;

namespace FlashProgrammer.SelfTest;

internal static class PeripheralChecks
{
    private const BindingFlags Static = BindingFlags.Static | BindingFlags.NonPublic;
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic;

    public static async Task RunAsync()
    {
        SpiChecks();
        I2cChecks();
        await InterruptChecksAsync();
        await GpioTransactionChecksAsync();
        await using var backend = new Ch347Backend();
        Check(!backend.CanDebugI2cTransactions && !backend.CanWatchGpioInterrupts && backend.GpioPins.Count == 0,
            "disconnected backend exposes no peripheral capability or guessed pin map");
        await using var device = new Ch347Device();
        Throws<ArgumentOutOfRangeException>(() => device.ExecuteI2cTransactionAsync(Guid.Empty, 0x80, [0], 1));
        Throws<ArgumentException>(() => device.StartGpioInterruptsAsync(Guid.Empty, new()));
        Console.WriteLine("Peripheral SPI configuration, I2C boundaries/ACK, GPIO callback lifetime and pin-conflict checks passed offline.");
    }

    private static async Task GpioTransactionChecksAsync()
    {
        Type viewType = typeof(Ch347Device).GetNestedType("LockedGpioView", BindingFlags.NonPublic)!;
        int writes = 0;
        object viewObject = Activator.CreateInstance(viewType,
            [new Func<GpioState>(() => new(0x07, 0x04)), new Action<byte, byte, byte>((_, _, _) => writes++)])!;
        var view = (IProgrammerGpioDebugger)viewObject;
        Check(await view.ReadGpioAsync() == new GpioState(7, 4), "exclusive GPIO view directly returns read state");
        await view.SetGpioAsync(7, 7, 1);
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        Throws<OperationCanceledException>(() => view.SetGpioAsync(7, 7, 1, cancel.Token));
        await view.SetGpioAsync(7, 7, 0, CancellationToken.None);
        Check(writes == 2, "cancelled GPIO operation does not skip explicit uncancelled cleanup");
        ((IDisposable)viewObject).Dispose();
        Check(!view.CanDebugGpio, "exclusive GPIO view becomes unavailable after callback");
        Throws<ObjectDisposedException>(() => view.ReadGpioAsync());
        Throws<ObjectDisposedException>(() => view.SetGpioAsync(7, 7, 1));

        // Exercise the same serialization wrapper used by ExecuteGpioTransactionAsync, without any DLL calls.
        MethodInfo serialized = typeof(Ch347Device).GetMethod("SerializedAsync", Static)!.MakeGenericMethod(typeof(int));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = (Task<int>)serialized.Invoke(null, [new Func<int>(() =>
        {
            entered.SetResult(); finish.Task.GetAwaiter().GetResult(); return 1;
        }), CancellationToken.None])!;
        await entered.Task;
        var second = (Task<int>)serialized.Invoke(null, [new Func<int>(() => { secondEntered.SetResult(); return 2; }), CancellationToken.None])!;
        Check(!secondEntered.Task.IsCompleted, "NativeGate excludes another bus operation during the entire callback");
        finish.SetResult();
        Check(await first == 1 && await second == 2, "NativeGate releases only after the first callback completes");
    }

    private static void SpiChecks()
    {
        MethodInfo build = typeof(Ch347Device).GetMethod("BuildSpiDebugConfig", Static)!;
        MethodInfo inactive = typeof(Ch347Device).GetMethod("SpiInactiveLevel", Static)!;
        Check(new SpiDebugSettings(0, 7, false, 0, 0xFF) == new SpiDebugSettings(), "original SPI constructor defaults remain compatible");
        foreach (byte cs in new byte[] { 0, 1 })
        foreach (bool high in new[] { false, true })
        {
            var settings = new SpiDebugSettings(3, 6, true, cs, 0xA5, high, 123, 65535, 42);
            var config = (SpiConfig)build.Invoke(null, [settings])!;
            Check(config.Mode == 3 && config.Clock == 6 && config.ByteOrder == 0 && config.ChipSelect == (0x80 | cs) &&
                config.ReadOutputDefault == 0xA5 && config.ActiveDelayUs == 123 && config.DeactivateDelayUs == 65535 &&
                config.WriteReadIntervalUs == 42 && config.AutoDeactivateCs == 1 &&
                config.Cs1Polarity == (cs == 0 && high ? 1 : 0) && config.Cs2Polarity == (cs == 1 && high ? 1 : 0),
                "SPI fields preserve selected-CS polarity, byte ordering, fill and microsecond delays");
            Check((ushort)inactive.Invoke(null, [settings])! == (cs == 0 ? 1 : 0x100),
                "SPI cleanup matches the DLL's deassert selector independently of configured polarity");
        }
    }

    private static void I2cChecks()
    {
        var calls = new List<(byte[] Write, int Read)>();
        (byte[], uint) Transfer(byte[] write, int read)
        {
            calls.Add((write.ToArray(), read));
            return (Enumerable.Repeat((byte)0x5A, read).ToArray(), (uint)write.Length + (read > 0 && write.Length > 1 ? 1u : 0));
        }
        var result = I2cTransaction.Execute(0x50, [0x12, 0x34], 3, I2cReadBoundary.RepeatedStart, Transfer);
        Check(result.Acknowledged && result.AckCount == 4 && result.Data.SequenceEqual(new byte[] { 0x5A, 0x5A, 0x5A }) &&
            calls is [{ Read: 3 }] && calls[0].Write.SequenceEqual(new byte[] { 0xA0, 0x12, 0x34 }),
            "register read is one repeated-START stream; slave ACKs include both addresses and prefix, not read data ACKs");
        calls.Clear();
        result = I2cTransaction.Execute(0x50, [0x12, 0x34], 3, I2cReadBoundary.StopStart, Transfer);
        Check(result.Acknowledged && result.AckCount == 4 && calls is [{ Read: 0 }, { Read: 3 }] &&
            calls[1].Write.SequenceEqual(new byte[] { 0xA1 }), "STOP-start read uses explicit write/STOP followed by read/STOP");
        calls.Clear();
        result = I2cTransaction.Execute(0x50, [0x12], 3, I2cReadBoundary.StopStart, (write, read) =>
        {
            calls.Add((write, read));
            return (new byte[read], 1u);
        });
        Check(!result.Acknowledged && result.Data.Length == 0 && calls.Count == 1 && result.ExpectedAckCount == 3,
            "prefix NACK prevents the second STOP-start transaction and exposes no unreliable data");
        result = I2cTransaction.Execute(0x50, [0x12], 3, I2cReadBoundary.RepeatedStart, (_, read) => (new byte[read], 2u));
        Check(!result.Acknowledged && result.Data.Length == 0 && result.ExpectedAckCount == 3,
            "repeated-START read-address NACK is structured failure, not successful read data");
        result = I2cTransaction.Execute(0x50, [], 1, I2cReadBoundary.RepeatedStart, Transfer);
        Check(result.Acknowledged && result.ExpectedAckCount == 1 && calls[^1].Write[0] == 0xA1,
            "current-address read transmits read address directly");
        result = I2cTransaction.Execute(0x50, [0x01, 0x02], 0, I2cReadBoundary.RepeatedStart, Transfer);
        Check(result.Acknowledged && result.ExpectedAckCount == 3, "write ACK total includes device address and every output byte");
        Throws<IOException>(() => I2cTransaction.Execute(0x50, [0], 1, I2cReadBoundary.RepeatedStart, (_, _) => throw new IOException("native BOOL false")));
        Throws<IOException>(() => I2cTransaction.Execute(0x50, [], 2, I2cReadBoundary.RepeatedStart, (_, _) => (new byte[1], 1u)));
        Throws<ArgumentOutOfRangeException>(() => I2cTransaction.Validate(0x50, [], 0, I2cReadBoundary.RepeatedStart));
        Throws<ArgumentOutOfRangeException>(() => I2cTransaction.Validate(0x50, new byte[4096], 0, I2cReadBoundary.RepeatedStart));
        Throws<ArgumentOutOfRangeException>(() => I2cTransaction.Validate(0x50, [], 4097, I2cReadBoundary.RepeatedStart));
        Throws<ArgumentOutOfRangeException>(() => I2cTransaction.Validate(0x80, [0], 0, I2cReadBoundary.RepeatedStart));
        Throws<ArgumentOutOfRangeException>(() => I2cTransaction.Validate(0x50, [0], 0, (I2cReadBoundary)9));
        using var cancelled = new CancellationTokenSource();
        int count = 0;
        Throws<OperationCanceledException>(() => I2cTransaction.Execute(0x50, [0], 1, I2cReadBoundary.StopStart, (write, read) =>
        {
            count++;
            cancelled.Cancel();
            return (Array.Empty<byte>(), (uint)write.Length);
        }, cancelled.Token));
        Check(count == 1, "cancellation between STOP-start segments does not issue the read");
    }

    private static async Task InterruptChecksAsync()
    {
        Guid sessionId = Guid.NewGuid();
        var buffer = new GpioInterruptBuffer(sessionId);
        byte[] raw = [0, 1, 2, 3, 4, 5, 6, 7];
        for (int i = 0; i < GpioInterruptBuffer.Capacity + 3; i++) buffer.Publish(raw);
        raw[0] = 0xFF;
        Check(buffer.DroppedEvents == 3, "bounded callback queue counts every dropped new event");
        buffer.Complete();
        int received = 0;
        await foreach (var entry in buffer.ReadEventsAsync())
        {
            Check(entry.SessionId == sessionId && entry.RawStatus.Length == 8 && entry.RawStatus[0] == 0 &&
                entry.Timestamp <= DateTimeOffset.UtcNow, "event copies raw status and records session and host time");
            received++;
        }
        Check(received == GpioInterruptBuffer.Capacity, "queue completes after retained events are drained");
        Throws<ArgumentException>(() => buffer.Publish([0]));
        Throws<ArgumentException>(() => _ = new GpioInterruptSettings().PinMask);
        Throws<ArgumentException>(() => _ = new GpioInterruptSettings(new(2, GpioInterruptEdge.Falling), new(2, GpioInterruptEdge.Rising)).PinMask);
        Throws<ArgumentOutOfRangeException>(() => _ = new GpioInterruptSettings(new(8, GpioInterruptEdge.Both)).PinMask);
        Throws<ArgumentOutOfRangeException>(() => _ = new GpioInterruptSettings(new(0, (GpioInterruptEdge)3)).PinMask);
        Check(new GpioInterruptSettings(new(0, GpioInterruptEdge.Both), new(7, GpioInterruptEdge.Rising)).PinMask == 0x81,
            "two independent interrupt sources form the correct pin mask");

        Type native = typeof(Ch347Device).Assembly.GetType("FlashProgrammer.Devices.Ch347Native", true)!;
        Type callbackType = native.GetNestedType("GpioInterruptCallback", BindingFlags.NonPublic)!;
        MethodInfo set = native.GetMethod("SetInterruptRoutine", Static)!;
        Check(callbackType.GetCustomAttribute<UnmanagedFunctionPointerAttribute>()?.CallingConvention == CallingConvention.StdCall &&
            callbackType.GetMethod("Invoke")!.ReturnType == typeof(void) &&
            callbackType.GetMethod("Invoke")!.GetParameters() is [{ ParameterType: var pointer }] && pointer == typeof(nint) &&
            set.GetParameters().Select(p => p.ParameterType).SequenceEqual(new[] { typeof(uint), typeof(byte), typeof(byte), typeof(byte), typeof(byte), callbackType }) &&
            set.GetCustomAttribute<DllImportAttribute>()?.EntryPoint == "CH347SetIntRoutine" &&
            set.ReturnParameter.GetCustomAttribute<MarshalAsAttribute>()?.Value == UnmanagedType.Bool,
            "GPIO interrupt ABI is stdcall void callback(PUCHAR) plus ULONG/4xUCHAR/callback registration");

        await using var owner = new Ch347Device();
        Type registrationType = typeof(Ch347Device).GetNestedType("GpioInterruptRegistration", BindingFlags.NonPublic)!;
        object registration = Activator.CreateInstance(registrationType, [owner, sessionId, 0u, (byte)0x10])!;
        var callback = (Delegate)registrationType.GetProperty("Callback")!.GetValue(registration)!;
        nint memory = Marshal.AllocHGlobal(8);
        try
        {
            Marshal.Copy(new byte[] { 10, 11, 12, 13, 14, 15, 16, 17 }, 0, memory, 8);
            callback.DynamicInvoke(memory);
        }
        finally { Marshal.FreeHGlobal(memory); }
        var subscription = (IGpioInterruptSubscription)registration;
        await using (var reader = subscription.ReadEventsAsync().GetAsyncEnumerator())
        {
            Check(await reader.MoveNextAsync() && reader.Current.RawStatus[0] == 10,
                "native-less callback copies unmanaged bytes before the source is freed");
        }
        MethodInfo unregister = registrationType.GetMethod("Unregister")!;
        try { unregister.Invoke(registration, [new Func<bool>(() => false)]); throw new Exception("Expected unregister failure"); }
        catch (TargetInvocationException error) when (error.InnerException is IOException) { }
        Check(ReferenceEquals(callback, registrationType.GetProperty("Callback")!.GetValue(registration)),
            "failed unregister retains the original callback root for retry");
        unregister.Invoke(registration, [new Func<bool>(() => true)]);
        await using (var reader = subscription.ReadEventsAsync().GetAsyncEnumerator())
            Check(!await reader.MoveNextAsync(), "successful unregister completes the reader");

        Type leaseType = typeof(Ch347Device).GetNestedType("OpenLease", BindingFlags.NonPublic)!;
        object lease = RuntimeHelpers.GetUninitializedObject(leaseType);
        var descriptor = new DeviceDescriptor(0, "offline", "id", "CH347F", "WCH", "test", 2, 0, 3, 2,
            4, 1, 1, 500, 500, null, Ch347Device.InferCapabilities(2, 0, 3), null);
        leaseType.GetProperty("Session")!.SetValue(lease, new Ch347ConnectionSession(sessionId, descriptor));
        leaseType.GetProperty("GpioInterrupt")!.SetValue(lease, registration);
        MethodInfo conflict = typeof(Ch347Device).GetMethod("ValidateInterruptBusConflict", Static)!;
        RejectInvocation<InvalidOperationException>(() => conflict.Invoke(null, [lease, DeviceFunctions.Jtag]));
        conflict.Invoke(null, [lease, DeviceFunctions.Spi]);
        conflict.Invoke(null, [lease, DeviceFunctions.I2c]);
        MethodInfo change = typeof(Ch347Device).GetMethod("ValidateGpioPinChange", Static)!;
        RejectInvocation<InvalidOperationException>(() => change.Invoke(null, [lease, (byte)0x10]));
        change.Invoke(null, [lease, (byte)0x01]);
        Check(Ch347GpioPinMap.BusMask(1, DeviceFunctions.Spi) == 0x27 &&
            Ch347GpioPinMap.BusMask(1, DeviceFunctions.I2c) == 0x08 &&
            Ch347GpioPinMap.BusMask(2, DeviceFunctions.Jtag) == 0xF8 &&
            Ch347GpioPinMap.Pins(2)[4].PackagePin == 23 && Ch347GpioPinMap.Pins(1)[0].PackagePin == 6,
            "datasheet package pins and overlap masks distinguish CH347T and CH347F");
        MethodInfo gate = typeof(Ch347Device).GetMethod("HasGpioInterruptExports", Static)!;
        var diagnostics = new Ch347LibraryDiagnostics(true, "offline", null, [],
            new Dictionary<string, bool> { ["CH347GPIO_Get"] = true, ["CH347GPIO_Set"] = true, ["CH347SetIntRoutine"] = true }, [], null);
        Check((bool)gate.Invoke(null, [diagnostics, (byte)2])! && !(bool)gate.Invoke(null, [diagnostics with
        { OptionalExports = new Dictionary<string, bool> { ["CH347GPIO_Get"] = true, ["CH347GPIO_Set"] = true } }, (byte)2])!,
            "interrupt capability requires its confirmed native export");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Peripheral: " + message);
    }
    private static void Throws<T>(Action action) where T : Exception
    {
        try { action(); } catch (T) { return; }
        throw new InvalidOperationException("Expected " + typeof(T).Name);
    }
    private static void RejectInvocation<T>(Action action) where T : Exception
    {
        try { action(); } catch (TargetInvocationException error) when (error.InnerException is T) { return; }
        throw new InvalidOperationException("Expected reflected " + typeof(T).Name);
    }
}
