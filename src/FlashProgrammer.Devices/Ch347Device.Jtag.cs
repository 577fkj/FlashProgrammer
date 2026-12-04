using FlashProgrammer.Core.Programmers;

namespace FlashProgrammer.Devices;

public sealed partial class Ch347Device
{
    public bool CanDebugJtag => CanUseBus(DeviceFunctions.Jtag, HasJtagDebugExports);

    public JtagTapState? JtagState
    {
        get
        {
            if (!NativeGate.Wait(0)) return null;
            try
            {
                return Connection is { } session && Leases.TryGetValue(session.Device.Index, out OpenLease? lease) &&
                    ReferenceEquals(lease.Owner, this) && ReferenceEquals(lease.Session, session) && !lease.CloseFailed && !lease.JtagQuarantined
                    ? lease.JtagController?.State : null;
            }
            finally { NativeGate.Release(); }
        }
    }

    public Task<byte> ConfigureJtagAsync(Guid sessionId, byte clock = 0, CancellationToken token = default)
    {
        _ = JtagTapController.ClockHertz(clock);
        return SerializedAsync(() =>
        {
            OpenLease lease = ValidateJtagSession(sessionId, token);
            uint index = lease.Session!.Device.Index;
            var controller = new JtagTapController(new NativeJtagTransport(index));
            // INIT updates DLL-global JTAG packet configuration, even when another index was configured.
            foreach (OpenLease other in Leases.Values) other.JtagController = null;
            lease.JtagController = controller;
            try
            {
                return ExecuteJtagWithCleanup(lease, () =>
                {
                    if (!Ch347Native.JtagInit(index, clock)) throw NativeFailure("CH347Jtag_INIT", index);
                    token.ThrowIfCancellationRequested();
                    if (!Ch347Native.JtagGetConfig(index, out byte configured)) throw NativeFailure("CH347Jtag_GetCfg", index);
                    if (configured != clock) throw new IOException($"JTAG clock readback {configured} differs from requested {clock}.");
                    controller.Reset(token: token);
                    controller.MoveTo(JtagTapState.RunTestIdle, token);
                    return configured;
                });
            }
            catch { lease.JtagController = null; throw; }
        }, token);
    }

    public Task ResetJtagAsync(Guid sessionId, bool pulseTrst = false, CancellationToken token = default)
        => RunJtagAsync(sessionId, controller => { controller.Reset(pulseTrst, token); return 0; }, token,
            requireTrst: pulseTrst);

    public Task MoveJtagStateAsync(Guid sessionId, JtagTapState state, CancellationToken token = default)
    {
        JtagTapController.ValidateState(state);
        return RunJtagAsync(sessionId, controller => { controller.MoveTo(state, token); return 0; }, token);
    }

    public Task<JtagChainDevice[]> ScanJtagChainAsync(Guid sessionId, int maximumDevices = 16,
        CancellationToken token = default)
    {
        if (maximumDevices is < 1 or > JtagTapController.MaximumChainDevices)
            throw new ArgumentOutOfRangeException(nameof(maximumDevices));
        return RunJtagAsync(sessionId, controller => controller.ScanChain(maximumDevices, token), token);
    }

    public Task<byte[]> ShiftJtagAsync(Guid sessionId, JtagRegister register, byte[] output, int bitLength,
        JtagTapState endState = JtagTapState.RunTestIdle, CancellationToken token = default)
    {
        JtagTapController.ValidateShift(register, output, bitLength, endState);
        byte[] snapshot = (byte[])output.Clone();
        return RunJtagAsync(sessionId, controller => controller.Shift(register, snapshot, bitLength, endState, token), token);
    }

    public Task RunJtagIdleAsync(Guid sessionId, int cycles, CancellationToken token = default)
    {
        if (cycles is < 1 or > JtagTapController.MaximumShiftBits) throw new ArgumentOutOfRangeException(nameof(cycles));
        return RunJtagAsync(sessionId, controller => { controller.RunIdle(cycles, token); return 0; }, token);
    }

    private Task<T> RunJtagAsync<T>(Guid sessionId, Func<JtagTapController, T> operation, CancellationToken token,
        bool requireTrst = false)
        => SerializedAsync(() =>
        {
            OpenLease lease = ValidateJtagSession(sessionId, token);
            if (requireTrst && !HasExport(Volatile.Read(ref _connectionLibraryDiagnostics), "CH347Jtag_ResetTrst"))
                throw new EntryPointNotFoundException("The loaded CH347 DLL lacks CH347Jtag_ResetTrst.");
            JtagTapController controller = lease.JtagController
                ?? throw new InvalidOperationException("Configure JTAG before using the TAP; another bus operation invalidates its configuration.");
            return ExecuteJtagWithCleanup(lease, () => operation(controller), requireTrst);
        }, token);

    private OpenLease ValidateJtagSession(Guid sessionId, CancellationToken token)
    {
        OpenLease lease = ValidateActiveSession(sessionId, DeviceFunctions.Jtag, token);
        if (lease.JtagQuarantined) throw new IOException("JTAG cleanup failed; disconnect before another operation.");
        if (!HasJtagDebugExports(Volatile.Read(ref _connectionLibraryDiagnostics), lease.Session!.Device.ChipType))
            throw new EntryPointNotFoundException("The loaded CH347 DLL lacks JTAG initialization, configuration, TMS or bit-shift exports.");
        return lease;
    }

    private static T ExecuteJtagWithCleanup<T>(OpenLease lease, Func<T> operation, bool releaseTrst = false)
    {
        try { return operation(); }
        catch (Exception error)
        {
            try
            {
                if (releaseTrst && !Ch347Native.JtagResetTrst(lease.Session!.Device.Index, true))
                    throw NativeFailure("CH347Jtag_ResetTrst(high)", lease.Session.Device.Index);
                lease.JtagController!.Reset();
                lease.JtagController.MoveTo(JtagTapState.RunTestIdle);
            }
            catch (Exception cleanupError)
            {
                lease.JtagQuarantined = true;
                lease.JtagController = null;
                throw new AggregateException("JTAG operation and TAP cleanup failed; disconnect before another operation.", error, cleanupError);
            }
            throw;
        }
    }

    private static bool HasJtagDebugExports(Ch347LibraryDiagnostics? diagnostics, byte chipType)
        => HasExport(diagnostics, "CH347Jtag_INIT") && HasExport(diagnostics, "CH347Jtag_GetCfg") &&
            HasExport(diagnostics, "CH347Jtag_TmsChange") && HasExport(diagnostics, "CH347Jtag_IoScanT");

    private sealed class NativeJtagTransport(uint index) : IJtagTapTransport
    {
        public void ClockTms(byte[] packedBits, int bitLength)
        {
            if (!Ch347Native.JtagTmsChange(index, packedBits, (uint)bitLength, 0))
                throw NativeFailure("CH347Jtag_TmsChange", index);
        }

        public void Shift(byte[] packedData, int bitLength)
        {
            if (!Ch347Native.JtagIoScan(index, packedData, (uint)bitLength, true, true))
                throw NativeFailure("CH347Jtag_IoScanT", index);
        }

        public void SetTrst(bool high)
        {
            if (!Ch347Native.JtagResetTrst(index, high)) throw NativeFailure("CH347Jtag_ResetTrst", index);
        }
    }
}
