using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using FlashProgrammer.Chips;
using FlashProgrammer.Core.Documents;
using FlashProgrammer.Core.Programmers;

namespace FlashProgrammer.App;

public partial class MainWindow
{
    private ChipEntry? _featureChip;

    private void RefreshChipFeatures()
    {
        ChipEntry? chip = ChipList.SelectedItem as ChipEntry;
        bool changed = !ReferenceEquals(_featureChip, chip);
        if (changed)
        {
            _featureChip = chip;
            I2cByteReadWrite.IsChecked = false;
            I2cDeviceAddress.Text = $"{(chip?.I2cEepromProtocol?.BaseAddress7Bit ?? 0x50) << 1:X2}";
            ControllerRegion.ItemsSource = chip?.AvrOptions is { EepromBytes: > 0 } ? new[] { "EEPROM" }
                : chip?.McuOptions is not null ? new[] { "APROM", "LDROM" } : Array.Empty<string>();
            ControllerRegion.SelectedIndex = 0;
        }
        Show(I2cByteReadWrite, chip?.I2cOptions?.ByteReadWrite == true && AdvancedOptionsCheck.IsChecked == true);
        Show(AdvancedOptionsCheck, chip?.I2cOptions?.Address == true || chip?.I2cOptions?.ByteReadWrite == true);
        Show(I2cAddressPanel, chip?.I2cOptions?.Address == true && AdvancedOptionsCheck.IsChecked == true);
        Show(I2cProtectionButton, chip?.I2cOptions?.Protection is not null);
        Show(ControllerRegionPanel, ControllerRegion.Items.Count > 0);
        Show(AvrClockPanel, chip?.AvrOptions is { ClockHz.Count: > 0 });
        Show(ControllerConfigButton, chip?.AvrOptions is { Registers.Count: > 0 } || chip?.McuOptions is { ConfigBytes: > 0 });
        var controller = GetActiveDebugger<IProgrammerControllerAccess>();
        bool accessible = !_busy && _hardwareEnabled && (chip?.AvrOptions is not null ? controller?.CanAccessAvr == true : chip?.McuOptions is not null && controller?.CanAccessMcu == true);
        ControllerConfigButton.IsEnabled = accessible;
        if (chip?.Bus is "AVR" or "MCU")
        {
            bool memory = chip.AvrOptions is { EepromBytes: > 0 } || chip.McuOptions is not null;
            ReadNorButton.IsEnabled = BlankCheckNorButton.IsEnabled = VerifyNorButton.IsEnabled = accessible && memory;
            WriteButton.IsEnabled = EraseButton.IsEnabled = accessible && memory && ReadOnlyCheck.IsChecked != true;
        }
        I2cProtectionButton.IsEnabled = !_busy && _hardwareEnabled && ReadOnlyCheck.IsChecked != true && GetActiveDebugger<IProgrammerI2cDebugger>()?.CanDebugI2c == true;
        var frequencies = GetActiveDebugger<IProgrammerFrequencies>()?.SpiFrequencies ?? [];
        int? selectedClock = AvrClock.SelectedValue as int?;
        var clocks = (chip?.AvrOptions?.ClockHz ?? []).Where(hz => frequencies.Count == 0 || frequencies.Any(f => f.Hertz == hz))
            .Select(hz => new KeyValuePair<string, int>((hz / 1000m).ToString("0.#####", CultureInfo.InvariantCulture) + " kHz", hz)).ToArray();
        if (!AvrClock.Items.Cast<KeyValuePair<string, int>>().SequenceEqual(clocks))
        {
            AvrClock.ItemsSource = clocks;
            AvrClock.SelectedValue = !changed && selectedClock.HasValue && clocks.Any(c => c.Value == selectedClock) ? selectedClock : clocks.FirstOrDefault().Value;
        }
        Show(ChipFeaturePanel, new FrameworkElement[] { I2cProtectionButton, ControllerRegionPanel, AvrClockPanel, ControllerConfigButton }
            .Any(c => c.Visibility == Visibility.Visible));

        static void Show(FrameworkElement element, bool visible) => element.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
    }

