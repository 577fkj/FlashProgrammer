namespace FlashProgrammer.Core.Programmers;

/// <summary>Synchronous packed-bit transport. Shift exchanges bits and leaves the TAP in Exit1-DR/IR.</summary>
public interface IJtagTapTransport
{
    void ClockTms(byte[] packedBits, int bitLength);
    void Shift(byte[] packedData, int bitLength);
    void SetTrst(bool high);
}

/// <summary>IEEE 1149.1 TAP sequencing, independent of the native adapter.</summary>
public sealed class JtagTapController(IJtagTapTransport transport)
{
    public const int MaximumShiftBits = 32768;
    public const int MaximumChainDevices = 32;
    private JtagTapState? state;
    public JtagTapState? State => state;

    public static int ClockHertz(byte clock) => clock switch
    {
        0 => 468750, 1 => 937500, 2 => 1875000, 3 => 3750000,
        // The installed v1.20 DLL rejects selectors above 5, despite newer demo entries for 6/7.
        4 => 7500000, 5 => 15000000,
        _ => throw new ArgumentOutOfRangeException(nameof(clock))
    };

    public static void ValidateShift(JtagRegister register, byte[] output, int bitLength, JtagTapState endState)
    {
        ArgumentNullException.ThrowIfNull(output);
        if (!Enum.IsDefined(register)) throw new ArgumentOutOfRangeException(nameof(register));
        ValidateState(endState);
        if (bitLength is < 1 or > MaximumShiftBits || output.Length != (bitLength + 7) / 8)
            throw new ArgumentOutOfRangeException(nameof(bitLength), "JTAG requires 1..32768 bits and an exact packed buffer length.");
        int tail = bitLength % 8;
        if (tail != 0 && (output[^1] >> tail) != 0)
            throw new ArgumentException("Unused high bits in the final JTAG byte must be zero.", nameof(output));
    }

    public void Reset(bool pulseTrst = false, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        state = null;
        if (pulseTrst)
        {
            try { transport.SetTrst(false); }
            finally { transport.SetTrst(true); }
        }
        transport.ClockTms([0x7F], 7);
        state = JtagTapState.TestLogicReset;
        token.ThrowIfCancellationRequested();
    }

    public void MoveTo(JtagTapState target, CancellationToken token = default)
    {
        ValidateState(target);
        token.ThrowIfCancellationRequested();
        if (state is null) Reset(token: token);
        bool[] path = Path(state!.Value, target);
        if (path.Length != 0)
        {
            state = null;
            transport.ClockTms(Pack(path), path.Length);
            state = target;
        }
        token.ThrowIfCancellationRequested();
    }

    public byte[] Shift(JtagRegister register, byte[] output, int bitLength,
        JtagTapState endState = JtagTapState.RunTestIdle, CancellationToken token = default)
    {
        ValidateShift(register, output, bitLength, endState);
        byte[] data = (byte[])output.Clone();
        MoveTo(register == JtagRegister.Dr ? JtagTapState.ShiftDr : JtagTapState.ShiftIr, token);
        state = null;
        transport.Shift(data, bitLength);
        state = register == JtagRegister.Dr ? JtagTapState.Exit1Dr : JtagTapState.Exit1Ir;
        token.ThrowIfCancellationRequested();
        MoveTo(endState, token);
        if (bitLength % 8 != 0) data[^1] &= (byte)((1 << (bitLength % 8)) - 1);
        return data;
    }

    public void RunIdle(int cycles, CancellationToken token = default)
    {
        if (cycles is < 1 or > MaximumShiftBits) throw new ArgumentOutOfRangeException(nameof(cycles));
        MoveTo(JtagTapState.RunTestIdle, token);
        // TmsChange expands each bit into two bytes; keep every native packet below 4096 bytes.
        for (int remaining = cycles; remaining > 0;)
        {
            token.ThrowIfCancellationRequested();
            int count = Math.Min(remaining, 1024);
            state = null;
            transport.ClockTms(new byte[(count + 7) / 8], count);
            state = JtagTapState.RunTestIdle;
            remaining -= count;
        }
        token.ThrowIfCancellationRequested();
    }

    public JtagChainDevice[] ScanChain(int maximumDevices = 16, CancellationToken token = default)
    {
        if (maximumDevices is < 1 or > MaximumChainDevices) throw new ArgumentOutOfRangeException(nameof(maximumDevices));
        Reset(token: token);
        int bits = maximumDevices * 32 + 32;
        byte[] ones = Enumerable.Repeat((byte)0xFF, bits / 8).ToArray();
        byte[] response = Shift(JtagRegister.Dr, ones, bits, JtagTapState.RunTestIdle, token);
        return DecodeChain(response, maximumDevices);
    }

