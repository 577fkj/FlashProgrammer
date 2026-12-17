using System.IO;
using System.Windows;
using FlashProgrammer.Core.Documents;
using FlashProgrammer.Chips;
using FlashProgrammer.Core.Programmers;

namespace FlashProgrammer.App;

public partial class MainWindow
{
    private string SelectedEepromBus => BusList.SelectedItem as string == "I2C SPD" ? "I2C SPD" : "I2C EEPROM";

    private async Task<byte> ResolveEepromAddressPinsAsync(I2cEepromReadProfile profile, Guid session, CancellationToken token)
    {
        var probe = RequireActiveDebugger<IProgrammerI2cAddressProbe>(session);
        if (profile.ControlByteAddressBits != 0)
        {
            byte address = profile.GetDeviceAddress(0, 0);
            if (!await probe.ProbeI2cAddressAsync(address, profile.Speed, token))
                throw new IOException($"I2C 地址 0x{address << 1:X2} 未响应。");
            return 0;
        }
        if (SelectedI2cAddress() is byte address7Bit)
        {
            byte pins = profile.GetAddressPins(address7Bit);
            if (!await probe.ProbeI2cAddressAsync(address7Bit, profile.Speed, token)) throw new IOException($"I2C 地址 0x{address7Bit << 1:X2} 未响应。");
            return pins;
        }
        byte[] addresses = _detectedI2c is { } detected && detected.Session == session ? detected.Addresses : [];
        foreach (byte address in addresses)
            if (TryPins(address, out byte pins) && await probe.ProbeI2cAddressAsync(address, profile.Speed, token)) return pins;
        addresses = await EepromDetection.DetectI2cAsync(probe, token, profile.Speed);
        _detectedI2c = (session, addresses);
        foreach (byte address in addresses)
            if (TryPins(address, out byte pins)) return pins;
        throw new IOException("I2C EEPROM 配置范围内未收到响应。");

        bool TryPins(byte address, out byte pins)
        {
            try { pins = profile.GetAddressPins(address); return true; }
            catch (ArgumentOutOfRangeException) { pins = 0; return false; }
        }
    }

    private async Task<(I2cEepromReadProfile Profile, byte Pins, long Address, long Length)> CreateEepromReadRequestAsync(Guid session, CancellationToken token)
    {
        if (_catalog is not { } catalog || ChipList.SelectedItem is not ChipEntry chip)
            throw new InvalidOperationException("请选择 EEPROM 芯片配置。");
        I2cEepromReadProfile profile = I2cEepromReadProfile.FromCatalog(catalog, chip, _i2cFrequency.Hertz, I2cByteReadWrite.IsChecked == true, SelectedI2cAddress());
        if (SelectedChipCapacityBytes(chip) != profile.CapacityBytes)
            throw new InvalidOperationException("编辑的容量与 EEPROM 读取配置不一致。");
        byte pins = await ResolveEepromAddressPinsAsync(profile, session, token);
        long address = 0, length = profile.CapacityBytes;
        _ = profile.GetDeviceAddress(address, pins);
        return (profile, pins, address, length);
    }

