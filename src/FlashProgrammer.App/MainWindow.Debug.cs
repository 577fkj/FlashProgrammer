using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using FlashProgrammer.Chips;
using FlashProgrammer.Core.Programmers;

namespace FlashProgrammer.App;

public partial class MainWindow
{
    private GridLength _programmerPaneWidth = new(252);
    private readonly ObservableCollection<GpioPin> _gpioPins = new(
        Enumerable.Range(0, 8).Select(index => new GpioPin(index)));

    private sealed class GpioPin(int index) : INotifyPropertyChanged
    {
        private bool _selected, _isOutput, _isHigh;
        private string _pinDescription = "", _inputLevel = "";
        public string Name { get; } = $"GPIO{index}";
        public bool Selected { get => _selected; set => Set(ref _selected, value); }
        public bool IsOutput { get => _isOutput; set => Set(ref _isOutput, value); }
        public bool IsHigh { get => _isHigh; set => Set(ref _isHigh, value); }
        public string PinDescription { get => _pinDescription; set { _pinDescription = value; PropertyChanged?.Invoke(this, new(nameof(PinDescription))); } }
        public string InputLevel { get => _inputLevel; set { _inputLevel = value; PropertyChanged?.Invoke(this, new(nameof(InputLevel))); } }
        public event PropertyChangedEventHandler? PropertyChanged;
        private void Set(ref bool field, bool value, [CallerMemberName] string? propertyName = null)
        {
            if (field == value) return;
            field = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }
    }

    private void InitializeDebugViews()
    {
        GpioPins.ItemsSource = _gpioPins;
        InitializeJtagViews();
        InitializePeripheralViews();
    }

    private void RefreshDebugViews()
    {
        string mode = new[] { ProgrammerModeItem, SpiModeItem, I2cModeItem, JtagModeItem, GpioModeItem }
            .FirstOrDefault(item => item.IsChecked)?.Tag as string ?? "Programmer";
        if (mode != "GPIO" && _gpioInterruptWatching) _operation?.Cancel();
        if (WorkArea.ColumnDefinitions[0].Width.Value > 0)
            _programmerPaneWidth = WorkArea.ColumnDefinitions[0].Width;
        WorkArea.ColumnDefinitions[0].MinWidth = mode == "Programmer" ? 220 : 0;
        WorkArea.ColumnDefinitions[0].Width = mode == "Programmer" ? _programmerPaneWidth : new GridLength(0);
        WorkArea.ColumnDefinitions[1].Width = new GridLength(mode == "Programmer" ? 10 : 0);
        ChipPaneSplitter.Visibility = mode == "Programmer" ? Visibility.Visible : Visibility.Collapsed;
        ProgrammerSelector.Visibility = mode == "Programmer" ? Visibility.Visible : Visibility.Collapsed;
        OperationToolbar.Visibility = ProgrammerFileMenu.Visibility = ProgrammerEditMenu.Visibility = ProgrammerSelector.Visibility;
        if (mode != "Programmer")
        {
            EditOverlay.Visibility = Visibility.Collapsed;
            ProgramFlowButton.ContextMenu!.IsOpen = StatusRegisterButton.ContextMenu!.IsOpen = false;
        }
        SpiDebugPage.Visibility = mode == "SPI" ? Visibility.Visible : Visibility.Collapsed;
        I2cDebugPage.Visibility = mode == "I2C" ? Visibility.Visible : Visibility.Collapsed;
        GpioDebugPage.Visibility = mode == "GPIO" ? Visibility.Visible : Visibility.Collapsed;
        JtagDebugPage.Visibility = mode == "JTAG" ? Visibility.Visible : Visibility.Collapsed;
        DebugPanel.Visibility = mode is "SPI" or "I2C" or "GPIO" or "JTAG" ? Visibility.Visible : Visibility.Collapsed;
        RefreshJtagViews();
        RefreshPeripheralViews();
        RefreshFrequencyMenus();
        RefreshChipConnectionGuide();

        IProgrammerSpiDebugger? spi = GetActiveDebugger<IProgrammerSpiDebugger>();
        IProgrammerI2cDebugger? i2c = GetActiveDebugger<IProgrammerI2cDebugger>();
        IProgrammerGpioDebugger? gpio = GetActiveDebugger<IProgrammerGpioDebugger>();
        SpiExecuteButton.IsEnabled = !_busy && _hardwareEnabled && spi?.CanDebugSpi == true;
        I2cScanButton.IsEnabled = I2cReadButton.IsEnabled = I2cWriteButton.IsEnabled =
            !_busy && _hardwareEnabled && i2c?.CanDebugI2c == true;
        GpioReadButton.IsEnabled = GpioApplyButton.IsEnabled =
            !_busy && _hardwareEnabled && gpio?.CanDebugGpio == true;
    }

