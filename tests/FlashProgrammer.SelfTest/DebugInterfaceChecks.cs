using FlashProgrammer.Core.Programmers;

namespace FlashProgrammer.SelfTest;

internal static class DebugInterfaceChecks
{
    public static async Task RunAsync()
    {
        var fake = new FakeDebugger();
        Check(fake.CanDebugSpi && fake.CanDebugI2c && fake.CanProbeI2cAddress && fake.CanDebugGpio,
            "fake exposes each debugger interface");

        byte[] tx = [0x9F, 0xFF];
        byte[] rx = await fake.ExecuteSpiTransferAsync(SpiTransferKind.FullDuplex, tx, tx.Length);
        Check(rx.SequenceEqual(new byte[] { 0xEF, 0x40 }) && fake.LastSpi?.Output.SequenceEqual(tx) == true,
            "SPI debugger contract carries full-duplex bytes");

        byte[] addresses = await fake.ScanI2cAsync();
        await fake.WriteI2cAsync(0x50, [0x10, 0xAA]);
        byte[] register = [0x10];
        byte[] value = await fake.ReadI2cAsync(0x50, register, 1);
        Check(addresses.SequenceEqual(new byte[] { 0x50 }) && value.SequenceEqual(new byte[] { 0xAA }) &&
            fake.LastI2cWrite is { Address: 0x50, Payload.Length: 2 } &&
            fake.LastI2cRead is { Address: 0x50, Length: 1 } read && read.RegisterAddress.SequenceEqual(register),
            "I2C scan/register read-write contracts can be faked");
        bool ready = await fake.ProbeI2cAddressAsync(0x50);
        bool missing = await fake.ProbeI2cAddressAsync(0x51);
        Check(ready && !missing && fake.LastI2cProbe is { Address: 0x51, Speed: I2cSpeed.KHz100 },
            "I2C address readiness probe can be faked");

        GpioState gpio = await fake.ReadGpioAsync();
        await fake.SetGpioAsync(0x03, 0x01, 0x01);
        Check(gpio == new GpioState(0x03, 0x01) && fake.LastGpioSet == (0x03, 0x01, 0x01),
            "GPIO state and masked set contracts can be faked");
        Console.WriteLine("Bus debugger interfaces passed native-less fake checks.");
    }

    private sealed class FakeDebugger : IProgrammerSpiDebugger, IProgrammerI2cDebugger,
        IProgrammerI2cAddressProbe, IProgrammerGpioDebugger
    {
        public bool CanDebugSpi => true;
        public bool CanDebugI2c => true;
        public bool CanProbeI2cAddress => true;
        public bool CanDebugGpio => true;
        public (SpiTransferKind Kind, byte[] Output, int InputLength, SpiDebugSettings? Settings)? LastSpi { get; private set; }
        public (byte Address, byte[] Payload)? LastI2cWrite { get; private set; }
        public (byte Address, byte[] RegisterAddress, int Length)? LastI2cRead { get; private set; }
        public (byte Address, I2cSpeed Speed)? LastI2cProbe { get; private set; }
        public (byte EnableMask, byte OutputMask, byte DataMask)? LastGpioSet { get; private set; }

        public Task<byte[]> ExecuteSpiTransferAsync(SpiTransferKind kind, byte[] output, int inputLength,
            SpiDebugSettings? settings = null, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            LastSpi = (kind, output.ToArray(), inputLength, settings);
            return Task.FromResult(new byte[] { 0xEF, 0x40 });
        }

        public Task<byte[]> ScanI2cAsync(I2cSpeed speed = I2cSpeed.KHz100, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            return Task.FromResult(new byte[] { 0x50 });
        }

        public Task WriteI2cAsync(byte address, byte[] payload, I2cSpeed speed = I2cSpeed.KHz100,
            CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            LastI2cWrite = (address, payload.ToArray());
            return Task.CompletedTask;
        }

        public Task<byte[]> ReadI2cAsync(byte address, byte[] registerAddress, int length,
            I2cSpeed speed = I2cSpeed.KHz100, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            LastI2cRead = (address, registerAddress.ToArray(), length);
            return Task.FromResult(new byte[] { 0xAA });
        }

        public Task<bool> ProbeI2cAddressAsync(byte address, I2cSpeed speed = I2cSpeed.KHz100,
            CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            LastI2cProbe = (address, speed);
            return Task.FromResult(address == 0x50);
        }

        public Task<GpioState> ReadGpioAsync(CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            return Task.FromResult(new GpioState(0x03, 0x01));
        }

        public Task SetGpioAsync(byte enableMask, byte outputMask, byte dataMask, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            LastGpioSet = (enableMask, outputMask, dataMask);
            return Task.CompletedTask;
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Bus debugger self-test failed: " + message);
    }
}
