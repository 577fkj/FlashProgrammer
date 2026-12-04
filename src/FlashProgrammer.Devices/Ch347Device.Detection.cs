using System.Runtime.ExceptionServices;
using FlashProgrammer.Core.Programmers;

namespace FlashProgrammer.Devices;

public sealed partial class Ch347Device
{
    public Task<byte[]> DetectAvrAsync(Guid sessionId, CancellationToken token = default)
        => ExecuteAvrAsync(sessionId, 7, (session, _) => Task.FromResult(session.Signature), token);

    public Task<T> ExecuteAvrAsync<T>(Guid sessionId, byte clock,
        Func<AvrIspSession, CancellationToken, Task<T>> operation, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(operation);
        if (clock > 7) throw new ArgumentOutOfRangeException(nameof(clock));
        return SerializedAsync(() =>
        {
            OpenLease lease = ValidateActiveSession(sessionId, DeviceFunctions.Spi, token);
            DeviceDescriptor target = lease.Session!.Device;
            if (!HasSpiTransferExports(Volatile.Read(ref _connectionLibraryDiagnostics), target.ChipType, SpiTransferKind.FullDuplex))
                throw new EntryPointNotFoundException("The loaded CH347 DLL lacks AVR ISP SPI exports.");
            T result = default!;
            bool active = true;
            Exception? failure = null;
            SpiConfiguration.Invalidate();
            try
            {
                SpiConfig config = BuildSpiDebugConfig(new SpiDebugSettings(Clock: clock));
                config.ChipSelect = 0;
                config.AutoDeactivateCs = 0;
                if (target.ChipType == 2 && !Ch347Native.SpiSetDataBits(target.Index, 0))
                    throw NativeFailure("CH347SPI_SetDataBits(8-bit)", target.Index);
                if (!Ch347Native.SpiInit(target.Index, in config)) throw NativeFailure("CH347SPI_Init(AVR)", target.Index);
                Task<byte[]> Transfer(byte[] frame, CancellationToken cancellation)
                {
                    if (!active) throw new ObjectDisposedException(nameof(AvrIspSession));
                    if (frame is null || frame.Length != 4) throw new ArgumentException("An AVR ISP frame must contain four bytes.", nameof(frame));
                    cancellation.ThrowIfCancellationRequested();
                    byte[] response = (byte[])frame.Clone();
                    if (!Ch347Native.SpiWriteRead(target.Index, 0, (uint)response.Length, response))
                        throw NativeFailure("CH347SPI_WriteRead(AVR)", target.Index);
                    return Task.FromResult(response);
                }
                byte[] id = ControllerDetection.DetectAvrIspAsync((high, cancellation) =>
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (!Ch347Native.SpiSetChipSelect(target.Index, 1, high ? (ushort)1 : (ushort)0, 0, 0, 0))
                        throw NativeFailure("CH347SPI_SetChipSelect(AVR RESET)", target.Index);
                    return Task.CompletedTask;
                }, Transfer, token).GetAwaiter().GetResult();
                result = operation(new(id, Transfer), token).GetAwaiter().GetResult();
            }
            catch (Exception error) { failure = error; }
            active = false;
            try
            {
                if (!Ch347Native.SpiSetChipSelect(target.Index, 1, 1, 0, 0, 0))
                    throw NativeFailure("CH347SPI_SetChipSelect(AVR RESET release)", target.Index);
            }
            catch (Exception cleanup)
            {
                lease.BusQuarantined = true;
                failure = failure is null ? cleanup : new AggregateException(failure, cleanup);
            }
            finally { active = false; SpiConfiguration.Invalidate(); }
            if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
            return result;
        }, token);
    }
}
