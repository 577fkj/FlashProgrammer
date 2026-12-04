using System.IO;
using System.Windows;
using System.Windows.Controls;
using FlashProgrammer.Chips;
using FlashProgrammer.Core.Programmers;

namespace FlashProgrammer.App;

public partial class MainWindow
{
    private DetectionOptions _detectionOptions = DetectionOptions.Default;
    private (Guid Session, byte[] Addresses)? _detectedI2c;

    private void DetectionOptions_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var window = new DetectionOptionsWindow(_detectionOptions) { Owner = this };
        if (window.ShowDialog() == true) _detectionOptions = window.Options;
    }

    private async Task DetectChipAsync()
    {
        if (!CanStartProgrammerOperation("", requireChip: false, requiredFunction: ProgrammerFunctions.None, requireSelectedBus: false)) return;
        ProgrammerConnection session = _programmers.Current!;
        string? identifiedBus = null;
        byte[]? identifiedId = null;
        bool completed = await ExecuteAsync("正在读取芯片 ID…", async token =>
        {
            if (!session.Device.Functions.HasFlag(ProgrammerFunctions.Spi)) return;
            if (_programmers.CanReadNorJedecId)
            {
                try
                {
                    byte[] id = await _programmers.ReadNorJedecIdAsync(token, expectedSessionId: session.SessionId);
                    Log($"SPI NOR ID：{Convert.ToHexString(id)}。");
                    if (DetectionMatches("SPI NOR", id).Length > 0) { identifiedBus = "SPI NOR"; identifiedId = id; }
                }
                catch (IOException error) { Log("SPI NOR ID：" + error.Message); }
            }
            if (identifiedBus is null && GetActiveDebugger<IProgrammerSpiDebugger>() is { CanDebugSpi: true } spi)
            {
                byte[] id = await spi.ExecuteSpiTransferAsync(SpiTransferKind.CommandRead, [0x9F, 0], 3,
                    new SpiDebugSettings(Clock: _spiFrequency.Selector), token);
                Log($"SPI NAND ID：{Convert.ToHexString(id)}。");
                if (DetectionMatches("SPI NAND", id).Length > 0) { identifiedBus = "SPI NAND"; identifiedId = id; }
            }
            if (_programmers.RequiresCleanup || _programmers.Current?.SessionId != session.SessionId)
                throw new InvalidOperationException("检测期间设备会话已变更。");
        }, logErrorsOnly: true);
        if (!completed) return;
        if (identifiedBus is not null) { ApplyDetection(identifiedBus, identifiedId); return; }

        (DetectionOptions Option, string Bus, string Action, ProgrammerFunctions Function)[] choices =
        [
            (DetectionOptions.I2cPassive, "I2C EEPROM", "Passive", ProgrammerFunctions.I2c),
            (DetectionOptions.MicrowirePassive, "Microwire", "Passive", ProgrammerFunctions.Gpio),
            (DetectionOptions.EepromPassive, "SPI EEPROM", "Passive", ProgrammerFunctions.Spi),
            (DetectionOptions.Avr, "AVR", "AVR", ProgrammerFunctions.Spi),
            (DetectionOptions.Mcu, "MCU", "MCU", ProgrammerFunctions.Gpio),
            (DetectionOptions.Kb90, "SPI EC", "KB90", ProgrammerFunctions.Spi)
        ];
        foreach (var choice in choices)
        {
            if (!_detectionOptions.HasFlag(choice.Option) || !session.Device.Functions.HasFlag(choice.Function)) continue;
            bool? found = await StartDetectionAsync(choice.Action, choice.Bus);
            if (found is null) return;
            if (found == true)
            {
                DetectionOptions active = choice.Bus switch
                {
                    "I2C EEPROM" => DetectionOptions.I2cActive, "SPI EEPROM" => DetectionOptions.EepromActive,
                    "Microwire" => DetectionOptions.MicrowireActive, _ => DetectionOptions.None
                };
                if (active != DetectionOptions.None && _detectionOptions.HasFlag(active) && ChipList.SelectedItem is ChipEntry)
                    await StartDetectionAsync("Active", choice.Bus);
                return;
            }
        }
        string selectedBus = BusList.SelectedItem as string ?? "";
        DetectionOptions selectedActive = selectedBus switch
        {
            "I2C EEPROM" => DetectionOptions.I2cActive, "SPI EEPROM" => DetectionOptions.EepromActive,
            "Microwire" => DetectionOptions.MicrowireActive, _ => DetectionOptions.None
        };
        if (selectedActive != DetectionOptions.None && _detectionOptions.HasFlag(selectedActive))
        { await StartDetectionAsync("Active", selectedBus); return; }
        Log("未检测到芯片。");
    }

    private ChipEntry[] DetectionMatches(string bus, byte[] id)
        => id.Length == 0 || id.All(value => value == 0) || id.All(value => value == 255) ? [] :
            _catalog?.SelectableChips.Where(chip => chip.TypeName == bus && chip.HasExactIdMatch(id)).ToArray() ?? [];

    private void ApplyDetection(string bus, byte[]? id = null, long? capacity = null)
    {
        ChipEntry? previous = ChipList.SelectedItem as ChipEntry;
        ChipEntry[] matches = id is not null ? DetectionMatches(bus, id) :
            _catalog?.SelectableChips.Where(chip => chip.TypeName == bus &&
                (capacity is null || chip.CapacityBytes == capacity) &&
                (bus == "I2C EEPROM" ? chip.I2cEepromProtocol is not null : !chip.IsImported)).ToArray() ?? [];
        BusList.SelectedItem = bus;
        ChipList.SelectedItem = previous is not null && previous.TypeName == bus &&
            (id is null && capacity is null || matches.Contains(previous)) ? previous : null;
        if (matches.Length == 1) SelectChip(matches[0]);
        else if (matches.Length > 1) ShowChipSearch(id, matches);
        Log($"检测类型：{bus}。" + (ChipList.SelectedItem is ChipEntry chip ? $"芯片：{chip.Model}。" : "请选择芯片型号。"));
    }

    private async Task<bool?> StartDetectionAsync(string action, string bus)
    {
        ProgrammerFunctions? function = action == "MCU" ? ProgrammerFunctions.Gpio : null;
        if (!CanStartProgrammerOperation(bus, requireChip: action == "Active", requiredFunction: function, requireSelectedBus: action == "Active")) return null;
        ProgrammerConnection session = _programmers.Current!;
        ChipCatalog? catalog = _catalog;
        try
        {
            if (action == "Active" && ReadOnlyCheck.IsChecked == true)
                throw new InvalidOperationException("只读模式禁止主动检测写入。");
            MicrowirePins? pins = bus == "Microwire" ? SelectedMicrowirePins() : null;
            ChipEntry? chip = ChipList.SelectedItem as ChipEntry;
            if (action == "Active" && ShowOperationMessage($"芯片：{chip!.Model}\n将按所选地址格式临时写入并恢复芯片前部数据。断电或接线错误可能损坏数据。\n确认地址格式、接线及电压正确后开始？",
                    "主动检测", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return null;
            bool detected = true, cancelled = false, started = false, cleanupFailed = false;
            byte[]? detectedId = null;
            long? detectedCapacity = null;
            bool completed = await ExecuteAsync("芯片检测中…", async token =>
            {
                started = true;
                try
                {
                    if (action is "MCU" or "AVR")
                    {
                        var controller = RequireActiveDebugger<IProgrammerControllerDetector>(session.SessionId);
                        byte[] id = action == "AVR" ? await controller.DetectAvrAsync(token) : await controller.DetectMcuAsync(token);
                        detectedId = id;
                        Log($"{(action == "AVR" ? "AVR" : "N76E")} ID：{Convert.ToHexString(id)}。");
                    }
                    else if (action == "KB90")
                    {
                        byte[] id = await ControllerDetection.DetectKb90Async(RequireActiveDebugger<IProgrammerSpiDebugger>(session.SessionId), token);
                        detectedId = id;
                        Log($"KB90xx ID：{Convert.ToHexString(id)}。");
                    }
                    else if (action == "Active")
                    {
                        string backup = Path.Combine(Path.GetTempPath(), $"FlashProgrammer-EEPROM-{Guid.NewGuid():N}.bin");
                        async Task SaveBackup(byte[] bytes, CancellationToken cancellation)
                        {
                            await using var file = new FileStream(backup, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
                            await file.WriteAsync(bytes, cancellation);
                            file.Flush(flushToDisk: true);
                            Log($"检测备份：{backup}；芯片 {chip!.Model}，地址 0，{bytes.Length} 字节。");
                        }
                        EepromGeometry geometry;
                        if (bus == "I2C EEPROM")
                        {
                            I2cEepromProgramProfile profile = I2cEepromProgramProfile.FromCatalog(catalog!, chip!, _i2cFrequency.Hertz, deviceAddress7Bit: SelectedI2cAddress());
                            byte addressPins = await ResolveEepromAddressPinsAsync(I2cEepromReadProfile.FromCatalog(catalog!, chip!, _i2cFrequency.Hertz, deviceAddress7Bit: SelectedI2cAddress()), session.SessionId, token);
                            geometry = await EepromDetection.DetectI2cActiveAsync(profile, addressPins,
                                RequireActiveDebugger<IProgrammerI2cDebugger>(session.SessionId),
                                RequireActiveDebugger<IProgrammerI2cAddressProbe>(session.SessionId), SaveBackup, true, token);
                        }
                        else if (bus == "SPI EEPROM")
                            geometry = await EepromDetection.DetectSpiActiveAsync(SpiEepromProfile.FromCatalog(catalog!, chip!, _spiFrequency.Hertz),
                                RequireActiveDebugger<IProgrammerSpiDebugger>(session.SessionId), SaveBackup, true, token);
                        else if (bus == "Microwire")
                        {
                            MicrowireProfile profile = MicrowireProfile.FromCatalog(catalog!, chip!);
                            var gpio = RequireActiveDebugger<IProgrammerGpioTransaction>(session.SessionId);
                            geometry = await EepromDetection.DetectActiveAsync(profile.CapacityBytes, 2, 2,
                                async (address, count, cancellation) =>
                                {
                                    using var data = new MemoryStream();
                                    await MicrowireProgrammer.ReadAsync(profile, pins!, address, count, data, gpio, token: cancellation);
                                    return data.ToArray();
                                }, async (address, bytes, cancellation) =>
                                {
                                    using var data = new MemoryStream(bytes, writable: false);
                                    await MicrowireProgrammer.ProgramAsync(profile, pins!, address, data, 0, bytes.Length, gpio, token: cancellation);
                                }, SaveBackup, true, token);
                        }
                        else throw new NotSupportedException("主动检测适用于 I2C EEPROM、SPI EEPROM 和 Microwire。");
                        detectedCapacity = geometry.CapacityBytes;
                        Log($"{bus}：容量{(geometry.CapacityBytes is null ? "至少 " : " ")}{geometry.CapacityBytes ?? geometry.MinimumCapacityBytes:N0} 字节；{(bus == "Microwire" ? "字长 " : geometry.PageSizeIsLowerBound ? "页大小至少 " : "页大小 ")}{geometry.PageBytes} 字节；原数据已恢复并校验。");
                    }
                    else if (bus == "I2C EEPROM")
                    {
                        byte[] addresses = await EepromDetection.DetectI2cAsync(RequireActiveDebugger<IProgrammerI2cAddressProbe>(session.SessionId), token, SelectedI2cSpeed());
                        detected = addresses.Length > 0;
                        if (detected) _detectedI2c = (session.SessionId, addresses);
                        Log(addresses.Length == 0 ? "I2C EEPROM：未收到 ACK。" : $"I2C EEPROM 地址：{string.Join(", ", addresses.Select(address => $"0x{address:X2}"))}。");
                    }
                    else if (bus == "SPI EEPROM")
                    {
                        byte status = await EepromDetection.DetectSpiAsync(RequireActiveDebugger<IProgrammerSpiDebugger>(session.SessionId), token, _spiFrequency.Selector);
                        Log($"SPI EEPROM：WEL 响应正常，SREG={status:X2}。");
                    }
                    else if (bus == "Microwire")
                    {
                        int bits = await MicrowireProgrammer.DetectAddressBitsAsync(pins!, RequireActiveDebugger<IProgrammerGpioTransaction>(session.SessionId), token);
                        Log($"Microwire：{bits} 位字地址；x8 容量 {1 << bits:N0} 字节，x16 容量 {2 << bits:N0} 字节。");
                    }
                    else throw new NotSupportedException("当前类型未提供检测协议。");
                    if (_programmers.Current?.SessionId != session.SessionId) throw new InvalidOperationException("检测期间设备会话已变更。");
                }
                catch (OperationCanceledException) { cancelled = true; throw; }
                catch (AggregateException) { cleanupFailed = true; throw; }
            }, logErrorsOnly: true);
            if (!started || cancelled || cleanupFailed || _programmers.RequiresCleanup || _programmers.Current?.SessionId != session.SessionId) return null;
            if (!completed || !detected) return false;
            ApplyDetection(bus, detectedId, detectedCapacity);
            return true;
        }
        catch (Exception error) { Log("检测未完成：" + error.Message); ShowOperationMessage(error.Message, "芯片检测", MessageBoxButton.OK, MessageBoxImage.Warning); }
        return false;
    }
}