    private byte ControllerClock(ChipEntry chip)
    {
        if (AvrClock.SelectedValue is not int hz || chip.AvrOptions?.ClockHz.Contains(hz) != true)
            throw new InvalidOperationException("请选择芯片支持的时钟频率。");
        return GetActiveDebugger<IProgrammerFrequencies>()?.SpiFrequencies.FirstOrDefault(f => f.Hertz == hz)?.Selector
            ?? throw new NotSupportedException("当前设备不支持所选时钟频率。");
    }

    private async Task<bool> ControllerActionAsync(string action)
    {
        if (ChipList.SelectedItem is not ChipEntry chip || (chip.AvrOptions is null && chip.McuOptions is null)) return false;
        bool write = action is "Program" or "Erase";
        if (!CanStartProgrammerOperation(chip.TypeName, requireDocument: action is "Program" or "Verify",
            requiredFunction: chip.McuOptions is null ? ProgrammerFunctions.Spi : ProgrammerFunctions.Gpio)) return false;
        if (write && ReadOnlyCheck.IsChecked == true) { Log("只读模式禁止写入。"); return false; }
        bool ldrom = ControllerRegion.SelectedItem as string == "LDROM";
        Guid sessionId = _programmers.Current!.SessionId;
        bool succeeded = false;
        string label = action switch { "Read" => "读取", "Program" => "写入", "Erase" => "清空", "Verify" => "校验", "Blank" => "查空", _ => throw new ArgumentException("Unknown controller action.", nameof(action)) };
        return await ExecuteAsync($"{ControllerRegion.SelectedItem} {label}…", async token =>
        {
            if (SelectedChipCapacityDiffers(chip)) throw new InvalidOperationException("芯片容量与当前配置不一致。");
            var bus = RequireActiveDebugger<IProgrammerControllerAccess>(sessionId);
            byte clock = chip.AvrOptions is null ? (byte)0 : ControllerClock(chip);
            byte[]? image = null;
            if (action == "Program" && Current?.Editor.ReadOnlyMode == true) throw new InvalidOperationException("当前文档为只读模式。");
            if (action is "Program" or "Verify") image = ReadControllerImage();
            if (write && ShowOperationMessage($"{chip.Model} · {ControllerRegion.SelectedItem}\n确认{(action == "Erase" ? "清空 FF" : "写入")}并校验？",
                "确认写入", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
            long total = chip.AvrOptions?.EepromBytes ?? chip.CapacityBytes;
            IProgress<long> progress = new Progress<long>(completed =>
            {
                if (_operation?.Token != token || token.IsCancellationRequested) return;
                BusyProgress.IsIndeterminate = false;
                BusyProgress.Maximum = total;
                BusyProgress.Value = completed;
                StatusText.Text = $"{label}：{completed:N0} / {total:N0} 字节";
            });
            async Task<byte[]?> Operate(AvrIspSession? avr, N76IcpSession? mcu, CancellationToken cancellation)
            {
                int length;
                if (avr is not null) { AvrProgrammer.Validate(chip, avr); length = chip.AvrOptions!.EepromBytes; }
                else
                {
                    byte[] config = await N76Programmer.ReadConfigAsync(chip, mcu!, cancellation);
                    var layout = N76Programmer.Layout(chip, config);
                    length = ldrom ? layout.LdromBytes : layout.ApromBytes;
                }
                if (length <= 0) throw new InvalidOperationException("所选存储区域未启用。");
                total = length;
                if (image is not null && image.Length != length) throw new InvalidOperationException($"缓冲区长度应为 {length:N0} 字节。");
                if (write)
                {
                    image ??= Enumerable.Repeat((byte)0xFF, length).ToArray();
                    if (avr is not null) await AvrProgrammer.WriteEepromAsync(chip, avr, image, progress, cancellation);
                    else await N76Programmer.WriteMemoryAsync(chip, mcu!, ldrom, image, progress, cancellation);
                    return null;
                }
                byte[] data = avr is not null ? await AvrProgrammer.ReadEepromAsync(chip, avr, progress, cancellation)
                    : await N76Programmer.ReadMemoryAsync(chip, mcu!, ldrom, progress, cancellation);
                if (action != "Read")
                {
                    bool matches = image is null ? data.All(b => b == 0xFF) : data.AsSpan().SequenceEqual(image);
                    if (!matches) throw new IOException(action == "Blank" ? "芯片非空。" : "校验失败。");
                }
                return data;
            }
            byte[]? received = chip.AvrOptions is not null
                ? await bus.ExecuteAvrAsync(clock, (s, t) => Operate(s, null, t), token)
                : await bus.ExecuteMcuAsync((s, t) => Operate(null, s, t), token);
            _ = RequireActiveDebugger<IProgrammerControllerAccess>(sessionId);
            if (action == "Read" && received is not null)
                await ReadIntoNewDocumentAsync(sessionId, received.Length, async destination => { await destination.WriteAsync(received, token); return received.Length; }, token);
            succeeded = true;
            Log($"{chip.Model} · {ControllerRegion.SelectedItem}：操作完成。");
        }) && succeeded;
    }

    private byte[] ReadControllerImage()
    {
        DocumentTab tab = Current ?? throw new InvalidOperationException("请先打开文档。");
        if (tab.IsPartialRead || tab.IsReading || tab.Document.Length is <= 0 or > 65536)
            throw new InvalidOperationException("缓冲区不完整或超出控制器容量。");
        tab.Commit();
        Stream stream = tab.Document.WorkingStream;
        long position = stream.Position;
        try { stream.Position = 0; byte[] image = new byte[checked((int)stream.Length)]; stream.ReadExactly(image); return image; }
        finally { stream.Position = position; }
    }

    private void ControllerConfig_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || ChipList.SelectedItem is not ChipEntry chip || _programmers.Current is not { } session || !ControllerConfigButton.IsEnabled) return;
        new ControllerConfigWindow(chip, ReadConfig, WriteConfig, ReadOnlyCheck.IsChecked == true) { Owner = this }.ShowDialog();

        async Task<byte[]> ReadConfig()
        {
            byte[]? values = null;
            bool completed = await ExecuteAsync("读取配置位…", async token =>
            {
                CheckTarget();
                var access = RequireActiveDebugger<IProgrammerControllerAccess>(session.SessionId);
                values = chip.AvrOptions is not null ? await access.ExecuteAvrAsync(ControllerClock(chip), (s, t) => AvrProgrammer.ReadRegistersAsync(chip, s, t), token)
                    : await access.ExecuteMcuAsync((s, t) => N76Programmer.ReadConfigAsync(chip, s, t), token);
            });
            return completed && values is not null ? values : throw new IOException("配置位读取未完成。");
        }

        async Task WriteConfig(byte[] expected, byte[] desired)
        {
            CheckTarget();
            if (ReadOnlyCheck.IsChecked == true) throw new InvalidOperationException("只读模式禁止写入。");
            if (ShowOperationMessage($"{chip.Model}\n配置位可能更改时钟、复位、读写保护及 APROM/LDROM 分区。确认写入？", "确认配置位写入",
                MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) throw new OperationCanceledException();
            bool completed = await ExecuteAsync("写入配置位与校验…", async token =>
            {
                CheckTarget();
                var access = RequireActiveDebugger<IProgrammerControllerAccess>(session.SessionId);
                if (chip.AvrOptions is not null)
                    await access.ExecuteAvrAsync(ControllerClock(chip), async (s, t) => { await AvrProgrammer.WriteRegistersAsync(chip, s, expected, desired, t); return true; }, token);
                else await access.ExecuteMcuAsync(async (s, t) => { await N76Programmer.WriteConfigAsync(chip, s, expected, desired, t); return true; }, token);
            });
            if (!completed) throw new IOException("配置位写入未完成，请重新读取。");
        }

        void CheckTarget()
        {
            if (!ReferenceEquals(ChipList.SelectedItem, chip) || _programmers.Current?.SessionId != session.SessionId || _catalog?.SelectableChips.Contains(chip) != true)
                throw new InvalidOperationException("设备或芯片配置已变更。");
        }
    }
}
