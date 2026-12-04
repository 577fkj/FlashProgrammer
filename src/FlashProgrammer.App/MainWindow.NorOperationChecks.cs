using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using FlashProgrammer.Chips;
using FlashProgrammer.Core.Documents;
using FlashProgrammer.Core.Programmers;

namespace FlashProgrammer.App;

public partial class MainWindow
{
    private async Task RunNorOperationUiChecksAsync(UiCheckBackend backend, string resultDirectory)
    {
        ChipCatalog originalCatalog = _catalog!;
        DocumentTab? originalTab = Current;
        JsonNode root = JsonNode.Parse(await File.ReadAllTextAsync(originalCatalog.FilePath))!;
        JsonNode entry = root["chips"]!.AsArray().First(chip => chip!["bus"]!.GetValue<string>() == "SPI_NOR")!;
        JsonNode manualW25Entry = root["chips"]!.AsArray().Single(chip => chip!["model"]!.GetValue<string>() == "W25Q32BV")!;
        string path = Path.Combine(Path.GetTempPath(), $"ui-nor-operations-{Guid.NewGuid():N}.json");
        await File.WriteAllTextAsync(path, root.ToJsonString());
        byte[] memory = Enumerable.Repeat((byte)0xFF, 0x20000).ToArray();
        byte sr1 = 0, sr2 = 2, sr3 = 0x60;
        bool volatileEnabled = false;
        byte[] statusId = [0xEF, 0x40, 0x17];
        int eraseCount = 0;
        backend.ReadByte = address => memory[address];
        backend.SpiTransferOverride = (kind, output, count, token) =>
        {
            token.ThrowIfCancellationRequested();
            byte[] result = [];
            int Address() => output[1] << 16 | output[2] << 8 | output[3];
            switch (output[0])
            {
                case 0x9F: result = statusId.ToArray(); break;
                case 0x05: result = [sr1]; break;
                case 0x35: result = [sr2]; break;
                case 0x15: result = [sr3]; break;
                case 0x50: volatileEnabled = true; break;
                case 0x01:
                    if (statusId[2] == 0x16)
                    {
                        Check((sr1 & 3) == 2 && output.Length == 3, "W25Q32BV status writes require WREN and write both status registers");
                        sr1 = output[1]; sr2 = output[2];
                    }
                    else
                    {
                        Check(volatileEnabled && output.Length == 3, "NOR UI protection uses the combined volatile transaction");
                        sr1 = output[1]; sr2 = output[2]; volatileEnabled = false;
                    }
                    break;
                case 0x06: sr1 |= 2; break;
                case 0x04: sr1 &= 0xFD; break;
                case 0x20:
                case 0xD8:
                    Check((sr1 & 3) == 2, "NOR UI erase requires WEL");
                    Array.Fill(memory, (byte)0xFF, Address(), output[0] == 0x20 ? 4096 : 65536); sr1 &= 0xFD; eraseCount++; break;
                case 0x02:
                    Check((sr1 & 3) == 2, "NOR UI program requires WEL");
                    for (int i = 4; i < output.Length; i++) memory[Address() + i - 4] &= output[i];
                    sr1 &= 0xFD; break;
                default: throw new IOException($"Unexpected NOR UI command {output[0]:X2}.");
            }
            if (kind == SpiTransferKind.FullDuplex)
            {
                byte[] frame = Enumerable.Repeat((byte)0xFF, output.Length).ToArray();
                result.CopyTo(frame, frame.Length - result.Length);
                result = frame;
            }
            return Task.FromResult(result);
        };
        try
        {
            _catalog = ChipCatalog.Load(path); BusList.SelectedItem = "SPI NOR"; RefreshChipSelection();
            Attach(await BufferDocument.CreateAsync(memory.Length, 0xA5));
            DocumentTab image = Current!;
            Check(WriteButton.IsEnabled && EraseButton.IsEnabled && NorFlowWriteItem.IsEnabled && NorWriteStatusItem.IsEnabled,
                "supported NOR profiles enable programming and status controls");
            backend.IdentificationCount = 0;
            int statusDialogs = 0;
            _messageBoxOverride = (_, _, _, _) => { statusDialogs++; return MessageBoxResult.Yes; };
            NorReadStatusItem.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent)); await WaitForUiActionAsync(this);
            StatusRegisterButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); await WaitForUiActionAsync(this);
            Check(sr1 == 0 && sr2 == 2 && sr3 == 0x60 && backend.IdentificationCount == 0 && statusDialogs == 0,
                "default status button fresh-reads, clears BP/CMP, preserves unrelated fields and verifies without prior ID read");

            ChipEntry supportedStatusChip = (ChipEntry)ChipList.SelectedItem;
            ChipEntry manualIdOnlyChip = _catalog!.Chips.Single(chip => chip.Model == "W25Q32BV");
            ChipList.SelectedItem = manualIdOnlyChip;
            RefreshNorButtons();
            NorStatusProfile q32Profile = NorStatusProfile.FromCatalog(_catalog!, manualIdOnlyChip);
            IProgrammerSpiDebugger? q32Debugger = GetActiveDebugger<IProgrammerSpiDebugger>();
            if (!StatusRegisterButton.IsEnabled || !StatusRegisterMenuButton.IsEnabled ||
                !NorReadStatusItem.IsEnabled || !NorWriteStatusItem.IsEnabled)
                throw new InvalidOperationException($"W25Q32BV status controls disabled: bus={BusList.SelectedItem}; selected={((ChipEntry)ChipList.SelectedItem).Model}; busy={_busy}; hardware={_hardwareEnabled}; session={_programmers.Current?.Device.Functions}; spi={q32Debugger?.CanDebugSpi}; writeAllowed={manualIdOnlyChip.WritesAllowed}; profileWrite={q32Profile.CanWriteProtection}.");
            Check(StatusRegisterButton.IsEnabled && StatusRegisterMenuButton.IsEnabled &&
                NorReadStatusItem.IsEnabled && NorWriteStatusItem.IsEnabled,
                "manual W25Q32BV profile enables its reviewed status-register controls");
            Check(q32Profile.EditorProtocol is { Strategy: "w25q32bv-status-v1", ManualTargetConfirmation: true,
                    RegisterCount: 2, VolatileWrite: false } &&
                q32Profile.Registers.Select(register => (register.Name, register.ReadOpcode, register.ReadOnlyMask,
                    register.EditableMask, register.OneTimeMask)).SequenceEqual(new[]
                    { ("SR1", (byte)0x05, (byte)0x03, (byte)0xFC, (byte)0), ("SR2", (byte)0x35, (byte)0x84, (byte)0x43, (byte)0x38) }) &&
                q32Profile.Registers[0].Fields.Select(field => field.Key).SequenceEqual(new[] { "SRP0", "SEC", "TB", "BP", "WEL", "BUSY" }) &&
                q32Profile.Registers[0].Fields.Where(field => field.Key is "WEL" or "BUSY")
                    .All(field => !field.Editable && field.RegisterIndex == 0) &&
                q32Profile.Registers[1].Fields.Select(field => field.Key).SequenceEqual(new[] { "SUS", "CMP", "LB", "QE", "SRP1" }) &&
                q32Profile.Registers[1].Fields.Single(field => field.Key == "LB") is { Editable: false, OneTimeProgrammable: true },
                "W25Q32BV uses independently declared SR1/SR2 field masks, including read-only and OTP fields");
            byte[] q32ExpectedId = statusId;
            statusId = [0xEF, 0x40, 0x16]; sr1 = 0xD8; sr2 = 0x62;
            int beforeQ32Read = backend.SpiRequests.Count;
            bool requiresMarking = false;
            try { await NorStatusRegisters.ReadAsync(q32Profile, backend, manualTargetConfirmed: false); }
            catch (InvalidOperationException) { requiresMarking = true; }
            Check(requiresMarking && backend.SpiRequests.Count == beforeQ32Read,
                "W25Q32BV status access requires exact manual marking confirmation before bus I/O");
            NorStatusSnapshot q32Before = await NorStatusRegisters.ReadAsync(q32Profile, backend, manualTargetConfirmed: true);
            Check(q32Before == new NorStatusSnapshot(0xD8, 0x62, 0) && backend.SpiRequests.Skip(beforeQ32Read).Any(request =>
                    request.Output == "9FFFFFFF" && request.Kind == SpiTransferKind.FullDuplex && request.InputLength == 4) &&
                backend.SpiRequests.Any(request => request.Output == "05FF" && request.Kind == SpiTransferKind.FullDuplex) &&
                backend.SpiRequests.Any(request => request.Output == "35FF" && request.Kind == SpiTransferKind.FullDuplex) &&
                backend.SpiRequests.Any(request => request.Output == "9FFFFFFF" && request.InputLength == 4),
                "W25Q32BV fresh read checks EF4016 and reads both declared registers");
            NorStatusSnapshot q32Desired = new(0xC0, 0x22, 0);
            NorStatusSnapshot q32Written = await NorStatusRegisters.WriteAsync(q32Profile, q32Before, q32Desired, true, backend,
                manualTargetConfirmed: true);
            bool otpBlocked = false;
            int requestsBeforeOtpReject = backend.SpiRequests.Count;
            try
            {
                await NorStatusRegisters.WriteAsync(q32Profile, q32Before, new NorStatusSnapshot(0xC0, 0x02, 0), true, backend,
                    manualTargetConfirmed: true);
            }
            catch (InvalidOperationException error) when (error.Message.Contains("one-time", StringComparison.Ordinal)) { otpBlocked = true; }
            Check(q32Written == q32Desired && sr1 == 0xC0 && sr2 == 0x22 &&
                backend.SpiRequests.Any(request => request.Output == "06") && otpBlocked && backend.SpiRequests.Count == requestsBeforeOtpReject,
                "W25Q32BV writes the two-byte WRSR payload after WREN, clears BP/CMP while preserving SEC/TB/OTP/QE, and rejects LB changes");
            try
            {
                await NorStatusRegisters.WriteAsync(q32Profile, q32Before, new NorStatusSnapshot(0x80, 0x23, 0), true, backend,
                    manualTargetConfirmed: true);
                throw new InvalidOperationException("W25Q32BV permanent SRP lock was unexpectedly accepted.");
            }
            catch (InvalidOperationException error) when (error.Message.Contains("permanently", StringComparison.Ordinal)) { }
            sr1 = 0xD8; sr2 = 0x62;
            var q32EditorLogs = new List<string>();
            var q32Editor = new NorStatusEditorWindow(q32Profile, manualIdOnlyChip.Model,
                (manual, token) => NorStatusRegisters.ReadAsync(q32Profile, backend, token, manual),
                (expected, desired, confirmed, token) => NorStatusRegisters.WriteAsync(q32Profile, expected, desired,
                    confirmed, backend, token, manualTargetConfirmed: confirmed),
                q32EditorLogs.Add, _ => true);
            Check(q32Editor.ReadButtonForTestEnabled &&
                !q32Editor.WriteButtonForTest.IsEnabled,
                "status editor can read immediately and requires a snapshot before writing");
            await q32Editor.ReadForTestAsync();
            Check(q32Editor.BitNamesForTest(0).SequenceEqual(new[] { "SRP0", "SEC", "TB", "BP2", "BP1", "BP0", "WEL", "BUSY" }) &&
                q32Editor.BitNamesForTest(1).SequenceEqual(new[] { "SUS", "CMP", "LB3 (OTP)", "LB2 (OTP)", "LB1 (OTP)", "RO[2]", "QE", "SRP1" }),
                "W25 status editor shows accurate high-to-low logical bit names");
            Check(q32Editor.BitOptionsForTest(1, 0x20).One.IsChecked == true &&
                q32Editor.BitOptionsForTest(1, 0x04).Zero.IsChecked == true &&
                !q32Editor.BitOptionsForTest(1, 0x20).Zero.IsEnabled && !q32Editor.BitOptionsForTest(1, 0x20).One.IsEnabled,
                "OTP and reserved radio values reflect the read snapshot while both choices stay disabled");
            q32Editor.ShowActivated = false; q32Editor.Show(); await IdleAsync();
            CaptureElement(q32Editor, Path.Combine(resultDirectory, "sreg-w25-bit-radios.png"));
            Check(q32Editor.RegisterHexInputsForTest.Count == 2 && q32Editor.RegisterTextForTest(0) == "D8" &&
                q32Editor.RegisterTextForTest(1) == "62" && q32Editor.WriteButtonForTest.IsEnabled &&
                q32Editor.ReadOnlyFieldsDisabledForTest && q32Editor.HasDisabledFieldForTest(0, "WEL") &&
                q32Editor.HasDisabledFieldForTest(0, "BUSY") &&
                q32EditorLogs.Last().Contains("SR1=11011000 (D8)", StringComparison.Ordinal) &&
                q32EditorLogs.Last().Contains("SR2=01100010 (62)", StringComparison.Ordinal),
                "W25Q32BV successful read updates both HEX registers and logs binary plus hexadecimal values while RO/OTP bits stay disabled");
            q32Editor.Close();
            _messageBoxOverride = (_, _, _, _) => MessageBoxResult.Yes;
            StatusRegisterButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitForUiActionAsync(this);
            Check(sr1 == 0xC0 && sr2 == 0x22,
                "W25Q32BV default write-protection action reads and clears BP/CMP while preserving SRP/SEC/TB/LB/QE");
            _messageBoxOverride = null;
            statusId = q32ExpectedId; sr1 = 0; sr2 = 2;
            _messageBoxOverride = null;
            ChipList.SelectedItem = supportedStatusChip;
            RefreshNorButtons();
            Check(StatusRegisterButton.IsEnabled && StatusRegisterMenuButton.IsEnabled &&
                NorReadStatusItem.IsEnabled && NorWriteStatusItem.IsEnabled,
                "selecting a chip with an explicit status profile restores its supported SREG controls");

            int unlockDialogs = 0;
            _messageBoxOverride = (_, _, _, _) => { unlockDialogs++; return MessageBoxResult.No; };
            NorFlowUnlockItem.IsChecked = true; NorFlowWriteItem.IsChecked = NorFlowVerifyItem.IsChecked = false;
            sr1 = 0x1C; sr2 = 0x42;
            WriteButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); await WaitForUiActionAsync(this);
            Check(unlockDialogs == 0 && sr1 == 0 && sr2 == 2 && StatusText.Text.StartsWith("NOR 流程完成", StringComparison.Ordinal),
                "unlock-only flow reads, clears BP/CMP and verifies directly without a write or erase confirmation");
            NorFlowUnlockItem.IsChecked = false; NorFlowWriteItem.IsChecked = NorFlowVerifyItem.IsChecked = true;
            _messageBoxOverride = null;

            NorStatusProfile editorProfile = NorStatusProfile.FromCatalog(_catalog!, (ChipEntry)ChipList.SelectedItem);
            NorStatusSnapshot editorSnapshot = new(0x18, 0x42, 0x60);
            var editorLogs = new List<string>();
            var editor = new NorStatusEditorWindow(editorProfile, "W25Q64JVSSIQ",
                (_, _) => Task.FromResult(editorSnapshot),
                (expected, desired, manual, _) =>
                {
                    Check(expected == editorSnapshot && desired.Sr1 == 0 && desired.Sr2 == 0x02 && desired.Sr3 == 0x60 && manual,
                        "SREG editor submits only editable masks and preserves read-only/reserved bits");
                    editorSnapshot = desired;
                    return Task.FromResult(desired);
                }, editorLogs.Add, _ => true);
            Check(!editor.WriteButtonForTest.IsEnabled, "SREG editor write starts disabled");
            Check(editor.BitNamesForTest(0).SequenceEqual(new[] { "SRP", "SEC", "TB", "BP2", "BP1", "BP0", "WEL", "BUSY" }) &&
                editor.BitNamesForTest(1).SequenceEqual(new[] { "SUS", "CMP", "LB3 (OTP)", "LB2 (OTP)", "LB1 (OTP)", "RO[2]", "QE", "SRL" }) &&
                editor.BitNamesForTest(2).SequenceEqual(new[] { "RO[7]", "DRV1", "DRV0", "RO[4]", "RO[3]", "WPS", "RO[1]", "RO[0]" }) &&
                editor.HasDisabledFieldForTest(0, "SEC") && editor.HasDisabledFieldForTest(0, "TB") &&
                editor.HasDisabledFieldForTest(1, "SUS") && editor.HasDisabledFieldForTest(1, "SRL") &&
                editor.HasDisabledFieldForTest(1, "LB3 (OTP)") && editor.HasDisabledFieldForTest(2, "DRV1") &&
                editor.HasDisabledFieldForTest(2, "WPS"), "Q64 known fields have reviewed accurate names and unchanged read-only policy");
            await editor.ReadForTestAsync();
            Check(editor.BitOptionsForTest(2, 0x40).One.IsChecked == true && editor.BitOptionsForTest(2, 0x20).One.IsChecked == true &&
                editor.BitOptionsForTest(2, 0x80).Zero.IsChecked == true && !editor.BitOptionsForTest(2, 0x40).Zero.IsEnabled &&
                !editor.BitOptionsForTest(2, 0x40).One.IsEnabled, "unnamed read-only SR3 bits follow readback and remain disabled");
            Check(editor.WriteButtonForTest.IsEnabled && editor.RegisterTextForTest(0) == "18" && editor.RegisterTextForTest(1) == "42" &&
                editor.ReadOnlyFieldsDisabledForTest && editorLogs.Any(line => line.Contains("SR1=00011000 (18)", StringComparison.Ordinal) &&
                    line.Contains("SR2=01000010 (42)", StringComparison.Ordinal)),
                "successful SREG read refreshes register bytes and leaves read-only controls disabled before enabling write");
            editor.SetFieldValueForTest(0, 0x1C, 0);
            editor.SetFieldValueForTest(1, 0x40, 0);
            Check(editor.RegisterTextForTest(0) == "00" && editor.RegisterTextForTest(1) == "02",
                "editable status bits update the corresponding HEX fields");
            await editor.WriteForTestAsync();
            Check(editor.WriteButtonForTest.IsEnabled && editor.RegisterTextForTest(0) == "00" && editor.RegisterTextForTest(1) == "02",
                "verified SREG write refreshes values and retains a usable snapshot");
            editor.Close();
            var failedEditor = new NorStatusEditorWindow(editorProfile, "W25Q64JVSSIQ", (_, _) => throw new IOException("fake read failed"),
                (_, _, _, _) => throw new InvalidOperationException("must not write"), _ => { }, _ => true);
            await failedEditor.ReadForTestAsync();
            Check(!failedEditor.WriteButtonForTest.IsEnabled, "failed SREG read keeps write disabled");
            failedEditor.Close();
            var canceledRead = new TaskCompletionSource<NorStatusSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
            var canceledEditor = new NorStatusEditorWindow(editorProfile, "W25Q64JVSSIQ", (_, token) =>
                {
                    token.Register(() => canceledRead.TrySetCanceled(token));
                    return canceledRead.Task;
                }, (_, _, _, _) => throw new InvalidOperationException("must not write"), _ => { }, _ => true);
            Task canceledReadTask = canceledEditor.ReadForTestAsync();
            Check(canceledEditor.CancelButtonForTest.IsEnabled, "SREG read exposes cancellation while in progress");
            canceledEditor.CancelForTest();
            await canceledReadTask;
            Check(!canceledEditor.WriteButtonForTest.IsEnabled, "canceled SREG read keeps write disabled");
            canceledEditor.Close();

            ChipEntry gdChip = _catalog!.Chips.Single(chip => chip.Model == "GD25Q80C");
            NorStatusProfile gdProfile = NorStatusProfile.FromCatalog(_catalog, gdChip);
            NorStatusSnapshot gdSnapshot = new(0x08, 0x02, 0);
            int gdReads = 0, gdWrites = 0, gdConfirmations = 0;
            string gdConfirmation = "", gdWarning = "";
            var gdLogs = new List<string>();
            var gdEditor = new NorStatusEditorWindow(gdProfile, gdChip.Model,
                (manualConfirmed, _) =>
                {
                    Check(manualConfirmed, "GD status read requires the selected status profile");
                    gdReads++;
                    return Task.FromResult(gdSnapshot);
                },
                (expected, desired, confirmed, _) =>
                {
                    Check(confirmed && expected == gdSnapshot && desired.Sr1 == 0x88 && desired.Sr2 == 0x02,
                        "GD safe status write uses the proposed SR1/SR2 values and expected snapshot");
                    gdWrites++; gdSnapshot = desired;
                    return Task.FromResult(desired);
                }, gdLogs.Add, message => { gdConfirmations++; gdConfirmation = message; return true; },
                message => gdWarning = message);
            Check(gdEditor.ReadButtonForTestEnabled && !gdEditor.WriteButtonForTest.IsEnabled, "SREG can read immediately; writing requires a snapshot");
            Check(gdEditor.HasDisabledFieldForTest(0, "WEL") && gdEditor.HasDisabledFieldForTest(0, "BUSY"),
                "GD editor names WEL and BUSY separately and disables both");
            await gdEditor.ReadForTestAsync();
            Check(gdEditor.BitNamesForTest(0).SequenceEqual(new[] { "SRP0", "BP4", "BP3", "BP2", "BP1", "BP0", "WEL", "BUSY" }),
                "GD SR1 shows the requested SRP0/BP4..BP0/WEL/BUSY names in register order");
            var bp0 = gdEditor.BitOptionsForTest(0, 0x04);
            var bp1 = gdEditor.BitOptionsForTest(0, 0x08);
            bp0.One.IsChecked = true;
            Check(bp0.One.IsChecked == true && bp0.Zero.IsChecked == false && bp1.One.IsChecked == true &&
                bp0.One.GroupName == bp0.Zero.GroupName && bp0.One.GroupName != bp1.One.GroupName &&
                gdEditor.RegisterTextForTest(0) == "0C", "each bit has an independent mutually exclusive 0/1 radio group and updates HEX");
            gdEditor.RegisterHexForTest(0).Text = "08";
            Check(bp0.Zero.IsChecked == true && bp0.One.IsChecked == false && bp1.One.IsChecked == true,
                "HEX edits update radio pairs without clearing another bit");
            gdEditor.ShowActivated = false; gdEditor.Show(); await IdleAsync();
            CaptureElement(gdEditor, Path.Combine(resultDirectory, "sreg-gd-bit-radios.png"));
            Check(gdReads == 1 && gdEditor.WriteButtonForTest.IsEnabled,
                "confirmed GD editor reads the exact manually selected status profile");
            Check(gdLogs.Last().Contains("SR1=00001000 (08)", StringComparison.Ordinal) &&
                gdLogs.Last().Contains("SR2=00000010 (02)", StringComparison.Ordinal) &&
                !gdLogs.Last().Contains("SR3", StringComparison.Ordinal),
                "GD successful status-read log contains only its two declared registers");
            gdEditor.RegisterHexForTest(0).Text = "88";
            gdEditor.RegisterHexForTest(1).Text = "03";
            await gdEditor.WriteForTestAsync();
            Check(gdWrites == 0 && gdConfirmations == 0 && gdWarning.Contains("SR1=10001000 (88)", StringComparison.Ordinal) &&
                gdWarning.Contains("SR2=00000011 (03)", StringComparison.Ordinal) &&
                gdWarning.Contains("永久锁定", StringComparison.Ordinal),
                "GD SRP0+SRP1 permanent-lock combination is rejected before write confirmation or bus dispatch");
            gdEditor.RegisterHexForTest(1).Text = "02";
            await gdEditor.WriteForTestAsync();
            Check(gdWrites == 1 && gdConfirmations == 1 &&
                gdConfirmation.Contains("SR1=10001000 (88)", StringComparison.Ordinal) &&
                gdConfirmation.Contains("SR2=00000010 (02)", StringComparison.Ordinal) &&
                !gdConfirmation.Contains("SR3", StringComparison.Ordinal) &&
                gdConfirmation.Contains("非易失 WRSR", StringComparison.Ordinal) &&
                gdEditor.RegisterTextForTest(0) == "88" && gdEditor.RegisterTextForTest(1) == "02" &&
                gdLogs.Last().Contains("SR1=10001000 (88)", StringComparison.Ordinal) &&
                gdLogs.Last().Contains("SR2=00000010 (02)", StringComparison.Ordinal) &&
                !gdLogs.Last().Contains("SR3", StringComparison.Ordinal),
                "GD confirmation displays proposed register values and nonvolatile WRSR; verified readback refreshes the HEX fields");
            gdEditor.Close();
            entry["geometry"]!["capacityBytes"] = memory.Length;
            await File.WriteAllTextAsync(path, root.ToJsonString());
            _catalog = ChipCatalog.Load(path);
            RefreshChipSelection();
            var prompts = new List<(string Caption, string Text)>();
            _messageBoxOverride = (text, caption, _, _) => { prompts.Add((caption, text)); return MessageBoxResult.Yes; };
            void Options(bool unlock = false, bool erase = false, bool blank = false, bool write = false, bool verify = false)
            {
                NorFlowUnlockItem.IsChecked = unlock; NorFlowEraseItem.IsChecked = erase;
                NorFlowBlankItem.IsChecked = blank; NorFlowWriteItem.IsChecked = write; NorFlowVerifyItem.IsChecked = verify;
            }
            async Task RunFlowAsync(params string[] stages)
            {
                int start = _logs.Count;
                WriteButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); await WaitForUiActionAsync(this);
                Check(_logs.Skip(start).Where(line => line.Contains("NOR 流程：", StringComparison.Ordinal))
                    .Select(line => line[(line.IndexOf("NOR 流程：", StringComparison.Ordinal) + "NOR 流程：".Length)..]).SequenceEqual(stages),
                    "write button executes exactly the selected stages in order");
            }
            Check(!NorFlowUnlockItem.IsChecked && !NorFlowEraseItem.IsChecked && !NorFlowBlankItem.IsChecked &&
                NorFlowWriteItem.IsChecked && NorFlowVerifyItem.IsChecked, "default flow selects write and verify only");
            await RunFlowAsync("编程", "校验");
            Check(memory.All(value => value == 0xA5) && eraseCount == 0 && prompts.Count == 1 && prompts[0].Caption == "确认 NOR 流程",
                "default flow confirms once, programs the whole chip and separately verifies without erasing");
            int beforeDecline = backend.SpiRequests.Count, beforeReadDecline = backend.MemoryReadCount;
            _messageBoxOverride = (_, _, _, _) => MessageBoxResult.No;
            EraseButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); await WaitForUiActionAsync(this);
            Check(backend.SpiRequests.Count == beforeDecline && backend.MemoryReadCount == beforeReadDecline,
                "declining standalone erase sends no target transaction");
            _messageBoxOverride = (text, caption, _, _) => { prompts.Add((caption, text)); return MessageBoxResult.Yes; };
            EraseButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); await WaitForUiActionAsync(this);
            Check(memory.All(value => value == 0xFF) && eraseCount == 2 && prompts[^1].Caption == "确认 NOR 擦除",
                "standalone erase confirms and erases the entire chip");
            Options(erase: true, blank: true, write: true, verify: true);
            int promptStart = prompts.Count;
            await RunFlowAsync("清空", "查空", "编程", "校验");
            Check(eraseCount == 4 && memory.All(value => value == 0xA5) && prompts.Count == promptStart + 1 &&
                prompts[^1].Text.Contains("清空 → 查空 → 编程 → 校验", StringComparison.Ordinal),
                "selected erase/write flow uses one confirmation with all stages before target changes");
            beforeDecline = backend.SpiRequests.Count; beforeReadDecline = backend.MemoryReadCount;
            int idBeforeDecline = backend.IdentificationCount;
            _messageBoxOverride = (_, _, _, _) => MessageBoxResult.No;
            await RunFlowAsync();
            Check(backend.SpiRequests.Count == beforeDecline && backend.MemoryReadCount == beforeReadDecline &&
                backend.IdentificationCount == idBeforeDecline, "declining combined flow performs no identification, unlock, erase or write");
            _messageBoxOverride = (text, caption, _, _) => { prompts.Add((caption, text)); return MessageBoxResult.Yes; };
            Options(blank: true, write: true);
            promptStart = prompts.Count; int writesBeforeBlank = backend.SpiRequests.Count(request => request.Output.StartsWith("02", StringComparison.Ordinal));
            await RunFlowAsync("查空");
            Check(prompts.Count == promptStart + 2 && prompts[^1].Caption == "操作未完成" &&
                backend.SpiRequests.Count(request => request.Output.StartsWith("02", StringComparison.Ordinal)) == writesBeforeBlank,
                "failed blank check stops before the selected write stage");
            Options(write: true);
            promptStart = prompts.Count;
            await RunFlowAsync("编程");
            Check(prompts.Count == promptStart + 1, "unchecked verification omits the independent full-chip verify stage");
            Options(verify: true);
            ReadOnlyCheck.IsChecked = true;
            Check(ReadOnlyCheck.IsChecked == true && image.Editor.ReadOnlyMode && ReadOnlyMenuItem.IsChecked,
                "read-only synchronizes the editor and main read-only control");
            promptStart = prompts.Count;
            await RunFlowAsync("校验");
            Check(prompts.Count == promptStart, "read-only verification runs without a confirmation");
            Options(write: true);
            beforeDecline = backend.SpiRequests.Count; beforeReadDecline = backend.MemoryReadCount;
            await RunFlowAsync();
            Check(backend.SpiRequests.Count == beforeDecline && backend.MemoryReadCount == beforeReadDecline && prompts.Count == promptStart,
                "read-only prevents modifying flow stages before any bus call or confirmation");
            ReadOnlyCheck.IsChecked = false;
            Options();
            await RunFlowAsync();
            Check(StatusText.Text.StartsWith("操作未执行", StringComparison.Ordinal) && prompts.Count == promptStart,
                "an empty flow does not run target operations");
            Options(erase: true, write: true, verify: true);
            bool canceled = false;
            backend.BeforeMemoryReadAsync = async (_, token) =>
            {
                canceled = true; CancelButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Task.Delay(Timeout.Infinite, token);
            };
            writesBeforeBlank = backend.SpiRequests.Count(request => request.Output.StartsWith("02", StringComparison.Ordinal));
            await RunFlowAsync("清空");
            backend.BeforeMemoryReadAsync = null;
            Check(canceled && StatusText.Text.StartsWith("已取消", StringComparison.Ordinal) &&
                backend.SpiRequests.Count(request => request.Output.StartsWith("02", StringComparison.Ordinal)) == writesBeforeBlank,
                "cancel during erase stops subsequent write and verify stages");
            memory.AsSpan().Fill(0xFF);
            memory[^1] = 0x3C;
            Attach(await BufferDocument.CreateAsync(513, 0x5A));
            DocumentTab shortImage = Current!;
            int shortCommands = backend.SpiRequests.Count, shortReads = backend.MemoryReadCount;
            Options(write: true, verify: true);
            await RunFlowAsync();
            VerifyNorButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); await WaitForUiActionAsync(this);
            Options(erase: true, blank: true, write: true, verify: true);
            await RunFlowAsync();
            Check(backend.SpiRequests.Count == shortCommands && backend.MemoryReadCount == shortReads && memory[^1] == 0x3C,
                "whole-chip write and verify reject short images before target access");
            Documents.Remove(shortImage); shortImage.Document.Discard(); shortImage.Dispose();
            Attach(await BufferDocument.CreateAsync(memory.Length + 1, 0xFF));
            DocumentTab oversizedImage = Current!;
            int readsBeforeOversize = backend.MemoryReadCount, commandsBeforeOversize = backend.SpiRequests.Count;
            await RunFlowAsync();
            Check(backend.MemoryReadCount == readsBeforeOversize && backend.SpiRequests.Count == commandsBeforeOversize,
                "oversized images are rejected before chip access");
            Documents.Remove(oversizedImage); oversizedImage.Document.Discard(); oversizedImage.Dispose();
            EditorTabs.SelectedItem = image;
            memory = Enumerable.Repeat((byte)0xFF, 4 * 1024 * 1024).ToArray();
            statusId = [0xEF, 0x40, 0x16]; backend.JedecId = statusId;
            ChipList.SelectedItem = _catalog.Chips.Single(chip => chip.Model == "W25Q32BV");
            Attach(await BufferDocument.CreateAsync(memory.Length, 0x3C));
            DocumentTab fullImage = Current!;
            Options(unlock: true, erase: true, blank: true, write: true, verify: true);
            sr1 = 0x1C; sr2 = 0;
            promptStart = prompts.Count;
            await RunFlowAsync("自动关-写保护", "清空", "查空", "编程", "校验");
            Check(prompts.Count == promptStart + 1 && memory.All(value => value == 0x3C) && sr1 == 0 && sr2 == 0 &&
                backend.LastReadClock == 1 && backend.LastSpiSettings?.Clock == 1,
                "all five stages complete at the selected 30 MHz clock with one combined confirmation");
            Documents.Remove(fullImage); fullImage.Document.Discard(); fullImage.Dispose();
            backend.JedecId = [0xEF, 0x40, 0x17];
            Options(write: true, verify: true);

            Documents.Remove(image); image.Document.Discard(); image.Dispose();
        }
        finally
        {
            backend.ReadByte = null; backend.SpiTransferOverride = null; _messageBoxOverride = null;
            _catalog = originalCatalog; RefreshChipSelection();
            EditorTabs.SelectedItem = originalTab;
            File.Delete(path);
        }
    }
}
