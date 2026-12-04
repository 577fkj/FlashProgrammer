using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using FlashProgrammer.Core.Programmers;
using FlashProgrammer.Devices;

namespace FlashProgrammer.SelfTest;

internal static class JtagChecks
{
    public static async Task RunAsync()
    {
        foreach (JtagTapState from in Enum.GetValues<JtagTapState>())
        foreach (JtagTapState to in Enum.GetValues<JtagTapState>())
        {
            JtagTapState reached = from;
            foreach (bool bit in JtagTapController.Path(from, to)) reached = JtagTapController.Next(reached, bit);
            Check(reached == to, $"TAP path {from} -> {to}");
        }
        Check(JtagTapController.Path(JtagTapState.RunTestIdle, JtagTapState.ShiftIr)
            .SequenceEqual(new[] { true, true, false, false }), "official Idle -> Shift-IR TMS=03 example");
        Check(JtagTapController.Path(JtagTapState.Exit1Dr, JtagTapState.RunTestIdle)
            .SequenceEqual(new[] { true, false }), "official Exit1-DR -> Idle TMS=01 example");

        var transport = new FakeTransport();
        var tap = new JtagTapController(transport);
        tap.Reset(true);
        Check(transport.Trst.SequenceEqual(new[] { false, true }) && tap.State == JtagTapState.TestLogicReset,
            "TRST pulse is deasserted and seven high TMS clocks reset the TAP");
        byte[] output = [0xA5, 0x01];
        byte[] result = tap.Shift(JtagRegister.Ir, output, 9, JtagTapState.PauseIr);
        Check(transport.LastShiftBits == 9 && transport.LastOutput!.SequenceEqual(output) &&
            result.SequenceEqual(new byte[] { 0x5A, 0x00 }) && output.SequenceEqual(new byte[] { 0xA5, 0x01 }) &&
            tap.State == JtagTapState.PauseIr && transport.State == JtagTapState.PauseIr,
            "nine-bit IR full-duplex shift is LSB-first, masks its final byte, preserves input and ends paused");
        result = tap.Shift(JtagRegister.Dr, [0x01], 1);
        Check(result.SequenceEqual(new byte[] { 0x00 }) && tap.State == JtagTapState.RunTestIdle,
            "one-bit DR shift exits using its data clock, then updates and returns idle");
        tap.RunIdle(2500);
        Check(transport.TmsLengths.TakeLast(3).SequenceEqual(new[] { 1024, 1024, 452 }) &&
            transport.State == JtagTapState.RunTestIdle, "idle clocks are bounded packets without leaving idle");
        foreach (JtagTapState state in Enum.GetValues<JtagTapState>())
        {
            tap.MoveTo(state);
            Check(tap.State == state && transport.State == state, "all TAP states match transport simulation");
        }
        transport.ThrowOnShift = true;
        Throws<IOException>(() => tap.Shift(JtagRegister.Dr, [0], 1));
        Check(tap.State is null, "transport failure invalidates the tracked state");
        transport.ThrowOnShift = false;
        tap.Reset();
        transport.ThrowOnTrstLow = true;
        Throws<IOException>(() => tap.Reset(true));
        Check(transport.Trst[^1] && tap.State is null, "TRST is deasserted even when assertion fails");
        transport.ThrowOnTrstLow = false;
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        int before = transport.TmsLengths.Count;
        Throws<OperationCanceledException>(() => tap.MoveTo(JtagTapState.RunTestIdle, cancelled.Token));
        Check(transport.TmsLengths.Count == before, "pre-cancelled calls do not clock the TAP");

        Throws<ArgumentOutOfRangeException>(() => JtagTapController.ValidateShift((JtagRegister)99, [0], 1, JtagTapState.RunTestIdle));
        Throws<ArgumentOutOfRangeException>(() => JtagTapController.ValidateShift(JtagRegister.Dr, [], 0, JtagTapState.RunTestIdle));
        Throws<ArgumentOutOfRangeException>(() => JtagTapController.ValidateShift(JtagRegister.Dr, [0], 9, JtagTapState.RunTestIdle));
        Throws<ArgumentException>(() => JtagTapController.ValidateShift(JtagRegister.Dr, [0x80], 1, JtagTapState.RunTestIdle));
        Throws<ArgumentOutOfRangeException>(() => tap.RunIdle(0));
        Throws<ArgumentOutOfRangeException>(() => tap.ScanChain(33));
        JtagTapController.ValidateShift(JtagRegister.Dr, new byte[4096], 32768, JtagTapState.RunTestIdle);
        Throws<ArgumentOutOfRangeException>(() => JtagTapController.ValidateShift(JtagRegister.Dr, new byte[4097], 32769, JtagTapState.RunTestIdle));
        Check(JtagTapController.ClockHertz(0) == 468750 && JtagTapController.ClockHertz(5) == 15000000,
            "documented base clock selectors");
        Throws<ArgumentOutOfRangeException>(() => JtagTapController.ClockHertz(8));
        Throws<ArgumentOutOfRangeException>(() => JtagTapController.ClockHertz(6));

        byte[] chain = ChainBits(2, (0x12345679U, 32), (0U, 1));
        JtagChainDevice[] devices = JtagTapController.DecodeChain(chain, 2);
        Check(devices is [{ Position: 0, IdCode: 0x12345679 }, { Position: 1, IdCode: null }],
            "mixed IDCODE/BYPASS chains decode non-byte-aligned data in TDO order");
        Check(JtagTapController.DecodeChain(Enumerable.Repeat((byte)0xFF, 8).ToArray(), 1).Length == 0,
            "all-one TDO returns no detected devices");
        Throws<IOException>(() => JtagTapController.DecodeChain(new byte[8], 1));
        Throws<IOException>(() => JtagTapController.DecodeChain(ChainBits(1, (0x12345679U, 32), (0x98765431U, 32)), 1));
        transport = new FakeTransport { ShiftResponse = chain };
        tap = new JtagTapController(transport);
        Check(tap.ScanChain(2).SequenceEqual(devices) && transport.LastOutput!.All(value => value == 0xFF) &&
            transport.State == JtagTapState.RunTestIdle, "chain scan resets, shifts in ones and finishes idle");

        AbiChecks();
        CleanupChecks();
        await using var backend = new Ch347Backend();
        Check(backend is IProgrammerJtagDebugger && !backend.CanDebugJtag && backend.JtagState is null,
            "disconnected backend exposes no usable JTAG session");
        await ThrowsAsync<InvalidOperationException>(() => backend.ConfigureJtagAsync());
        await using var device = new Ch347Device();
        Throws<ArgumentOutOfRangeException>(() => device.ConfigureJtagAsync(Guid.Empty, 8));
        Throws<ArgumentOutOfRangeException>(() => device.ConfigureJtagAsync(Guid.Empty, 6));
        Throws<ArgumentException>(() => device.ShiftJtagAsync(Guid.Empty, JtagRegister.Dr, [0xFF], 1));
        await ThrowsAsync<InvalidOperationException>(() => device.ScanJtagChainAsync(Guid.Empty));
        Console.WriteLine("JTAG TAP, packed-bit transfer, chain decoding, validation and ABI checks passed (fake transport only).");
    }

