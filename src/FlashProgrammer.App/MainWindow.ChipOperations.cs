using System.IO;
using System.Windows;
using System.Windows.Controls;
using FlashProgrammer.Chips;
using FlashProgrammer.Core.Programmers;

namespace FlashProgrammer.App;

public partial class MainWindow
{
    private (bool Erase, bool Blank, bool Verify)? _nandFlowSelection;

    private void RefreshProgramFlow()
    {
        bool unlock = false, protect = false, erase = false, read = false, write = false;
        string? bus = BusList.SelectedItem as string;
        if (_catalog is { } catalog && ChipList.SelectedItem is ChipEntry chip)
        {
            switch (bus)
            {
                case "SPI NOR":
                    read = Supports(() => CreateNorReadPlan(catalog, chip, 0, chip.CapacityBytes, chip.CapacityBytes, _spiFrequency.Hertz));
                    write = erase = Supports(() => NorProgramProfile.FromCatalog(catalog, chip, _spiFrequency.Hertz));
                    unlock = Supports(() => NorStatusProfile.FromCatalog(catalog, chip, _spiFrequency.Hertz)) &&
                        NorStatusProfile.FromCatalog(catalog, chip, _spiFrequency.Hertz).Registers
                            .SelectMany(register => register.Fields).Any(field => field.Editable && field.Key == "BP");
                    protect = unlock;
                    break;
                case "I2C EEPROM":
                    read = Supports(() => I2cEepromReadProfile.FromCatalog(catalog, chip, _i2cFrequency.Hertz));
                    write = erase = Supports(() => I2cEepromProgramProfile.FromCatalog(catalog, chip, _i2cFrequency.Hertz));
                    break;
                case "SPI EEPROM":
                    read = Supports(() => SpiEepromProfile.FromCatalog(catalog, chip, _spiFrequency.Hertz));
                    write = erase = unlock = read && SpiEepromProfile.FromCatalog(catalog, chip, _spiFrequency.Hertz).CanWrite;
                    protect = unlock;
                    break;
                case "Microwire":
                    read = Supports(() => MicrowireProfile.FromCatalog(catalog, chip));
                    write = erase = read && MicrowireProfile.FromCatalog(catalog, chip).CanWrite;
                    break;
                case "SPI NAND":
                    read = Supports(() => SpiNandReadProfile.FromCatalog(catalog, chip, _spiFrequency.Hertz));
                    write = erase = unlock = Supports(() => SpiNandProgramProfile.FromCatalog(catalog, chip, _spiFrequency.Hertz));
                    protect = unlock;
                    break;
                case "I2C SPD":
                    unlock = chip.CanClearSpdProtection;
                    read = Supports(() => I2cEepromReadProfile.FromCatalog(catalog, chip, _i2cFrequency.Hertz));
                    write = erase = Supports(() => I2cEepromProgramProfile.FromCatalog(catalog, chip, _i2cFrequency.Hertz));
                    break;
                case "AVR":
                    read = write = erase = chip.AvrOptions is { EepromBytes: > 0 };
                    break;
                case "MCU":
                    read = write = erase = chip.McuOptions is not null;
                    break;
            }
        }
        bool required = bus == "SPI NAND" && write && NorFlowWriteItem.IsChecked;
        if (required)
        {
            _nandFlowSelection ??= (NorFlowEraseItem.IsChecked, NorFlowBlankItem.IsChecked, NorFlowVerifyItem.IsChecked);
            NorFlowEraseItem.IsChecked = NorFlowBlankItem.IsChecked = NorFlowVerifyItem.IsChecked = true;
        }
        else if (_nandFlowSelection is { } selection)
        {
            (NorFlowEraseItem.IsChecked, NorFlowBlankItem.IsChecked, NorFlowVerifyItem.IsChecked) = selection;
            _nandFlowSelection = null;
        }
        Show(NorFlowUnlockItem, unlock);
        Show(NorFlowProtectItem, protect);
        Show(NorFlowEraseItem, erase && (bus != "SPI NAND" || NandAreaInput.SelectedIndex != 1 || required));
        Show(NorFlowBlankItem, read && (bus != "SPI NAND" || NandAreaInput.SelectedIndex == 0 || required));
        Show(NorFlowWriteItem, write);
        Show(NorFlowVerifyItem, read && (bus != "SPI NAND" || NandAreaInput.SelectedIndex == 0 || required));
        foreach (MenuItem item in NorFlowItems)
            item.IsEnabled = !_busy && !(required && (item == NorFlowEraseItem || item == NorFlowBlankItem || item == NorFlowVerifyItem));
        ProgramFlowButton.Visibility = read || write || unlock ? Visibility.Visible : Visibility.Collapsed;
        if (ProgramFlowButton.Visibility != Visibility.Visible) ProgramFlowButton.ContextMenu!.IsOpen = false;

        static void Show(MenuItem item, bool visible) => item.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        static bool Supports(Func<object> profile)
        {
            try { _ = profile(); return true; }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or NotSupportedException or FormatException or OverflowException) { return false; }
        }
    }

    private void ProgramFlowSelection_Click(object sender, RoutedEventArgs e)
    {
        RefreshProgramFlow();
        SaveSettings();
    }

    private void NandArea_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsInitialized) RefreshNorButtons();
    }

    private async Task RunChipProgramFlowAsync()
    {
        string bus = BusList.SelectedItem as string ?? "";
        MenuItem[] stages = NorFlowItems.Where(item => item.Visibility == Visibility.Visible && item.IsChecked).ToArray();
        bool write = stages.Contains(NorFlowWriteItem);
        bool requireDocument = (stages.Contains(NorFlowVerifyItem) || write) && !(bus == "SPI NAND" && NandAreaInput.SelectedIndex == 1);
        if (!CanStartProgrammerOperation(bus, requireDocument: requireDocument)) return;
        if (stages.Length == 0) { Log("操作未执行：请选择写入流程。"); return; }
        if (ReadOnlyCheck.IsChecked == true && stages.Any(item => item == NorFlowUnlockItem || item == NorFlowProtectItem || item == NorFlowEraseItem || item == NorFlowWriteItem))
        { Log("操作未执行：只读模式禁止修改写保护、清空和编程。"); return; }
        Guid session = _programmers.Current!.SessionId;
        ChipEntry chip = (ChipEntry)ChipList.SelectedItem;
        try
        {
            if (SelectedChipCapacityDiffers(chip)) throw new InvalidOperationException("芯片容量与当前配置不一致。");
            if (requireDocument && bus is not ("AVR" or "MCU")) RequireWholeChipDocument(bus == "SPI NAND" && NandAreaInput.SelectedIndex == 2 ? CreateNandLogicalPlan().Length : chip.CapacityBytes);
            if (write && requireDocument && Current!.Editor.ReadOnlyMode) throw new InvalidOperationException("当前文档为只读模式。");
            if (bus == "SPI NAND" && (write || stages.Contains(NorFlowEraseItem)))
            {
                SpiNandProgramProfile profile = SpiNandProgramProfile.FromCatalog(_catalog!, chip, _spiFrequency.Hertz);
                if (!NandMapMatches(profile, _programmers.Current!, _nandMap?.TargetLabel ?? ""))
                    throw new InvalidOperationException("坏块图与当前设备或芯片配置不匹配。");
                if (NandAreaInput.SelectedIndex == 2) _ = CreateNandLogicalPlan();
                else _ = SpiNandOperationPlan.CreateErase(profile, _nandMap!, NandDeviceBinding(_programmers.Current!),
                    _nandMap!.TargetLabel, 0, profile.CapacityBytes, true);
                if (write && NandAreaInput.SelectedIndex == 1 && (_nandRawImagePath is not { } path ||
                    new FileInfo(path).Length != checked(profile.CapacityBytes / profile.PageBytes * (profile.PageBytes + profile.Protocol.OobBytes))))
                    throw new InvalidOperationException("请选择长度匹配的 Raw 文件。");
            }
        }
        catch (Exception error) { Log("写入流程未执行：" + error.Message); return; }
        ProgramFlowButton.ContextMenu!.IsOpen = false;
        foreach (MenuItem stage in stages)
        {
            if (_programmers.Current?.SessionId != session || ChipList.SelectedItem != chip || BusList.SelectedItem as string != bus)
            { Log("写入流程已停止：设备或芯片配置已变更。"); return; }
            // NAND programming includes erase, blank checking and per-page verification in one operation.
            if (bus == "SPI NAND" && write && (stage == NorFlowEraseItem || stage == NorFlowBlankItem || stage == NorFlowVerifyItem)) continue;
            Log($"{bus} 流程：{stage.Header}");
            bool completed;
            if (stage == NorFlowUnlockItem || stage == NorFlowProtectItem)
                completed = await SetChipProtectionAsync(stage == NorFlowProtectItem);
            else
            {
                string action = stage == NorFlowEraseItem ? "Erase" : stage == NorFlowBlankItem ? "Blank" : stage == NorFlowWriteItem ? "Program" : "Verify";
                completed = bus switch
                {
                    "I2C EEPROM" or "I2C SPD" => action == "Program" ? await ProgramEepromAsync() : action == "Erase" ? await EepromClearAsync() : await EepromCheckAsync(action == "Verify"),
                    "SPI EEPROM" or "Microwire" => await SerialEepromActionAsync(action == "Erase" ? "Fill" : action),
                    "SPI NAND" when action == "Program" && NandAreaInput.SelectedIndex == 1 => await NandRawProgramAsync(),
                    "SPI NAND" when NandAreaInput.SelectedIndex == 2 => await NandLogicalActionAsync(action),
                    "SPI NAND" => await NandActionAsync(action),
                    "AVR" or "MCU" => await ControllerActionAsync(action),
                    _ => false
                };
            }
            if (!completed) return;
        }
        Log($"{bus} 流程完成：{string.Join(" → ", stages.Select(item => item.Header))}。");
    }

    private async Task<bool> SetChipProtectionAsync(bool protect)
    {
        ProgrammerConnection session = _programmers.Current!;
        ChipEntry chip = (ChipEntry)ChipList.SelectedItem;
        if (chip.TypeName == "I2C SPD") return !protect && await I2cProtectionAsync();
        return await ExecuteAsync(protect ? "开启写保护…" : "关闭写保护…", async token =>
        {
            var spi = RequireActiveDebugger<IProgrammerSpiDebugger>(session.SessionId);
            if (chip.TypeName == "SPI NAND")
            {
                SpiNandProgramProfile profile = SpiNandProgramProfile.FromCatalog(_catalog!, chip, _spiFrequency.Hertz);
                SpiNandProtectionState before = await SpiNandProtection.ReadAsync(profile.ReadProfile, spi, token);
                _nandProtection = null;
                SpiNandProtectionState after = await SpiNandProtection.SetAsync(profile,
                    protect ? SpiNandProtectionMode.All : SpiNandProtectionMode.None, before.Protection, true, spi, token);
                _nandProtection = (session.SessionId, profile.ChipKey, profile.CatalogSha256, after);
                NandProtectionOutput.Text = $"A0={after.Protection:X2} B0={after.Configuration:X2} C0={after.Status:X2}";
            }
            else
            {
                SpiEepromProfile profile = SpiEepromProfile.FromCatalog(_catalog!, chip, _spiFrequency.Hertz);
                byte before = await SpiEepromProgrammer.ReadStatusAsync(profile, spi, token);
                _serialStatus = null;
                byte after = await SpiEepromProgrammer.SetProtectionAsync(profile,
                    protect ? SpiEepromProtectionMode.All : SpiEepromProtectionMode.None, before, true, spi, token);
                _serialStatus = (session.SessionId, profile.ChipKey, profile.CatalogSha256, after);
                SerialStatusOutput.Text = $"SR={after:X2}";
            }
            _ = RequireActiveDebugger<IProgrammerSpiDebugger>(session.SessionId);
        });
    }

    private void RequireWholeChipDocument(long capacity)
    {
        if (Current is not { } tab || tab.Document.Length != capacity)
            throw new InvalidOperationException($"整片操作要求文件长度为 {capacity:N0} 字节。");
    }

    private async void ChipOperation_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || sender is not FrameworkElement { Tag: string action }) return;
        if (ReadOnlyCheck.IsChecked == true && action == "Erase")
        { Log("操作未执行：只读模式禁止写入和擦除。"); return; }
        if (action == "Program" && BusList.SelectedItem as string != "SPI NOR")
        { await RunChipProgramFlowAsync(); return; }
        var command = new System.Windows.Controls.MenuItem { Tag = action };
        switch (BusList.SelectedItem as string)
        {
            case "SPI NOR":
                switch (action)
                {
                    case "Read": ReadNor_Click(sender, e); break;
                    case "Program": WriteNor_Click(sender, e); break;
                    case "Erase": EraseNor_Click(sender, e); break;
                    case "Verify": VerifyNor_Click(sender, e); break;
                    case "Blank": BlankCheckNor_Click(sender, e); break;
                }
                break;
            case "I2C EEPROM":
            case "I2C SPD":
                switch (action)
                {
                    case "Read": ReadEeprom_Click(sender, e); break;
                    case "Program": ProgramEeprom_Click(sender, e); break;
                    case "Erase": EepromClear_Click(sender, e); break;
                    default: EepromCheck_Click(command, e); break;
                }
                break;
            case "SPI EEPROM":
            case "Microwire":
                command.Tag = action == "Erase" ? "Fill" : action;
                SerialEepromAction_Click(command, e);
                break;
            case "SPI NAND":
                int area = NandAreaInput.SelectedIndex;
                if (action is "Verify" or "Blank" && area != 0) Log("当前区域尚未实现独立校验和查空。");
                else if (action == "Read")
                {
                    if (area == 0) ReadNand_Click(sender, e);
                    else { command.Tag = area == 1 ? "Pages" : "Logical"; NandDiagnostic_Click(command, e); }
                }
                else if (action == "Program" && area == 1) NandRawProgram_Click(sender, e);
                else if (area == 2) NandLogicalAction_Click(command, e);
                else NandAction_Click(command, e);
                break;
            case "AVR":
            case "MCU":
                await ControllerActionAsync(action);
                break;
            default: Log("当前类型尚未实现存储区操作。"); break;
        }
    }
}
