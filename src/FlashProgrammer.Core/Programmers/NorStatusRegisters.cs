using System.Diagnostics;
using FlashProgrammer.Chips;

namespace FlashProgrammer.Core.Programmers;

/// <summary>Catalog-defined NOR status transactions, register permissions and write restrictions.</summary>
public sealed class NorStatusProfile
{
    private NorStatusProfile(ChipCatalog catalog, ChipEntry chip, int maximumClockHz)
    {
        if (!catalog.SelectableChips.Any(candidate => ReferenceEquals(candidate, chip)))
            throw new ArgumentException("The chip entry is not from this catalog snapshot.", nameof(chip));
        Chip = chip;
        if (chip.Bus != "SPI_NOR") throw new NotSupportedException("NOR status control requires an SPI NOR record.");
        Protocol = chip.NorStatusProtocol;
        EditorProtocol = chip.NorStatusEditorProtocol ?? (chip.StatusRegisters is { Protocol: "catalog-status-v1" } definition
            ? BuildCatalogEditor(definition) : throw new NotSupportedException("The NOR status protocol is not defined."));
        (ClockIndex, ActualClockHz) = NorProgramProfile.SelectClock(Math.Min(chip.ClockHz > 0 ? chip.ClockHz : 468_750, maximumClockHz));
        ChipKey = chip.Key; CatalogSha256 = catalog.Sha256;
        CanWriteProtection = Registers.Any(register => register.EditableMask != 0);
    }

    public string ChipKey { get; }
    internal ChipEntry Chip { get; }
    internal ChipStatusDefinition? Definition => EditorProtocol.Strategy == "catalog-status-v1" ? Chip.StatusRegisters : null;
    public string CatalogSha256 { get; }
    public byte ClockIndex { get; }
    public int ActualClockHz { get; }
    public bool CanWriteProtection { get; }
    public NorStatusProtocol? Protocol { get; }
    public NorStatusEditorProtocol EditorProtocol { get; }
    public IReadOnlyList<NorStatusRegisterDescriptor> Registers => EditorProtocol.Registers;
    public bool IsForbiddenWrite(NorStatusSnapshot value) => EditorProtocol.ForbiddenWrites.Any(rule =>
        (value.Sr1 & rule.Sr1Mask) == rule.Sr1Mask && (value.Sr2 & rule.Sr2Mask) == rule.Sr2Mask &&
        (value.Sr3 & rule.Sr3Mask) == rule.Sr3Mask);
    public static NorStatusProfile FromCatalog(ChipCatalog catalog, ChipEntry chip, int maximumClockHz = int.MaxValue)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(chip);
        return new(catalog, chip, maximumClockHz);
    }

    private static NorStatusEditorProtocol BuildCatalogEditor(ChipStatusDefinition definition)
    {
        if (definition.Registers.Any(register => register.ReadCommand is not ("05" or "35" or "15" or "A1" or "2B")) ||
            definition.WriteCommands.Any(write => write.Command is not ("01" or "31" or "11" or "F1" or "2F")))
            throw new NotSupportedException("The NOR status definition contains an unsupported status command.");
        var registers = definition.Registers.OrderBy(register => register.Index).Select(register =>
        {
            var fields = register.Bits.Select((name, bit) => new NorStatusFieldDescriptor(
                name is "BP0" or "BP1" or "BP2" or "BP3" or "BP4" ? "BP" : name,
                name, register.Index, (byte)(1 << bit),
                ((register.EditableMask ?? 0) & (1 << bit)) != 0,
                ((register.OneTimeMask ?? 0) & (1 << bit)) != 0))
                .ToArray();
            return new NorStatusRegisterDescriptor(register.Index, register.Name, Convert.FromHexString(register.ReadCommand)[0],
                register.ReadOnlyMask ?? 0xFF, register.EditableMask ?? 0, register.OneTimeMask ?? 0, fields);
        }).ToArray();
        if (!registers.Select(register => register.Index).SequenceEqual(Enumerable.Range(0, registers.Length)) ||
            definition.WriteCommands.SelectMany(write => write.Registers).Any(index => index >= registers.Length) ||
            definition.WriteCommands.SelectMany(write => write.Registers).Distinct().Count() !=
                definition.WriteCommands.Sum(write => write.Registers.Count))
            throw new NotSupportedException("The NOR status definition has inconsistent register indices.");
        for (int i = 0; i < registers.Length; i++)
            if (!definition.WriteCommands.Any(write => write.Registers.Contains(i)))
                registers[i] = registers[i] with { ReadOnlyMask = 0xFF, EditableMask = 0 };
        byte SuspendedMask(int index) => index < registers.Length
            ? (byte)registers[index].Fields.Where(field => field.Key is "PSB" or "ESB" or "SUS" or "SUS1" or "SUS2")
                .Aggregate(0, (mask, field) => mask | field.Mask)
            : (byte)0;
        return new("catalog-status-v1", 0x01, 0x06, 0x50, registers.Length, false, false, 1000,
            registers, [], (byte)(3 | SuspendedMask(0)), SuspendedMask(1), SuspendedMask(2));
    }
}

