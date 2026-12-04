using FlashProgrammer.Core.Programmers;

namespace FlashProgrammer.Devices;

public sealed partial class Ch347Device
{
    public Task<I2cTransactionResult> ExecuteI2cTransactionAsync(Guid sessionId, byte address, byte[] output, int inputLength,
        I2cReadBoundary boundary = I2cReadBoundary.RepeatedStart, I2cSpeed speed = I2cSpeed.KHz100,
        CancellationToken token = default)
    {
        I2cTransaction.Validate(address, output, inputLength, boundary);
        ValidateI2cSpeed(speed);
        byte[] snapshot = (byte[])output.Clone();
        return SerializedAsync(() =>
        {
            OpenLease lease = ValidateActiveSession(sessionId, DeviceFunctions.I2c, token);
            uint index = lease.Session!.Device.Index;
            if (!HasI2cTransferExports(Volatile.Read(ref _connectionLibraryDiagnostics)))
                throw new EntryPointNotFoundException("The loaded CH347 DLL lacks I2C setup or ACK-counting stream exports.");
            if (!Ch347Native.I2cSet(index, (uint)speed)) throw NativeFailure("CH347I2C_Set", index);
            return I2cTransaction.Execute(address, snapshot, inputLength, boundary, (write, readLength) =>
            {
                token.ThrowIfCancellationRequested();
                byte[] read = new byte[readLength];
                if (!Ch347Native.StreamI2cRetAck(index, (uint)write.Length, write, (uint)readLength,
                    readLength == 0 ? null : read, out uint ack))
                    throw NativeFailure("CH347StreamI2C_RetACK(transaction)", index);
                return (read, ack);
            }, token);
        }, token);
    }
}
