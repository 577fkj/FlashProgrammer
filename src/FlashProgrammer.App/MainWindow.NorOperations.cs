using System.Windows;
using System.Windows.Controls;
using FlashProgrammer.Chips;
using FlashProgrammer.Core.Programmers;

namespace FlashProgrammer.App;

public partial class MainWindow
{
    private void RefreshNorStatusControls()
    {
        string? bus = BusList.SelectedItem as string;
        StatusDefinitionItem.IsEnabled = !_busy && ChipList.SelectedItem is ChipEntry { StatusRegisters: not null };
        bool writable = ReadOnlyCheck.IsChecked != true;
        foreach (MenuItem item in new[] { NorReadStatusItem, NorWriteStatusItem })
            item.Visibility = bus == "SPI NOR" ? Visibility.Visible : Visibility.Collapsed;
        foreach (MenuItem item in new[] { NandReadProtectionButton, NandWriteStatusItem })
            item.Visibility = bus == "SPI NAND" ? Visibility.Visible : Visibility.Collapsed;
        foreach (MenuItem item in new[] { SerialReadStatusButton, SerialWriteStatusItem })
            item.Visibility = bus == "SPI EEPROM" ? Visibility.Visible : Visibility.Collapsed;
        NandProtectButton.IsEnabled &= writable;
        NandUnprotectButton.IsEnabled &= writable;
        SerialProtectButton.IsEnabled &= writable;
        SerialUnprotectButton.IsEnabled &= writable;
        NandWriteStatusItem.IsEnabled = NandProtectButton.IsEnabled || NandUnprotectButton.IsEnabled;
        SerialWriteStatusItem.IsEnabled = SerialProtectButton.IsEnabled || SerialUnprotectButton.IsEnabled;
        NandStatusValueItem.Visibility = bus == "SPI NAND" && NandReadProtectionButton.IsEnabled && NandProtectionOutput.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        SerialStatusValueItem.Visibility = bus == "SPI EEPROM" && SerialReadStatusButton.IsEnabled && SerialStatusOutput.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        NorReadStatusItem.IsEnabled = NorWriteStatusItem.IsEnabled = false;
        if (!_busy && _hardwareEnabled && bus == "SPI NOR" && _catalog is { } catalog &&
            ChipList.SelectedItem is ChipEntry chip && GetActiveDebugger<IProgrammerSpiDebugger>() is { CanDebugSpi: true })
        {
            try
            {
                NorStatusProfile status = NorStatusProfile.FromCatalog(catalog, chip, _spiFrequency.Hertz);
                NorReadStatusItem.IsEnabled = true;
                NorWriteStatusItem.IsEnabled = writable && status.CanWriteProtection;
            }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or InvalidOperationException) { }
        }
        StatusRegisterButton.Visibility = StatusRegisterMenuButton.Visibility =
            bus is "SPI NOR" or "SPI NAND" or "SPI EEPROM" ? Visibility.Visible : Visibility.Collapsed;
        StatusRegisterButton.IsEnabled = bus switch
        {
            "SPI NOR" => NorWriteStatusItem.IsEnabled,
            "SPI NAND" => NandReadProtectionButton.IsEnabled,
            "SPI EEPROM" => SerialReadStatusButton.IsEnabled,
            _ => false
        };
        StatusRegisterMenuButton.IsEnabled = bus switch
        {
            "SPI NOR" => NorReadStatusItem.IsEnabled,
            "SPI NAND" => NandReadProtectionButton.IsEnabled,
            "SPI EEPROM" => SerialReadStatusButton.IsEnabled,
            _ => false
        };
        StatusRegisterMenuButton.IsEnabled |= StatusDefinitionItem.IsEnabled;
        string action = bus == "SPI NOR" ? "解除写保护" : "读 SREG";
        StatusRegisterButton.ToolTip = action;
        System.Windows.Automation.AutomationProperties.SetName(StatusRegisterButton, action);
        if (StatusRegisterButton.Visibility != Visibility.Visible) StatusRegisterButton.ContextMenu!.IsOpen = false;
    }

    private void ChipStatus_Click(object sender, RoutedEventArgs e)
    {
        if (!StatusRegisterButton.IsEnabled) return;
        switch (BusList.SelectedItem as string)
        {
            case "SPI NOR": NorUnlock_Click(sender, e); break;
            case "SPI NAND": NandDiagnostic_Click(NandReadProtectionButton, e); break;
            case "SPI EEPROM": SerialStatus_Click(SerialReadStatusButton, e); break;
        }
    }

    private async void NorStatus_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || !_hardwareEnabled || sender is not MenuItem { Tag: string action } ||
            (action == "Read" && !NorReadStatusItem.IsEnabled) || (action == "Write" && !NorWriteStatusItem.IsEnabled) ||
            _programmers.Current is not { } session || _catalog is not { } catalog || ChipList.SelectedItem is not ChipEntry chip) return;
        try
        {
            NorStatusProfile profile = NorStatusProfile.FromCatalog(catalog, chip, _spiFrequency.Hertz);
            if (action == "Write")
            {
                if (!profile.CanWriteProtection) throw new InvalidOperationException(chip.WriteBlockedReason);
                var editor = new NorStatusEditorWindow(profile, chip.Model,
                    (manualConfirmed, token) => NorStatusRegisters.ReadAsync(profile,
                        RequireActiveDebugger<IProgrammerSpiDebugger>(session.SessionId), token, manualTargetConfirmed: manualConfirmed),
                    (expected, desired, confirmed, token) => NorStatusRegisters.WriteAsync(profile, expected, desired, confirmed,
                        RequireActiveDebugger<IProgrammerSpiDebugger>(session.SessionId), token, profile.EditorProtocol.ManualTargetConfirmation),
                    message => Log(message),
                    text => ShowOperationMessage(text,
                        "确认 SREG 写入", MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes,
                    text => ShowOperationMessage(text, "禁止的 SREG 组合", MessageBoxButton.OK, MessageBoxImage.Warning))
                { Owner = this };
                bool resumeDiscovery = _discoveryTimer.IsEnabled;
                await StopDiscoveryAsync();
                try
                {
                    _norStatusEditorOpenedForCheck?.Invoke(editor);
                    editor.ShowDialog();
                }
                finally
                {
                    if (resumeDiscovery && _hardwareEnabled && !_closing)
                    {
                        await DiscoverAsync(true);
                        _discoveryTimer.Start();
                    }
                }
                return;
            }
            if (action != "Read") return;
            await ExecuteAsync("NOR 状态寄存器…", async token =>
            {
                var spi = RequireActiveDebugger<IProgrammerSpiDebugger>(session.SessionId);
                NorStatusSnapshot status = await NorStatusRegisters.ReadAsync(profile, spi, token,
                    manualTargetConfirmed: true);
                _ = RequireActiveDebugger<IProgrammerSpiDebugger>(session.SessionId);
                Log($"NOR SREG {chip.Model}：{FormatStatusRegisters(profile, status)}" +
                    (profile.EditorProtocol.Strategy == "catalog-status-v1" ? "。" : "；" +
                        (status.IsAllProtected ? "整片保护" : status.IsUnprotected ? "无区域保护" : "部分或独立保护")));
            });
        }
        catch (Exception error) { ShowOperationMessage(error.Message, "NOR 状态未完成", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private async void NorUnlock_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || !_hardwareEnabled || ReadOnlyCheck.IsChecked == true || !StatusRegisterButton.IsEnabled || BusList.SelectedItem as string != "SPI NOR" || _programmers.Current is not { } session ||
            _catalog is not { } catalog || ChipList.SelectedItem is not ChipEntry chip) return;
        try
        {
            NorStatusProfile profile = NorStatusProfile.FromCatalog(catalog, chip, _spiFrequency.Hertz);
            if (!profile.CanWriteProtection) throw new InvalidOperationException(chip.WriteBlockedReason);
            await ExecuteAsync("NOR 写保护解除…", async token =>
            {
                var spi = RequireActiveDebugger<IProgrammerSpiDebugger>(session.SessionId);
                await SetNorProtectionAsync(profile, spi, false, token);
            });
        }
        catch (Exception error) { ShowOperationMessage(error.Message, "NOR 写保护未完成", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private MenuItem[] NorFlowItems => [NorFlowUnlockItem, NorFlowEraseItem, NorFlowBlankItem,
        NorFlowWriteItem, NorFlowVerifyItem, NorFlowProtectItem];

    private async Task SetNorProtectionAsync(NorStatusProfile profile, IProgrammerSpiDebugger spi, bool protect, CancellationToken token)
    {
        NorStatusSnapshot before = await NorStatusRegisters.ReadAsync(profile, spi, token, manualTargetConfirmed: true);
        byte sr1 = before.Sr1, sr2 = before.Sr2, sr3 = before.Sr3;
        foreach (NorStatusFieldDescriptor field in profile.Registers.SelectMany(register => register.Fields)
                     .Where(field => field.Editable && (field.Key is "BP" or "CMP")))
        {
            byte value = protect && field.Key == "BP" ? field.Mask : (byte)0;
            if (field.RegisterIndex == 0) sr1 = (byte)((sr1 & ~field.Mask) | value);
            else if (field.RegisterIndex == 1) sr2 = (byte)((sr2 & ~field.Mask) | value);
            else if (field.RegisterIndex == 2) sr3 = (byte)((sr3 & ~field.Mask) | value);
        }
        var desired = new NorStatusSnapshot(sr1, sr2, sr3);
        NorStatusSnapshot status = await NorStatusRegisters.WriteAsync(profile, before, desired, true,
            spi, token, manualTargetConfirmed: true);
        Log($"NOR 写保护已{(protect ? "开启" : "关闭")}：{FormatStatusRegisters(profile, status)}。");
    }

    private async void WriteNor_Click(object sender, RoutedEventArgs e)
    {
        bool unlock = Selected(NorFlowUnlockItem), erase = Selected(NorFlowEraseItem),
            blank = Selected(NorFlowBlankItem), write = Selected(NorFlowWriteItem), verify = Selected(NorFlowVerifyItem),
            protect = Selected(NorFlowProtectItem);
        if (!CanStartProgrammerOperation("SPI NOR", requireDocument: write || verify)) return;
        if (!unlock && !erase && !blank && !write && !verify && !protect) { Log("操作未执行：请选择写入流程。"); return; }
        if (ReadOnlyCheck.IsChecked == true && (unlock || erase || write || protect)) { Log("操作未执行：只读模式禁止修改写保护、清空和编程。"); return; }
        ProgrammerConnection session = _programmers.Current!;
        ChipCatalog catalog = _catalog!;
        ChipEntry chip = (ChipEntry)ChipList.SelectedItem;
        DocumentTab? tab = Current;
        ProgramFlowButton.ContextMenu!.IsOpen = false;
        await ExecuteAsync("NOR 流程准备中…", async token =>
        {
            long capacity = SelectedChipCapacityBytes(chip);
            long length = capacity;
            if (write || verify) RequireWholeChipDocument(capacity);
            NorReadPlan? plan = write || verify ? CreateNorReadPlan(catalog, chip, 0, length, capacity, _spiFrequency.Hertz) : null;
            NorReadPlan? wholeChip = blank ? CreateNorReadPlan(catalog, chip, 0, capacity, capacity, _spiFrequency.Hertz) : null;
            NorProgramProfile? program = erase || write ? NorProgramProfile.FromCatalog(catalog, chip, _spiFrequency.Hertz) : null;
            NorStatusProfile? status = unlock || protect ? NorStatusProfile.FromCatalog(catalog, chip, _spiFrequency.Hertz) : null;
            if ((unlock || protect) && !status!.CanWriteProtection) throw new InvalidOperationException(chip.WriteBlockedReason);
            if ((unlock || erase || write || protect) && capacity != chip.CapacityBytes) throw new InvalidOperationException("芯片容量与当前配置不一致。");
            if (write && tab!.Editor.ReadOnlyMode) throw new InvalidOperationException("当前文档为只读模式。");
            var spi = RequireActiveDebugger<IProgrammerSpiDebugger>(session.SessionId);
            var reader = erase || blank || write || verify ? RequireActiveDebugger<IProgrammerNorMemoryReader>(session.SessionId) : null;
            if (!spi.CanDebugSpi || reader is { CanReadNorMemory: false }) throw new NotSupportedException("当前设备未提供 NOR 操作所需的 SPI 和读取能力。");
            using FrozenNorReference? frozen = write || verify ? await FreezeNorReferenceAsync(tab!, 0, length, token) : null;
            string stages = string.Join(" → ", NorFlowItems.Where(Selected).Select(item => item.Header));
            if ((erase || write) && ShowOperationMessage($"芯片：{chip.Manufacturer} {chip.Model}\n芯片容量：{capacity:N0} 字节\n文件长度：{frozen?.Stream.Length ?? 0:N0} 字节\n流程：{stages}\n\n确认{(erase && write ? "整片擦除并写入" : erase ? "整片擦除" : "写入")}？",
                    "确认 NOR 流程", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
            if (erase || write)
            {
                byte[] id = await _programmers.ReadNorJedecIdAsync(token, expectedSessionId: session.SessionId);
                if (!chip.HasExactIdMatch(id)) throw new System.IO.IOException("当前芯片 ID 与所选配置不匹配。");
            }
            BusyProgress.IsIndeterminate = false; BusyProgress.Maximum = length; BusyProgress.Value = 0;
            try
            {
                if (unlock)
                {
                    Log($"NOR 流程：{NorFlowUnlockItem.Header}");
                    await SetNorProtectionAsync(status!, spi, false, token);
                }
                if (erase)
                {
                    Log($"NOR 流程：{NorFlowEraseItem.Header}");
                    await NorProgrammer.EraseAsync(program!, 0, capacity, program!.EraseOperations.MaxBy(item => item.SizeBytes)!,
                        spi, reader!, CreateNorProgress(capacity, "NOR 擦除", token), token);
                }
                if (blank)
                {
                    Log("NOR 流程：查空");
                    NorRangeCheckResult result = await _programmers.CheckNorErasedAsync(session.SessionId, wholeChip!, false,
                        CreateNorProgress(capacity, "NOR 查空", token), token);
                    if (!result.IsComplete || result.DifferenceCount != 0) throw new System.IO.IOException($"NOR 查空失败：发现 {result.DifferenceCount:N0} 个非 FF 字节。");
                    Log($"NOR 查空通过：{capacity:N0} 字节。");
                }
                if (write)
                {
                    Log($"NOR 流程：{NorFlowWriteItem.Header}");
                    await NorProgrammer.ProgramAsync(program!, 0, frozen!.Stream, 0, length,
                        spi, reader!, CreateNorProgress(length, "NOR 写入", token), token);
                }
                if (verify)
                {
                    Log("NOR 流程：校验");
                    NorRangeCheckResult result = await _programmers.VerifyNorAsync(session.SessionId, plan!, frozen!.Stream, 0,
                        CreateNorProgress(length, "NOR 校验", token), token);
                    RecordNorReport("verification", session, plan!, result, result.IsComplete && result.DifferenceCount == 0 ? "match" : "mismatch", 0, frozen.Sha256);
                    if (!result.IsComplete || result.DifferenceCount != 0) throw new System.IO.IOException($"NOR 校验失败：差异 {result.DifferenceCount:N0} 字节。");
                    Log($"NOR 校验通过：{length:N0} 字节。");
                }
                if (protect)
                {
                    Log($"NOR 流程：{NorFlowProtectItem.Header}");
                    await SetNorProtectionAsync(status!, spi, true, token);
                }
                _ = RequireActiveDebugger<IProgrammerSpiDebugger>(session.SessionId);
                Log($"NOR 流程完成：{stages}；{length:N0} 字节。");
            }
            finally { BusyProgress.IsIndeterminate = true; BusyProgress.Value = 0; }
        });

        static bool Selected(MenuItem item) => item.Visibility == Visibility.Visible && item.IsChecked;
    }

    private static string FormatStatusRegisters(NorStatusProfile profile, NorStatusSnapshot status)
        => string.Join(" ", profile.Registers.Select(register =>
        {
            byte value = register.Index switch { 0 => status.Sr1, 1 => status.Sr2, 2 => status.Sr3, _ => 0 };
            return $"{register.Name}={Convert.ToString(value, 2).PadLeft(8, '0')} ({value:X2})";
        }));
}
