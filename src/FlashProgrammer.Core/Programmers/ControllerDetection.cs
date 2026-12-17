using System.Runtime.ExceptionServices;

namespace FlashProgrammer.Core.Programmers;

public static class ControllerDetection
{
    public static async Task<byte[]> DetectAvrIspAsync(Func<bool, CancellationToken, Task> reset,
        Func<byte[], CancellationToken, Task<byte[]>> transfer, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(reset); ArgumentNullException.ThrowIfNull(transfer);
        await reset(true, token).ConfigureAwait(false);
        await Task.Delay(2, token).ConfigureAwait(false);
        await reset(false, token).ConfigureAwait(false);
        await Task.Delay(30, token).ConfigureAwait(false);
        byte[] enabled = await transfer([0xAC, 0x53, 0, 0], token).ConfigureAwait(false);
        if (enabled.Length != 4 || enabled[2] != 0x53) throw new IOException("AVR programming-enable response is invalid.");
        await Task.Delay(2, token).ConfigureAwait(false);
        byte[] id = new byte[3];
        for (byte index = 0; index < 3; index++)
        {
            byte[] response = await transfer([0x30, 0, index, 0], token).ConfigureAwait(false);
            if (response.Length != 4) throw new IOException("AVR signature response is incomplete.");
            id[index] = response[3];
        }
        if (id[0] != 0x1E && !(id[0] == 0 && id[1] == 1)) throw new IOException("AVR signature is invalid.");
        token.ThrowIfCancellationRequested();
        return id;
    }

    public static async Task<byte[]> DetectKb90Async(IProgrammerSpiDebugger spi, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(spi);
        if (!spi.CanDebugSpi) throw new NotSupportedException("SPI transfers are unavailable.");
        token.ThrowIfCancellationRequested();
        await spi.ExecuteSpiTransferAsync(SpiTransferKind.Write, [0x40, 0, 0xFE, 0xAD, 8], 0, token: token).ConfigureAwait(false);
        byte[] id = new byte[2];
        for (byte index = 0; index < 2; index++)
        {
            byte[] frame = [0x30, 0, 0xFF, (byte)(0x1E + index), 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF];
            byte[] response = await spi.ExecuteSpiTransferAsync(SpiTransferKind.FullDuplex, frame, frame.Length, token: token).ConfigureAwait(false);
            if (response.Length != frame.Length) throw new IOException("KB90xx register response is incomplete.");
            int ready = Array.IndexOf(response, (byte)0x50, 4, response.Length - 5);
            if (ready < 0) throw new IOException("KB90xx register-ready marker was not received.");
            id[index] = response[ready + 1];
        }
        if (id[0] != 0x90) throw new IOException("KB90xx identification failed.");
        return id;
    }