    private T? GetActiveDebugger<T>() where T : class
    {
        ProgrammerConnection? session = _programmers.Current;
        if (_programmers.RequiresCleanup || session is null) return null;
        return _backends.FirstOrDefault(backend => backend.Id == session.Device.BackendId && backend.Connection == session) as T;
    }

    private T RequireActiveDebugger<T>(Guid sessionId) where T : class
    {
        if (_programmers.Current?.SessionId != sessionId)
            throw new InvalidOperationException("设备会话已变更，请重新连接后重试。");
        return GetActiveDebugger<T>() ?? throw new NotSupportedException("当前设备未提供此调试接口。");
    }

    private static int ParseHexLength(string value, string label, int maximum = 4096)
    {
        value = value.Trim();
        if (value.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) value = value[2..];
        if (value.Length == 0 || !int.TryParse(value, NumberStyles.AllowHexSpecifier,
                CultureInfo.InvariantCulture, out int parsed) || parsed < 0 || parsed > maximum)
            throw new FormatException($"{label} 必须是 1..{maximum:X} 的 HEX 值。");
        return parsed;
    }

    private static long ParseHexValue(string value, string label)
    {
        value = value.Trim();
        if (value.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) value = value[2..];
        if (value.Length == 0 || !long.TryParse(value, NumberStyles.AllowHexSpecifier,
                CultureInfo.InvariantCulture, out long parsed) || parsed < 0)
            throw new FormatException($"{label} 必须是有效的 HEX 值。");
        return parsed;
    }

    private static byte ParseI2cAddress(string value)
    {
        value = value.Trim();
        if (value.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) value = value[2..];
        if (!byte.TryParse(value, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out byte address) || address > 0x7F)
            throw new FormatException("I2C 地址必须是 00..7F 的 7-bit HEX 值。");
        return address;
    }

    private static void ValidateProgramRange(long address, long length, long capacity)
    {
        if (address < 0 || address >= capacity || length <= 0 || length > capacity - address)
            throw new ArgumentOutOfRangeException(nameof(address), "NOR 范围必须非空并位于芯片容量内。");
    }

    private I2cSpeed SelectedI2cSpeed()
        => (I2cSpeed)_i2cFrequency.Selector;

