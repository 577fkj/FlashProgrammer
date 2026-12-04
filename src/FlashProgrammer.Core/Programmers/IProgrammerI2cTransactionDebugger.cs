namespace FlashProgrammer.Core.Programmers;

public enum I2cReadBoundary { RepeatedStart, StopStart }

public sealed record I2cTransactionResult(byte[] Data, uint AckCount, uint ExpectedAckCount)
{
    public bool Acknowledged => AckCount == ExpectedAckCount;
}

public interface IProgrammerI2cTransactionDebugger
{
    bool CanDebugI2cTransactions { get; }
    Task<I2cTransactionResult> ExecuteI2cTransactionAsync(byte address, byte[] output, int inputLength,
        I2cReadBoundary boundary = I2cReadBoundary.RepeatedStart, I2cSpeed speed = I2cSpeed.KHz100,
        CancellationToken token = default);
}

/// <summary>One RetACK call ends with STOP; a prefixed read inside that call uses repeated START.</summary>
public static class I2cTransaction
{
    public static void Validate(byte address, byte[] output, int inputLength, I2cReadBoundary boundary)
    {
        ArgumentNullException.ThrowIfNull(output);
        if (address > 0x7F) throw new ArgumentOutOfRangeException(nameof(address));
        if (!Enum.IsDefined(boundary)) throw new ArgumentOutOfRangeException(nameof(boundary));
        if (output.Length > 4095 || inputLength is < 0 or > 4096 || output.Length == 0 && inputLength == 0)
            throw new ArgumentOutOfRangeException(nameof(inputLength), "I2C requires 1..4096 bytes per stream, including the transmitted address.");
    }

    public static I2cTransactionResult Execute(byte address, byte[] output, int inputLength,
        I2cReadBoundary boundary, Func<byte[], int, (byte[] Data, uint AckCount)> transfer,
        CancellationToken token = default)
    {
        Validate(address, output, inputLength, boundary);
        ArgumentNullException.ThrowIfNull(transfer);
        token.ThrowIfCancellationRequested();
        byte[] write = new byte[output.Length + 1];
        write[0] = (byte)((address << 1) | (output.Length == 0 && inputLength > 0 ? 1 : 0));
        output.CopyTo(write, 1);
        uint expected = inputLength == 0 ? (uint)write.Length : output.Length == 0 ? 1u : (uint)write.Length + 1;
        uint ack;
        byte[] data;
        if (boundary == I2cReadBoundary.StopStart && output.Length > 0 && inputLength > 0)
        {
            (_, ack) = transfer(write, 0);
            token.ThrowIfCancellationRequested();
            if (ack != write.Length) return new I2cTransactionResult([], ack, expected);
            (data, uint readAck) = transfer([(byte)((address << 1) | 1)], inputLength);
            ack = checked(ack + readAck);
        }
        else (data, ack) = transfer(write, inputLength);
        token.ThrowIfCancellationRequested();
        if (ack != expected) return new I2cTransactionResult([], ack, expected);
        if (data.Length != inputLength) throw new IOException($"I2C returned {data.Length} of {inputLength} requested bytes.");
        return new I2cTransactionResult(data, ack, expected);
    }
}
