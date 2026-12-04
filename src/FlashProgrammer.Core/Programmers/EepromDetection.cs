using System.Runtime.ExceptionServices;

namespace FlashProgrammer.Core.Programmers;

public sealed record EepromGeometry(long? CapacityBytes, long MinimumCapacityBytes, int? PageBytes, bool PageSizeIsLowerBound);

/// <summary>Caller supplies the selected address protocol and holds exclusive access throughout restoration.</summary>
public static class EepromDetection
{
    public static Task<EepromGeometry> DetectI2cActiveAsync(I2cEepromProgramProfile profile, byte pins,
        IProgrammerI2cDebugger bus, IProgrammerI2cAddressProbe probe,
        Func<byte[], CancellationToken, Task> saveBackup, bool confirmed, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(profile); ArgumentNullException.ThrowIfNull(bus); ArgumentNullException.ThrowIfNull(probe);
        if (!bus.CanDebugI2c || !probe.CanProbeI2cAddress) throw new NotSupportedException("I2C transfers and ACK polling are required.");
        _ = profile.GetDeviceAddress(0, pins);
        async Task Ready(byte address, CancellationToken cancellation)
        {
            var timer = System.Diagnostics.Stopwatch.StartNew();
            while (!await probe.ProbeI2cAddressAsync(address, profile.Speed, cancellation).ConfigureAwait(false))
            {
                if (timer.ElapsedMilliseconds >= profile.WriteCycleTimeoutMs) throw new TimeoutException("EEPROM detection write ACK timeout.");
                await Task.Delay(1, cancellation).ConfigureAwait(false);
            }
        }
        return DetectActiveAsync(profile.CapacityBytes, 1, (int)Math.Min(256, profile.PageBytes),
            (address, count, cancellation) => bus.ReadI2cAsync(profile.GetDeviceAddress(address, pins),
                profile.BuildWordAddress(address), count, profile.Speed, cancellation),
            async (address, data, cancellation) =>
            {
                byte deviceAddress = profile.GetDeviceAddress(address, pins);
                byte[] prefix = profile.BuildWordAddress(address);
                await Ready(deviceAddress, cancellation).ConfigureAwait(false);
                await bus.WriteI2cAsync(deviceAddress, [.. prefix, .. data], profile.Speed, cancellation).ConfigureAwait(false);
                await Ready(deviceAddress, cancellation).ConfigureAwait(false);
            }, saveBackup, confirmed, token);
    }

    public static Task<EepromGeometry> DetectSpiActiveAsync(SpiEepromProfile profile, IProgrammerSpiDebugger spi,
        Func<byte[], CancellationToken, Task> saveBackup, bool confirmed, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(profile); ArgumentNullException.ThrowIfNull(spi);
        if (!profile.CanWrite || !spi.CanDebugSpi) throw new NotSupportedException("An enabled SPI EEPROM programming profile is required.");
        var settings = new SpiDebugSettings(Clock: profile.ClockIndex);
        async Task<byte[]> Send(byte[] output, int count, CancellationToken cancellation)
        {
            byte[] data = await spi.ExecuteSpiTransferAsync(count == 0 ? SpiTransferKind.Write : SpiTransferKind.CommandRead,
                output, count, settings, cancellation).ConfigureAwait(false);
            if (data.Length != count) throw new IOException("SPI EEPROM detection response is incomplete.");
            return data;
        }
        async Task<byte> Ready(CancellationToken cancellation)
        {
            var timer = System.Diagnostics.Stopwatch.StartNew();
            while (true)
            {
                byte status = (await Send([5], 1, cancellation).ConfigureAwait(false))[0];
                if ((status & 1) == 0) return status;
                if (timer.ElapsedMilliseconds >= profile.Protocol.WriteTimeoutMs) throw new TimeoutException("SPI EEPROM detection write timeout.");
                await Task.Delay(1, cancellation).ConfigureAwait(false);
            }
        }
        return DetectActiveAsync(profile.CapacityBytes, 1, profile.PageBytes,
            async (address, count, cancellation) =>
            {
                await Ready(cancellation).ConfigureAwait(false);
                return await Send([3, (byte)(address >> 8), (byte)address], count, cancellation).ConfigureAwait(false);
            }, async (address, data, cancellation) =>
            {
                if ((await Ready(cancellation).ConfigureAwait(false) & 0x8C) != 0) throw new IOException("SPI EEPROM protection is enabled.");
                try
                {
                    await Send([6], 0, cancellation).ConfigureAwait(false);
                    if (((await Send([5], 1, cancellation).ConfigureAwait(false))[0] & 2) == 0) throw new IOException("SPI EEPROM WEL was not set.");
                    await Send([2, (byte)(address >> 8), (byte)address, .. data], 0, cancellation).ConfigureAwait(false);
                    await Ready(cancellation).ConfigureAwait(false);
                }
                finally
                {
                    await Ready(CancellationToken.None).ConfigureAwait(false);
                    await Send([4], 0, CancellationToken.None).ConfigureAwait(false);
                }
            }, saveBackup, confirmed, token);
    }