    private static void CleanupChecks()
    {
        Type leaseType = typeof(Ch347Device).GetNestedType("OpenLease", BindingFlags.NonPublic)!;
        object lease = RuntimeHelpers.GetUninitializedObject(leaseType);
        var transport = new FakeTransport();
        var tap = new JtagTapController(transport);
        leaseType.GetProperty("JtagController")!.SetValue(lease, tap);
        MethodInfo cleanup = typeof(Ch347Device).GetMethod("ExecuteJtagWithCleanup", BindingFlags.NonPublic | BindingFlags.Static)!
            .MakeGenericMethod(typeof(int));
        Func<int> cancel = () => throw new OperationCanceledException();
        try { cleanup.Invoke(null, [lease, cancel, false]); throw new InvalidOperationException("Expected cancellation."); }
        catch (TargetInvocationException ex) when (ex.InnerException is OperationCanceledException) { }
        Check(tap.State == JtagTapState.RunTestIdle && transport.State == JtagTapState.RunTestIdle,
            "device cancellation cleanup resets TAP and returns idle without the cancelled token");
        transport.ThrowOnTms = true;
        try { cleanup.Invoke(null, [lease, cancel, false]); throw new InvalidOperationException("Expected cleanup failure."); }
        catch (TargetInvocationException ex) when (ex.InnerException is AggregateException aggregate)
        {
            Check(aggregate.InnerExceptions is [OperationCanceledException, IOException],
                "cleanup error preserves the original cancellation and transport failure");
        }
        Check((bool)leaseType.GetProperty("JtagQuarantined")!.GetValue(lease)! &&
            leaseType.GetProperty("JtagController")!.GetValue(lease) is null,
            "failed TAP cleanup quarantines JTAG until disconnect");
    }