    private async void SpiExecute_Click(object sender, RoutedEventArgs e)
    {
        if (!_hardwareEnabled || _busy || SpiKindList.SelectedItem is not ComboBoxItem selected || _programmers.Current is not { } session) return;
        try
        {
            SpiTransferKind kind = Enum.Parse<SpiTransferKind>((string)selected.Tag);
            byte[] output = string.IsNullOrWhiteSpace(SpiOutputInput.Text) ? [] : ParseHex(SpiOutputInput.Text);
            int inputLength = kind switch
            {
                SpiTransferKind.Write => 0,
                SpiTransferKind.Read or SpiTransferKind.CommandRead => ParseHexLength(SpiInputLengthInput.Text, "读取长度"),
                SpiTransferKind.FullDuplex => output.Length,
                _ => throw new ArgumentOutOfRangeException()
            };
            if (kind == SpiTransferKind.Read && output.Length != 0)
                throw new FormatException("读取操作的 MOSI 必须为空。");
            if (kind != SpiTransferKind.Read && output.Length == 0)
                throw new FormatException("此 SPI 操作需要 MOSI 字节。");
            if (kind == SpiTransferKind.FullDuplex && ParseHexLength(SpiInputLengthInput.Text, "读取长度") != output.Length)
                throw new FormatException("全双工的读取长度必须等于 MOSI 字节数。");

            byte mode = byte.Parse((string)((ComboBoxItem)SpiModeList.SelectedItem).Content, CultureInfo.InvariantCulture);
            byte clock = _spiFrequency.Selector;
            byte cs = byte.Parse((string)((ComboBoxItem)SpiChipSelectList.SelectedItem).Tag, CultureInfo.InvariantCulture);
            var settings = new SpiDebugSettings(mode, clock, SpiLsbFirstCheck.IsChecked == true, cs,
                checked((byte)ParseHexValue(SpiFillInput.Text, "读取填充")), SpiActiveHighCheck.IsChecked == true,
                ushort.Parse(SpiActiveDelayInput.Text, CultureInfo.InvariantCulture), ushort.Parse(SpiDeactivateDelayInput.Text, CultureInfo.InvariantCulture),
                ushort.Parse(SpiIntervalInput.Text, CultureInfo.InvariantCulture));
            await ExecuteAsync("SPI 传输中…", async token =>
            {
                var debugger = RequireActiveDebugger<IProgrammerSpiDebugger>(session.SessionId);
                if (!debugger.CanDebugSpi) throw new NotSupportedException("当前设备未提供完整 SPI 调试接口。");
                var clocked = System.Diagnostics.Stopwatch.StartNew();
                byte[] result = await debugger.ExecuteSpiTransferAsync(kind, output, inputLength, settings, token);
                if (_programmers.Current?.SessionId != session.SessionId) throw new InvalidOperationException("SPI 传输期间设备会话已变更。");
                SpiResultOutput.Text = Convert.ToHexString(result);
                SpiTransferStats.Text = $"TX {output.Length} B · RX {result.Length}/{inputLength} B · {clocked.Elapsed.TotalMilliseconds:0.###} ms";
            });
        }
        catch (Exception error) when (error is FormatException or OverflowException or ArgumentException or InvalidOperationException)
        {
            Log("SPI 输入无效：" + error.Message);
            MessageBox.Show(this, error.Message, "检查 SPI 输入", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void I2cScan_Click(object sender, RoutedEventArgs e)
    {
        if (!_hardwareEnabled || _busy || _programmers.Current is not { } session) return;
        I2cScanOutput.Clear();
        await ExecuteAsync("I2C 扫描中…", async token =>
        {
            var debugger = RequireActiveDebugger<IProgrammerI2cDebugger>(session.SessionId);
            if (!debugger.CanDebugI2c) throw new NotSupportedException("当前设备未提供 I2C 调试接口。");
            byte[] found = await debugger.ScanI2cAsync(SelectedI2cSpeed(), token);
            if (_programmers.Current?.SessionId != session.SessionId) throw new InvalidOperationException("I2C 扫描期间设备会话已变更。");
            I2cScanOutput.Text = string.Join(Environment.NewLine, found.Select(address => $"0x{address:X2}"));
        });
    }

    private async void I2cRead_Click(object sender, RoutedEventArgs e)
    {
        if (!_hardwareEnabled || _busy || _programmers.Current is not { } session) return;
        try
        {
            byte address = ParseI2cAddress(I2cAddressInput.Text);
            byte[] register = I2cRegisterBytes();
            int length = ParseHexLength(I2cReadLengthInput.Text, "读取长度");
            await ExecuteAsync("I2C 读取中…", async token =>
            {
                var debugger = RequireActiveDebugger<IProgrammerI2cDebugger>(session.SessionId);
                if (!debugger.CanDebugI2c) throw new NotSupportedException("当前设备未提供 I2C 调试接口。");
                byte[] result = await ExecuteI2cDebugAsync(session.SessionId, address, register, length, token);
                if (_programmers.Current?.SessionId != session.SessionId) throw new InvalidOperationException("I2C 读取期间设备会话已变更。");
                I2cResultOutput.Text = Convert.ToHexString(result);
            });
        }
        catch (Exception error) when (error is FormatException or OverflowException or ArgumentException)
        {
            Log("I2C 输入无效：" + error.Message);
            MessageBox.Show(this, error.Message, "检查 I2C 输入", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void I2cWrite_Click(object sender, RoutedEventArgs e)
    {
        if (!_hardwareEnabled || _busy || _programmers.Current is not { } session) return;
        try
        {
            byte address = ParseI2cAddress(I2cAddressInput.Text);
            byte[] register = I2cRegisterBytes();
            byte[] data = string.IsNullOrWhiteSpace(I2cWriteDataInput.Text) ? [] : ParseHex(I2cWriteDataInput.Text);
            if (register.Length + data.Length == 0) throw new FormatException("请输入寄存器地址或写入数据。");
            if (ShowOperationMessage($"I2C 地址 0x{address:X2}\n写入：{Convert.ToHexString(register.Concat(data).ToArray())}\n\n确认写入？",
                    "确认 I2C 写入", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
            await ExecuteAsync("I2C 写入中…", async token =>
            {
                var debugger = RequireActiveDebugger<IProgrammerI2cDebugger>(session.SessionId);
                if (!debugger.CanDebugI2c) throw new NotSupportedException("当前设备未提供 I2C 调试接口。");
                await ExecuteI2cDebugAsync(session.SessionId, address, register.Concat(data).ToArray(), 0, token);
                if (_programmers.Current?.SessionId != session.SessionId) throw new InvalidOperationException("I2C 写入期间设备会话已变更。");
                I2cResultOutput.Text = I2cAckOutput.Text.StartsWith("NACK", StringComparison.Ordinal) ? "" : "OK";
            });
        }
        catch (Exception error) when (error is FormatException or OverflowException or ArgumentException)
        {
            Log("I2C 输入无效：" + error.Message);
            MessageBox.Show(this, error.Message, "检查 I2C 输入", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void GpioRead_Click(object sender, RoutedEventArgs e)
    {
        if (!_hardwareEnabled || _busy || _programmers.Current is not { } session) return;
        await ExecuteAsync("GPIO 读取中…", async token =>
        {
            var debugger = RequireActiveDebugger<IProgrammerGpioDebugger>(session.SessionId);
            if (!debugger.CanDebugGpio) throw new NotSupportedException("当前设备未提供 GPIO 调试接口。");
            GpioState state = await debugger.ReadGpioAsync(token);
            if (_programmers.Current?.SessionId != session.SessionId) throw new InvalidOperationException("GPIO 读取期间设备会话已变更。");
            for (int i = 0; i < _gpioPins.Count; i++)
            {
                _gpioPins[i].IsOutput = (state.DirectionMask & (1 << i)) != 0;
                _gpioPins[i].IsHigh = (state.DataMask & (1 << i)) != 0;
                _gpioPins[i].InputLevel = (state.DataMask & (1 << i)) != 0 ? "输入 1" : "输入 0";
                _gpioPins[i].Selected = false;
            }
        });
    }

    private async void GpioApply_Click(object sender, RoutedEventArgs e)
    {
        if (!_hardwareEnabled || _busy || _programmers.Current is not { } session) return;
        byte enable = 0, output = 0, data = 0;
        for (int i = 0; i < _gpioPins.Count; i++)
        {
            GpioPin pin = _gpioPins[i];
            if (!pin.Selected) continue;
            byte bit = (byte)(1 << i);
            enable |= bit;
            if (pin.IsOutput) output |= bit;
            if (pin.IsHigh) data |= bit;
        }
        if (enable == 0)
        {
            MessageBox.Show(this, "请选择至少一个引脚。", "GPIO", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (ShowOperationMessage($"将更改掩码 0x{enable:X2} 的 GPIO 方向和电平。确认？",
                "确认 GPIO 更改", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        await ExecuteAsync("GPIO 更新中…", async token =>
        {
            var debugger = RequireActiveDebugger<IProgrammerGpioDebugger>(session.SessionId);
            if (!debugger.CanDebugGpio) throw new NotSupportedException("当前设备未提供 GPIO 调试接口。");
            await debugger.SetGpioAsync(enable, output, data, token);
            if (_programmers.Current?.SessionId != session.SessionId) throw new InvalidOperationException("GPIO 更新期间设备会话已变更。");
        });
    }

    private async void EraseNor_Click(object sender, RoutedEventArgs e)
    {
        if (!CanStartProgrammerOperation("SPI NOR", requireDocument: false)) return;
        ProgrammerConnection session = _programmers.Current!;
        ChipCatalog catalog = _catalog!;
        ChipEntry chip = (ChipEntry)ChipList.SelectedItem;
        try
        {
            NorProgramProfile profile = NorProgramProfile.FromCatalog(catalog, chip, _spiFrequency.Hertz);
            NorEraseOperation erase = profile.EraseOperations.MaxBy(operation => operation.SizeBytes)!;
            if (SelectedChipCapacityBytes(chip) != chip.CapacityBytes) throw new InvalidOperationException("编辑的容量与已验证芯片配置不一致。");
            long address = 0, length = profile.CapacityBytes;
            ValidateProgramRange(address, length, profile.CapacityBytes);
            if (address % erase.SizeBytes != 0 || length % erase.SizeBytes != 0)
                throw new ArgumentOutOfRangeException(nameof(address), $"起始地址和长度必须与擦除单元 {erase.SizeBytes:N0} 字节对齐。");
            IProgrammerSpiDebugger spi = RequireActiveDebugger<IProgrammerSpiDebugger>(session.SessionId);
            IProgrammerNorMemoryReader reader = RequireActiveDebugger<IProgrammerNorMemoryReader>(session.SessionId);
            if (!spi.CanDebugSpi || !reader.CanReadNorMemory) throw new NotSupportedException("当前设备未提供 NOR 擦除所需的 SPI 事务和读取校验能力。");
            string prompt = $"芯片：{chip.Manufacturer} {chip.Model}\n整片：{length:N0} 字节\n\n确认擦除？";
            if (ShowOperationMessage(prompt, "确认 NOR 擦除", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
            await ExecuteAsync("NOR 擦除与校验中…", async token =>
            {
                long completed = await NorProgrammer.EraseAsync(profile, address, length, erase, spi, reader,
                    CreateNorProgress(length, "NOR 擦除", token), token);
                Log($"NOR 擦除完成并验证：{completed:N0} 字节。");
            });
        }
        catch (Exception error)
        {
            Log("NOR 擦除未完成：" + error.Message);
            ShowOperationMessage(error.Message, "检查 NOR 擦除", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void ProgramEeprom_Click(object sender, RoutedEventArgs e)
        => await ProgramEepromAsync();

    private async Task<bool> ProgramEepromAsync()
    {
        if (!CanStartProgrammerOperation(SelectedEepromBus, requireDocument: true)) return false;
        bool succeeded = false;
        ProgrammerConnection session = _programmers.Current!;
        ChipCatalog catalog = _catalog!;
        ChipEntry chip = (ChipEntry)ChipList.SelectedItem;
        DocumentTab tab = Current!;
        FrozenNorReference? frozen = null;
        try
        {
            I2cEepromProgramProfile profile = I2cEepromProgramProfile.FromCatalog(catalog, chip, _i2cFrequency.Hertz, I2cByteReadWrite.IsChecked == true, SelectedI2cAddress());
            if (SelectedChipCapacityBytes(chip) != chip.CapacityBytes)
                throw new InvalidOperationException("编辑的容量与已验证芯片配置不一致。");
            long address = 0, length = profile.CapacityBytes;
            RequireWholeChipDocument(length);
            if (length <= 0 || length > int.MaxValue || length > tab.Document.Length)
                throw new ArgumentOutOfRangeException(nameof(length), "长度必须在当前文档数据范围内。");
            if (tab.Editor.ReadOnlyMode) throw new InvalidOperationException("当前文档为只读模式。");

            IProgrammerI2cDebugger bus = RequireActiveDebugger<IProgrammerI2cDebugger>(session.SessionId);
            IProgrammerI2cAddressProbe probe = RequireActiveDebugger<IProgrammerI2cAddressProbe>(session.SessionId);
            if (!bus.CanDebugI2c || !probe.CanProbeI2cAddress)
                throw new NotSupportedException("当前设备未提供 EEPROM 写入所需的 I2C 与 ACK 检测能力。");

            bool operationCompleted = await ExecuteAsync("I2C EEPROM 写入与校验中…", async token =>
            {
                byte addressPins = await ResolveEepromAddressPinsAsync(I2cEepromReadProfile.FromCatalog(catalog, chip, _i2cFrequency.Hertz, deviceAddress7Bit: SelectedI2cAddress()), session.SessionId, token);
                frozen = await FreezeNorReferenceAsync(tab, 0, length, token);
                byte deviceAddress = profile.GetDeviceAddress(address, addressPins);
                string confirmation = $"编程器：{session.Device.DisplayName}\n芯片：{chip.Manufacturer} {chip.Model}\nI2C 地址：0x{deviceAddress << 1:X2}\n范围：0x{address:X8}–0x{address + length - 1:X8}（{length:N0} 字节）\n\n确认写入并校验？";
                if (ShowOperationMessage(confirmation, "确认 I2C EEPROM 写入", MessageBoxButton.YesNo,
                        MessageBoxImage.Warning) != MessageBoxResult.Yes) return;

                frozen.Stream.Position = 0;
                long completed = await I2cEepromProgrammer.ProgramAsync(profile, addressPins, address,
                    frozen.Stream, 0, length, bus, probe, CreateNorProgress(length, "EEPROM 写入", token), token);
                Log($"I2C EEPROM 写入完成并验证：{completed:N0} 字节。");
                succeeded = true;
            });
            return operationCompleted && succeeded;
        }
        catch (Exception error)
        {
            Log("I2C EEPROM 写入未完成：" + error.Message);
            ShowOperationMessage(error.Message, "检查 I2C EEPROM 写入", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally { frozen?.Dispose(); }
        return false;
    }

}