    public static async Task<byte[]> DetectI2cAsync(IProgrammerI2cAddressProbe bus, CancellationToken token = default,
        I2cSpeed speed = I2cSpeed.KHz100)
    {
        ArgumentNullException.ThrowIfNull(bus);
        if (!bus.CanProbeI2cAddress) throw new NotSupportedException("I2C address acknowledgement is unavailable.");
        var addresses = new List<byte>();
        for (byte address = 0x50; address <= 0x57; address++)
        {
            token.ThrowIfCancellationRequested();
            if (await bus.ProbeI2cAddressAsync(address, speed, token).ConfigureAwait(false)) addresses.Add(address);
        }
        return addresses.ToArray();
    }

    public static async Task<byte> DetectSpiAsync(IProgrammerSpiDebugger spi, CancellationToken token = default, byte clock = 7)
    {
        ArgumentNullException.ThrowIfNull(spi);
        if (!spi.CanDebugSpi) throw new NotSupportedException("SPI transfers are unavailable.");
        var settings = new SpiDebugSettings(Clock: clock);
        async Task<byte> Status(CancellationToken cancellation)
        {
            byte[] data = await spi.ExecuteSpiTransferAsync(SpiTransferKind.CommandRead, [5], 1, settings, cancellation).ConfigureAwait(false);
            if (data.Length != 1) throw new IOException("SPI status response is incomplete.");
            return data[0];
        }
        byte original = await Status(token).ConfigureAwait(false);
        if ((original & 1) != 0 || original == 0xFF) throw new IOException("SPI EEPROM is busy or did not respond.");
        Exception? failure = null;
        try
        {
            await spi.ExecuteSpiTransferAsync(SpiTransferKind.Write, [6], 0, settings, token).ConfigureAwait(false);
            if (await Status(token).ConfigureAwait(false) != (byte)(original | 2)) throw new IOException("SPI WEL did not become set.");
            await spi.ExecuteSpiTransferAsync(SpiTransferKind.Write, [4], 0, settings, token).ConfigureAwait(false);
            if (await Status(token).ConfigureAwait(false) != (byte)(original & ~2)) throw new IOException("SPI WEL did not become clear.");
        }
        catch (Exception error) { failure = error; }
        try
        {
            await spi.ExecuteSpiTransferAsync(SpiTransferKind.Write, [(byte)((original & 2) != 0 ? 6 : 4)], 0,
                settings, CancellationToken.None).ConfigureAwait(false);
            if (await Status(CancellationToken.None).ConfigureAwait(false) != original) throw new IOException("SPI write-enable latch restoration failed.");
        }
        catch (Exception error) { failure = failure is null ? error : new AggregateException(failure, error); }
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
        return original;
    }