    public static JtagChainDevice[] DecodeChain(byte[] response, int maximumDevices)
    {
        ArgumentNullException.ThrowIfNull(response);
        if (maximumDevices is < 1 or > MaximumChainDevices || response.Length != maximumDevices * 4 + 4)
            throw new ArgumentOutOfRangeException(nameof(maximumDevices));
        var devices = new List<JtagChainDevice>();
        int position = 0;
        while (position + 32 <= response.Length * 8)
        {
            uint value = 0;
            for (int bit = 0; bit < 32; bit++)
                value |= (uint)((response[(position + bit) / 8] >> ((position + bit) % 8)) & 1) << bit;
            if (value == uint.MaxValue) return devices.ToArray();
            if (devices.Count == maximumDevices)
                throw new IOException("JTAG chain exceeds the selected device limit or TDO has no valid chain terminator.");
            bool hasId = (value & 1) != 0;
            devices.Add(new JtagChainDevice(devices.Count, hasId ? value : null));
            position += hasId ? 32 : 1;
        }
        throw new IOException("JTAG chain response ended before the shifted-in terminator.");
    }

    public static JtagTapState Next(JtagTapState current, bool tms)
    {
        ValidateState(current);
        return (current, tms) switch
        {
            (JtagTapState.TestLogicReset, false) => JtagTapState.RunTestIdle,
            (JtagTapState.TestLogicReset, true) => JtagTapState.TestLogicReset,
            (JtagTapState.RunTestIdle, false) => JtagTapState.RunTestIdle,
            (JtagTapState.RunTestIdle, true) => JtagTapState.SelectDrScan,
            (JtagTapState.SelectDrScan, false) => JtagTapState.CaptureDr,
            (JtagTapState.SelectDrScan, true) => JtagTapState.SelectIrScan,
            (JtagTapState.CaptureDr, false) => JtagTapState.ShiftDr,
            (JtagTapState.CaptureDr, true) => JtagTapState.Exit1Dr,
            (JtagTapState.ShiftDr, false) => JtagTapState.ShiftDr,
            (JtagTapState.ShiftDr, true) => JtagTapState.Exit1Dr,
            (JtagTapState.Exit1Dr, false) => JtagTapState.PauseDr,
            (JtagTapState.Exit1Dr, true) => JtagTapState.UpdateDr,
            (JtagTapState.PauseDr, false) => JtagTapState.PauseDr,
            (JtagTapState.PauseDr, true) => JtagTapState.Exit2Dr,
            (JtagTapState.Exit2Dr, false) => JtagTapState.ShiftDr,
            (JtagTapState.Exit2Dr, true) => JtagTapState.UpdateDr,
            (JtagTapState.UpdateDr, false) => JtagTapState.RunTestIdle,
            (JtagTapState.UpdateDr, true) => JtagTapState.SelectDrScan,
            (JtagTapState.SelectIrScan, false) => JtagTapState.CaptureIr,
            (JtagTapState.SelectIrScan, true) => JtagTapState.TestLogicReset,
            (JtagTapState.CaptureIr, false) => JtagTapState.ShiftIr,
            (JtagTapState.CaptureIr, true) => JtagTapState.Exit1Ir,
            (JtagTapState.ShiftIr, false) => JtagTapState.ShiftIr,
            (JtagTapState.ShiftIr, true) => JtagTapState.Exit1Ir,
            (JtagTapState.Exit1Ir, false) => JtagTapState.PauseIr,
            (JtagTapState.Exit1Ir, true) => JtagTapState.UpdateIr,
            (JtagTapState.PauseIr, false) => JtagTapState.PauseIr,
            (JtagTapState.PauseIr, true) => JtagTapState.Exit2Ir,
            (JtagTapState.Exit2Ir, false) => JtagTapState.ShiftIr,
            (JtagTapState.Exit2Ir, true) => JtagTapState.UpdateIr,
            (JtagTapState.UpdateIr, false) => JtagTapState.RunTestIdle,
            _ => JtagTapState.SelectDrScan
        };
    }

    public static bool[] Path(JtagTapState from, JtagTapState to)
    {
        ValidateState(from); ValidateState(to);
        var queue = new Queue<(JtagTapState State, bool[] Bits)>();
        var visited = new HashSet<JtagTapState> { from };
        queue.Enqueue((from, []));
        while (queue.TryDequeue(out var item))
        {
            if (item.State == to) return item.Bits;
            foreach (bool bit in new[] { false, true })
            {
                JtagTapState next = Next(item.State, bit);
                if (visited.Add(next)) queue.Enqueue((next, [.. item.Bits, bit]));
            }
        }
        throw new InvalidOperationException("No TAP path found.");
    }

    public static void ValidateState(JtagTapState state)
    {
        if (!Enum.IsDefined(state)) throw new ArgumentOutOfRangeException(nameof(state));
    }

    private static byte[] Pack(bool[] bits)
    {
        byte[] data = new byte[(bits.Length + 7) / 8];
        for (int i = 0; i < bits.Length; i++) if (bits[i]) data[i / 8] |= (byte)(1 << (i % 8));
        return data;
    }
}