public enum NorProtectionMode { None, All }
public sealed record NorStatusSnapshot(byte Sr1, byte Sr2, byte Sr3)
{
    public bool IsBusy => (Sr1 & 1) != 0;
    public bool IsSuspended => (Sr2 & 0x80) != 0;
    public bool UsesIndividualLocks => (Sr3 & 4) != 0;
    public bool IsAllProtected => !UsesIndividualLocks && (Sr2 & 0x40) == 0 && (Sr1 & 0x1C) == 0x1C;
    public bool IsUnprotected => !UsesIndividualLocks && (Sr2 & 0x40) == 0 && (Sr1 & 0x1C) == 0;
}

public sealed class NorStatusWriteException(string message, bool registersMayHaveChanged,
    NorStatusSnapshot before, NorStatusSnapshot? after, Exception inner) : IOException(message, inner)
{
    public bool RegistersMayHaveChanged { get; } = registersMayHaveChanged;
    public NorStatusSnapshot Before { get; } = before;
    public NorStatusSnapshot? After { get; } = after;
}

public sealed class NorStatusWriteCanceledException(string message, bool registersMayHaveChanged,
    NorStatusSnapshot before, Exception inner, CancellationToken token) : OperationCanceledException(message, inner, token)
{
    public bool RegistersMayHaveChanged { get; } = registersMayHaveChanged;
    public NorStatusSnapshot Before { get; } = before;
}