    private static void AbiChecks()
    {
        Type native = typeof(Ch347Device).Assembly.GetType("FlashProgrammer.Devices.Ch347Native", true)!;
        var signatures = new (string Name, string Export, Type[] Parameters)[]
        {
            ("JtagInit", "CH347Jtag_INIT", [typeof(uint), typeof(byte)]),
            ("JtagGetConfig", "CH347Jtag_GetCfg", [typeof(uint), typeof(byte).MakeByRefType()]),
            ("JtagTmsChange", "CH347Jtag_TmsChange", [typeof(uint), typeof(byte[]), typeof(uint), typeof(uint)]),
            ("JtagIoScan", "CH347Jtag_IoScanT", [typeof(uint), typeof(byte[]), typeof(uint), typeof(bool), typeof(bool)]),
            ("JtagResetTrst", "CH347Jtag_ResetTrst", [typeof(uint), typeof(bool)])
        };
        foreach (var signature in signatures)
        {
            MethodInfo method = native.GetMethod(signature.Name, BindingFlags.Static | BindingFlags.NonPublic)!;
            DllImportAttribute import = method.GetCustomAttribute<DllImportAttribute>()!;
            Check(import.EntryPoint == signature.Export && import.CallingConvention == CallingConvention.StdCall &&
                import.ExactSpelling && method.ReturnParameter.GetCustomAttribute<MarshalAsAttribute>()?.Value == UnmanagedType.Bool &&
                method.GetParameters().Select(p => p.ParameterType).SequenceEqual(signature.Parameters), signature.Export + " ABI");
            foreach (ParameterInfo parameter in method.GetParameters().Where(p => p.ParameterType == typeof(bool)))
                Check(parameter.GetCustomAttribute<MarshalAsAttribute>()?.Value == UnmanagedType.Bool,
                    signature.Export + " four-byte input BOOL");
        }
        ParameterInfo[] io = native.GetMethod("JtagIoScan", BindingFlags.Static | BindingFlags.NonPublic)!.GetParameters();
        Check(io[1].IsIn && io[1].IsOut, "IoScanT buffer carries both TDI and TDO");
        MethodInfo gate = typeof(Ch347Device).GetMethod("HasJtagDebugExports", BindingFlags.Static | BindingFlags.NonPublic)!;
        string[] exports = ["CH347Jtag_INIT", "CH347Jtag_GetCfg", "CH347Jtag_TmsChange", "CH347Jtag_IoScanT"];
        var available = exports.ToDictionary(name => name, _ => true);
        var diagnostics = new Ch347LibraryDiagnostics(true, "offline", null, [], available, [], null);
        Check((bool)gate.Invoke(null, [diagnostics, (byte)1])!, "base JTAG gate uses exports present in v1.20, not unavailable Ex exports");
        foreach (string export in exports)
        {
            var missing = new Dictionary<string, bool>(available) { [export] = false };
            Check(!(bool)gate.Invoke(null, [diagnostics with { OptionalExports = missing }, (byte)2])!, export + " required for JTAG");
        }
        Check(!(bool)gate.Invoke(null, [null, (byte)1])! &&
            !(bool)gate.Invoke(null, [diagnostics with { IsLoaded = false }, (byte)1])!, "unloaded DLL cannot expose JTAG");
    }

    private static byte[] ChainBits(int maximumDevices, params (uint Value, int Bits)[] entries)
    {
        byte[] response = Enumerable.Repeat((byte)0xFF, maximumDevices * 4 + 4).ToArray();
        int position = 0;
        foreach (var entry in entries)
        for (int bit = 0; bit < entry.Bits; bit++, position++)
            if (((entry.Value >> bit) & 1) == 0) response[position / 8] &= (byte)~(1 << (position % 8));
        return response;
    }

    private sealed class FakeTransport : IJtagTapTransport
    {
        public JtagTapState State { get; private set; } = JtagTapState.TestLogicReset;
        public List<bool> Trst { get; } = [];
        public List<int> TmsLengths { get; } = [];
        public byte[]? LastOutput { get; private set; }
        public int LastShiftBits { get; private set; }
        public byte[]? ShiftResponse { get; init; }
        public bool ThrowOnShift { get; set; }
        public bool ThrowOnTrstLow { get; set; }
        public bool ThrowOnTms { get; set; }

        public void ClockTms(byte[] packedBits, int bitLength)
        {
            if (ThrowOnTms) throw new IOException("fake TMS transport failure");
            Check(packedBits.Length == (bitLength + 7) / 8, "exact TMS buffer size");
            TmsLengths.Add(bitLength);
            for (int bit = 0; bit < bitLength; bit++)
                State = JtagTapController.Next(State, ((packedBits[bit / 8] >> (bit % 8)) & 1) != 0);
        }
        public void Shift(byte[] packedData, int bitLength)
        {
            Check(State is JtagTapState.ShiftDr or JtagTapState.ShiftIr, "shift entered correct TAP state");
            LastOutput = packedData.ToArray();
            LastShiftBits = bitLength;
            if (ThrowOnShift) throw new IOException("fake shift failure");
            if (ShiftResponse is not null) ShiftResponse.CopyTo(packedData, 0);
            else for (int i = 0; i < packedData.Length; i++) packedData[i] ^= 0xFF;
            State = JtagTapController.Next(State, true);
        }
        public void SetTrst(bool high)
        {
            Trst.Add(high);
            if (!high && ThrowOnTrstLow) throw new IOException("fake TRST assertion failure");
            if (!high) State = JtagTapState.TestLogicReset;
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("JTAG: " + message);
    }
    private static void Throws<T>(Action action) where T : Exception
    {
        try { action(); } catch (T) { return; }
        throw new InvalidOperationException("Expected " + typeof(T).Name);
    }
    private static async Task ThrowsAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); } catch (T) { return; }
        throw new InvalidOperationException("Expected " + typeof(T).Name);
    }
}