    /// <summary>RESET, SCK, MOSI, MISO are the four supplied GPIO indices; N76E uses MOSI bidirectionally.</summary>
    public static Task<byte[]> DetectGpioAsync(bool avr, MicrowirePins pins, IProgrammerGpioTransaction bus,
        CancellationToken token = default, Func<N76IcpSession, CancellationToken, Task>? operation = null)
    {
        ArgumentNullException.ThrowIfNull(pins); ArgumentNullException.ThrowIfNull(bus); pins.Validate();
        if (!bus.CanTransactGpio) throw new NotSupportedException("Exclusive GPIO access is unavailable.");
        return bus.ExecuteGpioTransactionAsync(async (gpio, cancellation) =>
        {
            GpioState original = await gpio.ReadGpioAsync(cancellation).ConfigureAwait(false);
            var wire = new Wire(gpio, pins, avr);
            byte[] id = new byte[3];
            Exception? failure = null;
            try
            {
                await wire.ResetAsync(!avr, cancellation).ConfigureAwait(false);
                await Task.Delay(30, cancellation).ConfigureAwait(false);
                if (avr)
                {
                    id = await DetectAvrIspAsync(wire.ResetAsync, wire.TransferAsync, cancellation).ConfigureAwait(false);
                }
                else
                {
                    await wire.ResetAsync(false, cancellation).ConfigureAwait(false);
                    await Task.Delay(30, cancellation).ConfigureAwait(false);
                    await wire.SendIcpAsync([0x5A, 0xA5, 0x03], cancellation).ConfigureAwait(false);
                    byte[] registers = [0x0B, 0x0C, 0x4C];
                    for (int index = 0; index < registers.Length; index++)
                    {
                        await wire.SendIcpAsync([0, 0, registers[index]], cancellation).ConfigureAwait(false);
                        id[index] = await wire.ReadIcpAsync(cancellation).ConfigureAwait(false);
                    }
                    if (id[1] != 0x50) throw new IOException("N76E device ID is invalid.");
                    if (operation is not null)
                    {
                        bool active = true;
                        Task Send(byte[] data, CancellationToken t)
                        {
                            if (!active) throw new ObjectDisposedException(nameof(N76IcpSession));
                            return wire.SendIcpAsync(data, t);
                        }
                        Task<byte> Read(CancellationToken t)
                        {
                            if (!active) throw new ObjectDisposedException(nameof(N76IcpSession));
                            return wire.ReadIcpAsync(t);
                        }
                        async Task Restart(CancellationToken t)
                        {
                            if (!active) throw new ObjectDisposedException(nameof(N76IcpSession));
                            await wire.SendIcpAsync([0x0F, 0x78, 0xF0], t).ConfigureAwait(false);
                            await wire.ResetAsync(true, t).ConfigureAwait(false);
                            await Task.Delay(30, t).ConfigureAwait(false);
                            await wire.ResetAsync(false, t).ConfigureAwait(false);
                            await Task.Delay(30, t).ConfigureAwait(false);
                            await wire.SendIcpAsync([0x5A, 0xA5, 0x03], t).ConfigureAwait(false);
                        }
                        try { await operation(new(id, Send, Read, Restart), cancellation).ConfigureAwait(false); }
                        finally { active = false; }
                    }
                }
                cancellation.ThrowIfCancellationRequested();
            }
            catch (Exception error) { failure = error; }
            try
            {
                if (!avr) await wire.SendIcpAsync([0x0F, 0x78, 0xF0], CancellationToken.None).ConfigureAwait(false);
                await wire.ResetAsync(true, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception error) { failure = failure is null ? error : new AggregateException(failure, error); }
            byte selected = avr ? pins.SelectedMask : (byte)(pins.SelectedMask & ~(1 << pins.DataOut));
            try
            {
                await gpio.SetGpioAsync(selected, (byte)(original.DirectionMask & selected),
                    (byte)(original.DataMask & selected), CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception error) { failure = failure is null ? error : new AggregateException(failure, error); }
            if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
            return id;
        }, token);
    }

    private sealed class Wire(IProgrammerGpioDebugger gpio, MicrowirePins pins, bool avr)
    {
        private bool reset;
        private async Task Level(bool clock, bool data, bool input, CancellationToken token)
        {
            byte outputs = (byte)((1 << pins.ChipSelect) | (1 << pins.Clock) | (input ? 0 : 1 << pins.DataIn));
            byte enabled = avr ? pins.SelectedMask : (byte)(pins.SelectedMask & ~(1 << pins.DataOut));
            byte levels = (byte)((reset ? 1 << pins.ChipSelect : 0) | (clock ? 1 << pins.Clock : 0) | (data ? 1 << pins.DataIn : 0));
            await gpio.SetGpioAsync(enabled, outputs, levels, token).ConfigureAwait(false);
            await Task.Delay(1, token).ConfigureAwait(false);
        }
        public Task ResetAsync(bool high, CancellationToken token) { reset = high; return Level(false, false, false, token); }
        public async Task<byte[]> TransferAsync(byte[] output, CancellationToken token)
        {
            byte[] response = new byte[output.Length];
            for (int index = 0; index < output.Length; index++)
                for (int bit = 7; bit >= 0; bit--)
                {
                    bool data = (output[index] & (1 << bit)) != 0;
                    await Level(false, data, false, token).ConfigureAwait(false);
                    await Level(true, data, false, token).ConfigureAwait(false);
                    GpioState state = await gpio.ReadGpioAsync(token).ConfigureAwait(false);
                    response[index] = (byte)((response[index] << 1) | ((state.DataMask >> pins.DataOut) & 1));
                    await Level(false, data, false, token).ConfigureAwait(false);
                }
            return response;
        }
        public async Task SendIcpAsync(byte[] output, CancellationToken token)
        {
            foreach (byte value in output)
            {
                for (int bit = 7; bit >= 0; bit--)
                {
                    bool data = (value & (1 << bit)) != 0;
                    await Level(false, data, false, token).ConfigureAwait(false);
                    await Level(true, data, false, token).ConfigureAwait(false);
                    await Level(false, data, false, token).ConfigureAwait(false);
                }
            }
        }
        public async Task<byte> ReadIcpAsync(CancellationToken token)
        {
            byte value = 0;
            await Level(false, false, true, token).ConfigureAwait(false);
            for (int bit = 0; bit < 8; bit++)
            {
                await Level(true, false, true, token).ConfigureAwait(false);
                GpioState state = await gpio.ReadGpioAsync(token).ConfigureAwait(false);
                value = (byte)((value << 1) | ((state.DataMask >> pins.DataIn) & 1));
                await Level(false, false, true, token).ConfigureAwait(false);
            }
            return value;
        }
    }
}