    /// <summary>Writes two markers and a page pattern; restores and verifies the saved prefix even after cancellation.</summary>
    public static async Task<EepromGeometry> DetectActiveAsync(long maximumCapacity, int unitBytes, int maximumPageBytes,
        Func<long, int, CancellationToken, Task<byte[]>> read,
        Func<long, byte[], CancellationToken, Task> writePage,
        Func<byte[], CancellationToken, Task> saveBackup, bool confirmed, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(read); ArgumentNullException.ThrowIfNull(writePage); ArgumentNullException.ThrowIfNull(saveBackup);
        if (!confirmed) throw new InvalidOperationException("Active EEPROM detection requires explicit temporary-write confirmation.");
        if (unitBytes is not (1 or 2) || maximumCapacity < 2 * unitBytes || maximumCapacity > 1L << 24 || (maximumCapacity & (maximumCapacity - 1)) != 0 ||
            maximumPageBytes < unitBytes || maximumPageBytes > 256 || maximumPageBytes > maximumCapacity ||
            (maximumPageBytes & (maximumPageBytes - 1)) != 0)
            throw new ArgumentOutOfRangeException(nameof(maximumCapacity));
        token.ThrowIfCancellationRequested();
        byte[] original = await Read(0, maximumPageBytes, token).ConfigureAwait(false);
        await saveBackup((byte[])original.Clone(), token).ConfigureAwait(false);
        long? capacity = null;
        long minimum = 2 * unitBytes;
        int? page = null;
        Exception? failure = null;
        bool changed = false;
        try
        {
            var aliases = new HashSet<long>();
            foreach (byte mask in new byte[] { 0x55, 0xAA })
            {
                byte[] marker = original.Take(unitBytes).Select(value => (byte)(value ^ mask)).ToArray();
                token.ThrowIfCancellationRequested();
                changed = true;
                await writePage(0, marker, token).ConfigureAwait(false);
                if (!(await Read(0, unitBytes, token).ConfigureAwait(false)).AsSpan().SequenceEqual(marker))
                    throw new IOException("EEPROM marker verification failed; check write protection and the selected address protocol.");
                for (long address = unitBytes; address < maximumCapacity; address *= 2)
                {
                    bool matches = (await Read(address, unitBytes, token).ConfigureAwait(false)).AsSpan().SequenceEqual(marker);
                    if (mask == 0x55 && matches) aliases.Add(address);
                    if (mask == 0xAA && aliases.Contains(address) && matches) { capacity = address; break; }
                    if (mask == 0xAA) minimum = address * 2;
                }
            }
            int patternLength = (int)Math.Min(maximumPageBytes, capacity ?? maximumCapacity);
            byte[] pattern = Enumerable.Range(0, patternLength).Select(index => (byte)index).ToArray();
            await writePage(0, pattern, token).ConfigureAwait(false);
            byte[] actual = await Read(0, patternLength, token).ConfigureAwait(false);
            for (int size = unitBytes; size <= patternLength; size *= 2)
            {
                if (actual.AsSpan(0, size).SequenceEqual(pattern.AsSpan(patternLength - size, size))) { page = size; break; }
            }
            if (page is null) throw new IOException("EEPROM page wrap did not match a supported power-of-two geometry.");
        }
        catch (Exception error) { failure = error; }
        if (changed)
        {
            try
            {
                for (int address = 0; address < original.Length; address += unitBytes)
                    await writePage(address, original.AsSpan(address, unitBytes).ToArray(), CancellationToken.None).ConfigureAwait(false);
                if (!(await Read(0, original.Length, CancellationToken.None).ConfigureAwait(false)).AsSpan().SequenceEqual(original))
                    throw new IOException("EEPROM prefix restoration verification failed; retain the saved backup.");
            }
            catch (Exception error) { failure = failure is null ? error : new AggregateException(failure, error); }
        }
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
        token.ThrowIfCancellationRequested();
        return new(capacity, capacity ?? minimum, page, page == Math.Min(maximumPageBytes, capacity ?? maximumCapacity));

        async Task<byte[]> Read(long address, int length, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            byte[] data = await read(address, length, cancellation).ConfigureAwait(false);
            if (data.Length != length) throw new IOException("EEPROM detection read returned an incomplete response.");
            return data;
        }
    }
}