    private async void ReadEeprom_Click(object sender, RoutedEventArgs e)
    {
        string busName = SelectedEepromBus;
        if (!CanStartProgrammerOperation(busName, requireChip: false)) return;
        if (busName == "I2C EEPROM" && ChipList.SelectedItem is not ChipEntry { I2cEepromProtocol: not null })
            ApplyDetection("I2C EEPROM");
        if (!CanStartProgrammerOperation(busName)) return;
        ProgrammerConnection session = _programmers.Current!;
        try
        {
            await ExecuteAsync("I2C EEPROM 读取中…", async token =>
            {
                var request = await CreateEepromReadRequestAsync(session.SessionId, token);
                IProgrammerI2cDebugger bus = RequireActiveDebugger<IProgrammerI2cDebugger>(session.SessionId);
                await ReadIntoNewDocumentAsync(session.SessionId, request.Length, destination =>
                    I2cEepromReader.ReadAsync(request.Profile, request.Pins, request.Address, request.Length,
                        destination, bus, CreateNorProgress(request.Length, "EEPROM 读取", token), token), token);
                Log($"I2C EEPROM 读取完成：地址引脚 {request.Pins:X}，范围 0x{request.Address:X}–0x{request.Address + request.Length - 1:X}，{request.Length:N0} 字节；未保存。");
            });
        }
        catch (Exception error)
        {
            Log("EEPROM 读取计划未执行：" + error.Message);
            ShowOperationMessage(error.Message, "检查 EEPROM 读取范围", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void EepromCheck_Click(object sender, RoutedEventArgs e)
    {
        bool verify = (sender as FrameworkElement)?.Tag as string == "Verify";
        await EepromCheckAsync(verify);
    }

    private async Task<bool> EepromCheckAsync(bool verify)
    {
        if (!CanStartProgrammerOperation(SelectedEepromBus, requireDocument: verify)) return false;
        bool succeeded = false;
        ProgrammerConnection session = _programmers.Current!;
        DocumentTab? tab = Current;
        bool completed = await ExecuteAsync(verify ? "EEPROM 校验中…" : "EEPROM 查空中…", async token =>
        {
            FrozenNorReference? frozen = null;
            try
            {
                var request = await CreateEepromReadRequestAsync(session.SessionId, token);
                if (verify) RequireWholeChipDocument(request.Length);
                if (verify) frozen = await FreezeNorReferenceAsync(tab ?? throw new InvalidOperationException("请先打开文档。"), 0, request.Length, token);
                using var compare = new EepromComparisonStream(frozen?.Stream);
                BusyProgress.IsIndeterminate = false; BusyProgress.Maximum = request.Length; BusyProgress.Value = 0;
                long count = await I2cEepromReader.ReadAsync(request.Profile, request.Pins, request.Address, request.Length,
                    compare, RequireActiveDebugger<IProgrammerI2cDebugger>(session.SessionId),
                    CreateNorProgress(request.Length, verify ? "EEPROM 校验" : "EEPROM 查空", token), token);
                _ = RequireActiveDebugger<IProgrammerI2cDebugger>(session.SessionId);
                string label = verify ? "EEPROM 校验" : "EEPROM 查空";
                Log(compare.Differences == 0 ? $"{label}通过：{count:N0} 字节。" :
                    $"{label}失败：差异 {compare.Differences:N0} 字节；首处 0x{request.Address + compare.FirstDifference:X8}，期望 {compare.Expected:X2}，实际 {compare.Actual:X2}。");
                succeeded = compare.Differences == 0;
            }
            finally { frozen?.Dispose(); BusyProgress.IsIndeterminate = true; BusyProgress.Value = 0; }
        });
        return completed && succeeded;
    }

    private async void EepromClear_Click(object sender, RoutedEventArgs e)
        => await EepromClearAsync();

    private async Task<bool> EepromClearAsync()
    {
        if (!CanStartProgrammerOperation(SelectedEepromBus)) return false;
        bool succeeded = false;
        ProgrammerConnection session = _programmers.Current!;
        ChipCatalog catalog = _catalog!;
        ChipEntry chip = (ChipEntry)ChipList.SelectedItem;
        bool completed = await ExecuteAsync("EEPROM 清空 FF 与校验中…", async token =>
        {
            var request = await CreateEepromReadRequestAsync(session.SessionId, token);
            I2cEepromProgramProfile profile = I2cEepromProgramProfile.FromCatalog(catalog, chip, _i2cFrequency.Hertz, I2cByteReadWrite.IsChecked == true, SelectedI2cAddress());
            if (ShowOperationMessage($"芯片：{chip.Model}\n范围：0x{request.Address:X8} +0x{request.Length:X}\n确认逐页写入 FF 并校验？",
                    "确认 EEPROM 清空", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
            using BufferDocument fill = await BufferDocument.CreateAsync(request.Length, 0xFF, token);
            fill.Discard();
            long count = await I2cEepromProgrammer.ProgramAsync(profile, request.Pins,
                request.Address, fill.WorkingStream, 0, request.Length, RequireActiveDebugger<IProgrammerI2cDebugger>(session.SessionId),
                RequireActiveDebugger<IProgrammerI2cAddressProbe>(session.SessionId), CreateNorProgress(request.Length, "EEPROM 清空", token), token);
            _ = RequireActiveDebugger<IProgrammerI2cDebugger>(session.SessionId);
            Log($"EEPROM 清空完成并验证：{count:N0} 字节 FF。");
            succeeded = true;
        });
        return completed && succeeded;
    }

    private sealed class EepromComparisonStream(Stream? expected) : Stream
    {
        private readonly byte[] expectedBytes = new byte[4096];
        private long compared;
        public long Differences { get; private set; }
        public long? FirstDifference { get; private set; }
        public byte Expected { get; private set; }
        public byte Actual { get; private set; }
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => compared;
        public override long Position { get => compared; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken token = default)
        {
            if (bytes.Length > expectedBytes.Length) throw new IOException("EEPROM 比较块超出上限。");
            if (expected is not null) await expected.ReadExactlyAsync(expectedBytes.AsMemory(0, bytes.Length), token);
            for (int i = 0; i < bytes.Length; i++)
            {
                byte wanted = expected is null ? (byte)0xFF : expectedBytes[i];
                if (bytes.Span[i] == wanted) continue;
                Differences++;
                if (FirstDifference is not null) continue;
                FirstDifference = compared + i; Expected = wanted; Actual = bytes.Span[i];
            }
            compared += bytes.Length;
        }
        public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