/// <summary>Writes only profile-defined fields and never changes OTP, read-only, reserved or unknown bits.</summary>
public static class NorStatusRegisters
{
    public static async Task<NorStatusSnapshot> ReadAsync(NorStatusProfile profile, IProgrammerSpiDebugger spi,
        CancellationToken token = default, bool manualTargetConfirmed = false)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(spi);
        if (profile.EditorProtocol.ManualTargetConfirmation && !manualTargetConfirmed)
            throw new InvalidOperationException("Confirm the exact chip model from its marking before reading status registers; the ID is shared by variants.");
        await CheckIdAsync(profile, spi, token).ConfigureAwait(false);
        return await ReadRegistersAsync(profile, spi, token).ConfigureAwait(false);
    }

    public static async Task<NorStatusSnapshot> SetProtectionAsync(NorStatusProfile profile, NorProtectionMode mode,
        bool confirmed, IProgrammerSpiDebugger spi, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(spi);
        if (profile.Protocol is null)
            throw new NotSupportedException("The NOR protection protocol is not defined.");
        if (!profile.CanWriteProtection) throw new InvalidOperationException("The selected NOR profile does not support protection changes.");
        if (!confirmed) throw new InvalidOperationException("The volatile NOR protection change must be explicitly confirmed.");
        if (mode is not NorProtectionMode.None and not NorProtectionMode.All) throw new ArgumentOutOfRangeException(nameof(mode));
        NorStatusSnapshot before = await ReadAsync(profile, spi, token).ConfigureAwait(false);
        if ((before.Sr1 & 0x83) != 0 || (before.Sr2 & 0x81) != 0 || before.UsesIndividualLocks || (before.Sr2 & 0x02) == 0)
            throw new NotSupportedException("NOR protection control requires idle/WEL=0, no unknown SR1 bit7, SRL=0, SUS=0, WPS=0 and the IQ/.Q fixed QE=1 state.");
        byte bpMask = profile.Protocol?.BpMask ?? 0x1C, cmpMask = profile.Protocol?.CmpMask ?? 0x40;
        byte sr1 = (byte)((before.Sr1 & ~bpMask) | (mode == NorProtectionMode.All ? bpMask : 0));
        byte sr2 = (byte)(before.Sr2 & ~cmpMask);
        NorStatusSnapshot expected = new(sr1, sr2, before.Sr3);
        if (before == expected) return before;
        bool possiblyChanged = false;
        NorStatusSnapshot? after = null;
        try
        {
            if (await ReadRegistersAsync(profile, spi, token).ConfigureAwait(false) != before)
                throw new IOException("NOR status changed during protection preflight.");
            possiblyChanged = true;
            await WriteSnapshotCoreAsync(profile, before, expected, token, spi).ConfigureAwait(false);
            // 50h volatile writes never assert BUSY; tSHSL2 is respected before direct readback.
            await Task.Delay(profile.Protocol?.RefreshWaitMs ?? 1, token).ConfigureAwait(false);
            after = await ReadRegistersAsync(profile, spi, token).ConfigureAwait(false);
            if (after != expected || mode == NorProtectionMode.All && !after.IsAllProtected || mode == NorProtectionMode.None && !after.IsUnprotected)
                throw new IOException($"NOR volatile protection readback mismatch: expected {expected}, actual {after}; unrelated status bits must remain unchanged.");
            return after;
        }
        catch (OperationCanceledException error)
        {
            throw new NorStatusWriteCanceledException("NOR volatile protection change was cancelled; registers may have changed.", possiblyChanged, before, error, token);
        }
        catch (Exception error)
        {
            throw new NorStatusWriteException("NOR volatile protection change failed; no write retry is performed: " + error.Message,
                possiblyChanged, before, after, error);
        }
    }

    public static async Task<NorStatusSnapshot> WriteAsync(NorStatusProfile profile, NorStatusSnapshot expected,
        NorStatusSnapshot desired, bool confirmed, IProgrammerSpiDebugger spi, CancellationToken token = default,
        bool manualTargetConfirmed = false)
    {
        ArgumentNullException.ThrowIfNull(profile); ArgumentNullException.ThrowIfNull(spi);
        if (!profile.CanWriteProtection) throw new InvalidOperationException("The selected NOR profile does not support status edits.");
        if (!confirmed) throw new InvalidOperationException("The status-register edit must be explicitly confirmed.");
        if (profile.EditorProtocol.ManualTargetConfirmation && !manualTargetConfirmed)
            throw new InvalidOperationException("Confirm the exact chip model from its marking; the ID is shared by variants.");
        for (int i = 0; i < profile.EditorProtocol.RegisterCount; i++)
        {
            byte oldValue = i == 0 ? expected.Sr1 : i == 1 ? expected.Sr2 : expected.Sr3;
            byte newValue = i == 0 ? desired.Sr1 : i == 1 ? desired.Sr2 : desired.Sr3;
            var descriptor = profile.Registers[i];
            byte changed = (byte)(oldValue ^ newValue);
            if ((changed & descriptor.ReadOnlyMask) != 0 || (changed & descriptor.OneTimeMask) != 0 ||
                (changed & ~descriptor.EditableMask) != 0)
                throw new InvalidOperationException($"Register {descriptor.Name} contains a read-only, reserved or one-time bit change.");
        }
        if (profile.IsForbiddenWrite(desired))
            throw new InvalidOperationException("The requested status values select a power-down or permanently locked state.");
        NorStatusSnapshot actual = await ReadAsync(profile, spi, token, manualTargetConfirmed).ConfigureAwait(false);
        if (actual != expected) throw new InvalidOperationException("The status registers changed since the editor snapshot; reread before writing.");
        NorStatusEditorProtocol protocol = profile.EditorProtocol;
        if ((expected.Sr1 & protocol.Idle1Mask) != 0 || (expected.Sr2 & protocol.Idle2Mask) != 0 ||
            (expected.Sr3 & protocol.Idle3Mask) != 0)
            throw new InvalidOperationException("NOR status edits require the configured idle register state.");
        if (expected == desired) return actual;
        bool possiblyChanged = false;
        try
        {
            await WriteSnapshotCoreAsync(profile, expected, desired, token, spi,
                () => possiblyChanged = true).ConfigureAwait(false);
            NorStatusSnapshot after = await ReadAsync(profile, spi, token, manualTargetConfirmed).ConfigureAwait(false);
            if (after != desired) throw new IOException($"Status register readback mismatch: expected {desired}, actual {after}.");
            return after;
        }
        catch (OperationCanceledException error) { throw new NorStatusWriteCanceledException("Status-register write cancelled; registers may have changed.", possiblyChanged, expected, error, token); }
        catch (Exception error) { throw new NorStatusWriteException("Status-register write failed; no retry: " + error.Message, possiblyChanged, expected, null, error); }
    }

    private static async Task WriteSnapshotCoreAsync(NorStatusProfile profile, NorStatusSnapshot before, NorStatusSnapshot desired,
        CancellationToken token, IProgrammerSpiDebugger spi, Action? onWriteAttempt = null)
    {
        NorStatusEditorProtocol p = profile.EditorProtocol;
        if (profile.Definition is { } definition)
        {
            foreach (ChipStatusWriteDefinition write in definition.WriteCommands)
            {
                byte Value(NorStatusSnapshot snapshot, int index) => index == 0 ? snapshot.Sr1 : index == 1 ? snapshot.Sr2 : snapshot.Sr3;
                if (write.Registers.All(index => Value(before, index) == Value(desired, index))) continue;
                await TransferAsync(profile, spi, [p.WriteEnableOpcode], 0, token).ConfigureAwait(false);
                byte enabled = (await TransferAsync(profile, spi, [0x05], 1, token).ConfigureAwait(false))[0];
                if ((enabled & 3) != 2) throw new IOException("NOR WREN did not produce the expected idle WEL=1 state.");
                byte[] output = [.. Convert.FromHexString(write.Command), .. write.Registers.Select(index => Value(desired, index))];
                onWriteAttempt?.Invoke();
                await TransferAsync(profile, spi, output, 0, token).ConfigureAwait(false);
                Stopwatch timer = Stopwatch.StartNew();
                while (((await TransferAsync(profile, spi, [0x05], 1, token).ConfigureAwait(false))[0] & 1) != 0)
                {
                    if (timer.ElapsedMilliseconds >= p.WriteTimeoutMs) throw new TimeoutException("NOR status-register write remained busy past its configured timeout.");
                    await Task.Delay(1, token).ConfigureAwait(false);
                }
            }
            return;
        }
        if (p.VolatileWrite) await TransferAsync(profile, spi, [p.VolatileEnableOpcode], 0, token).ConfigureAwait(false);
        else
        {
            await TransferAsync(profile, spi, [p.WriteEnableOpcode], 0, token).ConfigureAwait(false);
            byte enabled = (await TransferAsync(profile, spi, [0x05], 1, token).ConfigureAwait(false))[0];
            if ((enabled & 0x03) != 0x02)
                throw new IOException("NOR WREN did not produce the expected idle WEL=1 state.");
        }
        if (p.RegisterCount == 2)
        {
            onWriteAttempt?.Invoke();
            await TransferAsync(profile, spi, [p.WriteOpcode, desired.Sr1, desired.Sr2], 0, token).ConfigureAwait(false);
            Stopwatch pollTimer = Stopwatch.StartNew();
            while (true)
            {
                byte status = (await TransferAsync(profile, spi, [0x05], 1, token).ConfigureAwait(false))[0];
                if ((status & 0x01) == 0) break;
                if (pollTimer.ElapsedMilliseconds >= p.WriteTimeoutMs) throw new TimeoutException("NOR status-register write remained busy past its configured timeout.");
                await Task.Delay(1, token).ConfigureAwait(false);
            }
        }
        else
        {
            onWriteAttempt?.Invoke();
            await TransferAsync(profile, spi, [p.WriteOpcode, desired.Sr1, desired.Sr2], 0, token).ConfigureAwait(false);
            await Task.Delay(1, token).ConfigureAwait(false);
        }
    }

    private static async Task CheckIdAsync(NorStatusProfile profile, IProgrammerSpiDebugger spi, CancellationToken token)
    {
        byte[] id = await TransferAsync(profile, spi, [0x9F], 3, token).ConfigureAwait(false);
        if (!profile.Chip.HasExactIdMatch(id)) throw new IOException("NOR status target ID does not match the selected chip.");
    }
    private static async Task<NorStatusSnapshot> ReadRegistersAsync(NorStatusProfile profile, IProgrammerSpiDebugger spi, CancellationToken token)
    {
        if (profile.Definition is { } definition)
        {
            byte[] values = new byte[3];
            foreach (ChipStatusRegisterDefinition register in definition.Registers)
                values[register.Index] = (await TransferAsync(profile, spi, Convert.FromHexString(register.ReadCommand),
                    register.ReadLength, token).ConfigureAwait(false))[register.ReadByteIndex];
            return new(values[0], values[1], values[2]);
        }
        var regs = profile.Registers;
        byte a = (await TransferAsync(profile, spi, [regs[0].ReadOpcode], 1, token).ConfigureAwait(false))[0];
        byte b = regs.Count > 1 ? (await TransferAsync(profile, spi, [regs[1].ReadOpcode], 1, token).ConfigureAwait(false))[0] : (byte)0;
        byte c = regs.Count > 2 ? (await TransferAsync(profile, spi, [regs[2].ReadOpcode], 1, token).ConfigureAwait(false))[0] : (byte)0;
        return new(a, b, c);
    }
    private static async Task<byte[]> TransferAsync(NorStatusProfile profile, IProgrammerSpiDebugger spi, byte[] output,
        int count, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!spi.CanDebugSpi) throw new InvalidOperationException("The active programmer does not expose SPI transfers.");
        var settings = new SpiDebugSettings(Clock: profile.ClockIndex, ReadOutputDefault: 0xFF);
        if (count == 0)
            return await spi.ExecuteSpiTransferAsync(SpiTransferKind.Write, output, 0, settings, token).ConfigureAwait(false);
        if (output.Length + (long)count > 4096)
            throw new ArgumentOutOfRangeException(nameof(count), "NOR status transaction exceeds the full-duplex transfer limit.");
        byte[] frame = new byte[output.Length + count];
        Array.Fill(frame, settings.ReadOutputDefault);
        output.CopyTo(frame, 0);
        byte[] response = await spi.ExecuteSpiTransferAsync(SpiTransferKind.FullDuplex, frame, frame.Length, settings, token)
            .ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (response is null || response.Length != frame.Length)
            throw new IOException($"NOR status transaction returned {response?.Length ?? 0} full-duplex bytes; expected {frame.Length}.");
        return response.AsSpan(output.Length, count).ToArray();
    }
}
