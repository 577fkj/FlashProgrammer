using System.IO;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using FlashProgrammer.Chips;
using FlashProgrammer.Core.Documents;
using FlashProgrammer.Core.Programmers;

namespace FlashProgrammer.App;

public partial class MainWindow
{
    private static bool OrdinaryActionsEnabled(MainWindow window)
        => new Button[] { window.IdentifyButton, window.ReadNorButton, window.WriteButton, window.EraseButton,
            window.BlankCheckNorButton, window.VerifyNorButton, window.ProgramFlowButton }
            .All(button => button.IsEnabled) && window.NorFlowWriteItem.IsEnabled;

    private async Task CheckRejectedProgrammerActionAsync(Button button, UiCheckBackend backend, bool noDialog = false)
    {
        Check(button.IsEnabled, "ordinary operation remains clickable before validation");
        int spi = backend.SpiRequests.Count, reads = backend.MemoryReadCount, ids = backend.IdentificationCount,
            gpio = backend.GpioTransactionCount, probes = backend.I2cProbeAddresses.Count;
        var i2cRead = backend.LastI2cRead;
        var i2cWrite = backend.LastI2cWrite;
        var previous = _messageBoxOverride;
        int dialogs = 0;
        _messageBoxOverride = (_, _, _, _) => { dialogs++; return MessageBoxResult.Yes; };
        Log("UI validation check");
        try
        {
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitForUiActionAsync(this);
            Check(backend.SpiRequests.Count == spi && backend.MemoryReadCount == reads && backend.IdentificationCount == ids &&
                backend.GpioTransactionCount == gpio && backend.I2cProbeAddresses.Count == probes &&
                backend.LastI2cRead == i2cRead && backend.LastI2cWrite == i2cWrite &&
                !_logs.Last().EndsWith("UI validation check", StringComparison.Ordinal) && (!noDialog || dialogs == 0),
                $"invalid ordinary operation logs its reason before any bus access ({button.Name}; log={StatusText.Text}; dialogs={dialogs}; spi={backend.SpiRequests.Count-spi}; reads={backend.MemoryReadCount-reads}; ids={backend.IdentificationCount-ids}; gpio={backend.GpioTransactionCount-gpio})");
        }
        finally { _messageBoxOverride = previous; }
    }

    private async Task RunCapabilityChecksAsync(string resultDirectory)
    {
        var backend = new UiCheckBackend();
        var window = new MainWindow(hardwareEnabled: false, backends: [backend])
        {
            _catalog = _catalog,
            _catalogWriteTimeUtc = _catalogWriteTimeUtc,
            _dark = _dark,
            ShowActivated = false,
            Width = 1120,
            Height = 740
        };
        try
        {
            window.Show();
            await window.IdleAsync();
            int chipTypeCount = window._catalog!.SelectableChips.Select(c => c.TypeName).Distinct().Count();
            Check(!window._discoveryTimer.IsEnabled && backend.ScanCount == 0,
                "offline window never starts discovery");
            Check(OrdinaryActionsEnabled(window), "all ordinary programmer actions start enabled without a device or chip-ID read");
            foreach (Button button in new Button[] { window.IdentifyButton, window.ReadNorButton, window.WriteButton, window.EraseButton,
                window.BlankCheckNorButton, window.VerifyNorButton })
                await window.CheckRejectedProgrammerActionAsync(button, backend, noDialog: true);
            Check(window.DeviceDetails.Text.Length == 0 && window.ChipDetails.Text.Length > 0 &&
                !window.ConnectButton.IsEnabled && !window.DiagnosticsMenuItem.IsEnabled &&
                window.IdentifyButton.IsEnabled && window.ReadNorButton.IsEnabled,
                "offline window omits redundant guidance and keeps connection controls disabled while ordinary actions remain clickable");
            Check(window.NoFeaturesText.Visibility == Visibility.Visible && window.BusList.Items.Count == chipTypeCount &&
                window.ChipList.Items.Count > 0, "disconnected window hides hardware features and retains catalog selection");
            Check(window.ProgrammerSelector.Visibility == Visibility.Visible,
                "initial programmer mode displays the chip selector");
            window.BusList.SelectedItem = "SPI NOR";
            window.RefreshChipSelection();
            ChipEntry manualNor = (ChipEntry)window.ChipList.SelectedItem;
            Check(window.NorFlowItems.All(item => item.IsEnabled) &&
                window.FindName("NorProgramPanel") is null,
                "write menu is available without a device and NOR has no address-range controls");
            window.ProgramFlowButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await window.IdleAsync();
            Check(window.ProgramFlowButton.ContextMenu is { IsOpen: true } menu && menu.Items.Count == 6 && window.NorFlowItems.All(item => item.IsCheckable && item.StaysOpenOnClick && item.IsVisible) &&
                window.NorFlowItems.Select(item => item.Header as string).SequenceEqual(new[] { "自动关-写保护", "清空", "查空", "编程", "校验", "自动开-写保护" }),
                "clicking the production dropdown displays all six independent workflow options");
            window.ProgramFlowButton.ContextMenu!.IsOpen = false;
            window.RefreshProgrammerView();
            foreach (MenuItem mode in new[] { window.SpiModeItem, window.I2cModeItem, window.GpioModeItem, window.JtagModeItem })
            {
                window.FunctionMode_Click(mode, new RoutedEventArgs());
                Check(window.ProgrammerSelector.Visibility == Visibility.Collapsed && window.DeviceBar.IsVisible,
                    $"{mode.Tag} mode hides chip information without hiding device controls");
                Check(window.WorkArea.ColumnDefinitions[0].Width.Value == 0 && window.WorkArea.ColumnDefinitions[1].Width.Value == 0,
                    $"{mode.Tag} mode gives the former chip columns to the bus page");
                await window.IdleAsync();
                Check(window.DebugPanel.ActualWidth >= window.WorkArea.ActualWidth - 25,
                    $"{mode.Tag} bus page actually uses the available work-area width");
                Check(window.OperationToolbar.Visibility == Visibility.Collapsed &&
                    window.ProgrammerFileMenu.Visibility == Visibility.Collapsed &&
                    window.ProgrammerEditMenu.Visibility == Visibility.Collapsed && window.OperationBar.IsVisible,
                    $"{mode.Tag} mode hides programmer actions and file/edit menus while retaining device controls");
                if (ReferenceEquals(mode, window.SpiModeItem))
                {
                    await window.IdleAsync();
                    window.Capture(Path.Combine(resultDirectory, "non-programmer-hidden-controls.png"));
                }
                window.RefreshProgrammerView();
                Check(window.ProgrammerSelector.Visibility == Visibility.Collapsed,
                    $"{mode.Tag} refresh preserves hidden chip information");
                window.FunctionMode_Click(window.ProgrammerModeItem, new RoutedEventArgs());
                Check(window.ProgrammerSelector.Visibility == Visibility.Visible,
                    "returning to programmer mode restores the chip selector");
                Check(window.WorkArea.ColumnDefinitions[0].Width.Value == 252 && window.WorkArea.ColumnDefinitions[1].Width.Value == 10,
                    "returning to programmer mode restores the exact 252-pixel chip column and spacing");
                Check(window.OperationToolbar.Visibility == Visibility.Visible && window.ProgrammerFileMenu.Visibility == Visibility.Visible &&
                    window.ProgrammerEditMenu.Visibility == Visibility.Visible,
                    "returning to programmer mode restores file/edit and chip operations");
            }

            ProgrammerDevice spi = backend.Device(ProgrammerFunctions.Spi | ProgrammerFunctions.I2c);
            await window._programmers.ConnectAsync(spi);
            window.RefreshProgrammerView();
            Check(window.SpiFeature.Visibility == Visibility.Visible && window.I2cFeature.Visibility == Visibility.Visible &&
                window.JtagFeature.Visibility == Visibility.Collapsed && window.BusList.Items.Count == chipTypeCount,
                "SPI/I2C capabilities drive hardware features while all catalog types remain selectable");
            foreach (string bus in new[] { "SPI NOR", "SPI NAND", "I2C EEPROM", "SPI EEPROM" })
            {
                window.BusList.SelectedItem = bus;
                string expectedBus = bus switch { "SPI NOR" => "SPI_NOR", "SPI NAND" => "SPI_NAND", "SPI EEPROM" => "SPI_EEPROM", _ => "I2C_EEPROM" };
                Check(window.ChipList.Items.Count > 0 && window.ChipList.Items.Cast<ChipEntry>().All(c => c.Bus == expectedBus),
                    "selected protocol filters chip models");
            }
            Check(window.ChipOperationBar.Visibility == Visibility.Visible && OrdinaryActionsEnabled(window) && !window.StatusRegisterButton.IsEnabled && !window.StatusRegisterMenuButton.IsEnabled,
                "ordinary programmer actions remain clickable; unsupported SREG controls stay disabled");
            window.FunctionMode_Click(window.SpiModeItem, new RoutedEventArgs());
            Check(window.DebugPanel.Visibility == Visibility.Visible && window.SpiDebugPage.Visibility == Visibility.Visible &&
                !window.SpiExecuteButton.IsEnabled,
                "offline mode shows the SPI debug panel but keeps transfers disabled");
            window.FunctionMode_Click(window.ProgrammerModeItem, new RoutedEventArgs());
            window.BusList.SelectedItem = "SPI NOR";
            window.CheckChipSearch(resultDirectory, "chip-search-dark.png");
            ChipEntry editableChip = (ChipEntry)window.ChipList.SelectedItem;
            window.ChipCapacityInput.Text = "1024";
            Check(window.SelectedChipCapacityBytes(editableChip) == 1024 && window.ChipBitsText.Text == "8 kbit" &&
                CreateNorReadPlan(window._catalog!, editableChip, 0, 1, 1024).CapacityBytes == 1024,
                "editable chip capacity updates bit capacity and read bounds");
            window.RefreshChipSelection();
            Check(window.IdentifyButton.IsEnabled && window.ReadNorButton.IsEnabled,
                "offline NOR controls remain clickable; handlers reject hardware access");
            ChipEntry offlineChip = (ChipEntry)window.ChipList.SelectedItem;
            NorReadPlan offlinePlan = CreateNorReadPlan(window._catalog!, offlineChip, 0, 1);
            bool offlineRejected = false;
            try { await window.ReadNorIntoNewDocumentAsync(window._programmers.Current!.SessionId, offlinePlan,
                Path.Combine(resultDirectory, "must-not-read.bin"), CancellationToken.None); }
            catch (InvalidOperationException) { offlineRejected = true; }
            Check(offlineRejected && backend.MemoryReadCount == 0 && !File.Exists(Path.Combine(resultDirectory, "must-not-read.bin.partial")),
                "offline shared action rejects programmatic hardware access before file creation");
            await window.IdleAsync();
            window.Capture(Path.Combine(resultDirectory, "capabilities-spi-i2c-minimum-dark.png"));
            await window._programmers.DisconnectAsync();

            await window._programmers.ConnectAsync(backend.Device(ProgrammerFunctions.Jtag));
            window.RefreshProgrammerView();
            Check(window.JtagFeature.Visibility == Visibility.Visible && window.SpiFeature.Visibility == Visibility.Collapsed &&
                window.I2cFeature.Visibility == Visibility.Collapsed && window.BusList.Items.Count == chipTypeCount &&
                window.ChipList.Items.Count > 0 && window.ChipOperationBar.Visibility == Visibility.Visible && OrdinaryActionsEnabled(window) && !window.StatusRegisterButton.IsEnabled && !window.StatusRegisterMenuButton.IsEnabled,
                "JTAG-only devices expose JTAG hardware features and retain catalog selection");
            await window.IdleAsync();
            window.Capture(Path.Combine(resultDirectory, "capabilities-jtag-minimum-dark.png"));
            await window._programmers.DisconnectAsync();

            await window._programmers.ConnectAsync(backend.Device(ProgrammerFunctions.Spi, known: false));
            window.RefreshProgrammerView();
            Check(window.NoFeaturesText.Visibility == Visibility.Visible && window.BusList.Items.Count == chipTypeCount &&
                window.SpiFeature.Visibility == Visibility.Collapsed && window.ChipOperationBar.Visibility == Visibility.Visible && OrdinaryActionsEnabled(window) && !window.StatusRegisterButton.IsEnabled && !window.StatusRegisterMenuButton.IsEnabled,
                "unknown capabilities are not inferred from device name or flags");
            await window._programmers.DisconnectAsync();
            window.RefreshProgrammerView();
            Check(window.NoFeaturesText.Visibility == Visibility.Visible && !window.ConnectButton.IsEnabled &&
                window.ConnectionButtonIcon.Text == "\uE703",
                "disconnect clears capability state");

            backend.FailNextConnect = backend.FailNextDisconnect = true;
            bool connectFailed = false;
            try { await window._programmers.ConnectAsync(spi); }
            catch (AggregateException error) when (error.InnerExceptions.Count == 2 &&
                error.InnerExceptions.All(e => e is IOException))
            {
                connectFailed = true;
            }
            window.RefreshProgrammerView();
            Check(connectFailed && window._programmers.Current is null &&
                window._programmers.HasOwnedAdapter && window._programmers.RequiresCleanup,
                "failed connect and failed cleanup retain ownership without publishing a session");
            Check(window.ConnectButton.IsEnabled && (string)window.ConnectButton.ToolTip == "重试断开设备" &&
                window.ConnectionButtonIcon.Text == "\uE711",
                "retained adapter permits cleanup retry but not another connection");
            Check(window.NoFeaturesText.Visibility == Visibility.Visible && window.BusList.Items.Count == chipTypeCount &&
                window.ChipList.Items.Count > 0 && window.SpiFeature.Visibility == Visibility.Collapsed &&
                window.I2cFeature.Visibility == Visibility.Collapsed && window.JtagFeature.Visibility == Visibility.Collapsed &&
                window.GpioFeature.Visibility == Visibility.Collapsed && window.UartFeature.Visibility == Visibility.Collapsed,
                "failed connect hides hardware features and retains catalog selection");
            Check(window.ChipOperationBar.Visibility == Visibility.Visible && OrdinaryActionsEnabled(window) && !window.StatusRegisterButton.IsEnabled && !window.StatusRegisterMenuButton.IsEnabled,
                "failed connect keeps chip operations disabled");
            Check(window.ConnectionText.IsVisible && window.ConnectionText.Text == "设备释放失败",
                "retained adapter visibly requests cleanup retry");

            await window._programmers.DisconnectAsync(CancellationToken.None);
            window.RefreshProgrammerView();
            Check(window._programmers.Current is null && !window._programmers.HasOwnedAdapter &&
                !window._programmers.RequiresCleanup && !window.ConnectButton.IsEnabled &&
                window.ConnectionText.IsVisible && window.ConnectionText.Text == "离线模式",
                "cleanup retry clears ownership, cleanup state and retry UI");
            Check(backend.ScanCount == 0, "capability checks use fake connections only");
        }
        finally
        {
            window._catalogTimer.Stop();
            await window.StopDiscoveryAsync();
            await window._programmers.DisposeAsync();
            foreach (var tab in window.Documents) { tab.Document.Discard(); tab.Dispose(); }
            window._closeApproved = true;
            window.Close();
        }

        await RunOnlineIdentificationCheckAsync(resultDirectory);
    }

    private async Task RunOnlineIdentificationCheckAsync(string resultDirectory)
    {
        JsonNode reference = JsonNode.Parse(await File.ReadAllTextAsync(_catalog!.FilePath))!;
        JsonNode norDuplicate = reference["chips"]!.AsArray()
            .First(chip => chip!["bus"]!.GetValue<string>() == "SPI_NOR")!.DeepClone();
        norDuplicate["key"] = "ui-check-nor-id-alias";
        norDuplicate["model"] = "W25Q64JV UI alias";
        reference["chips"]!.AsArray().Add(norDuplicate);
        string referenceCatalogPath = Path.Combine(Path.GetTempPath(), $"ui-reference-{Guid.NewGuid():N}.json");
        await File.WriteAllTextAsync(referenceCatalogPath, reference.ToJsonString());
        var backend = new UiCheckBackend { ExposeSpiDevice = true, ExposeGpioDevice = true };
        var window = new MainWindow(hardwareEnabled: true, backends: [backend])
        {
            _catalog = ChipCatalog.Load(referenceCatalogPath),
            _catalogWriteTimeUtc = _catalogWriteTimeUtc,
            _dark = _dark,
            ShowActivated = false,
            Width = 1120,
            Height = 740
        };
        try
        {
            window.Show();
            var timeout = System.Diagnostics.Stopwatch.StartNew();
            while (window._programmers.Current is null && timeout.Elapsed < TimeSpan.FromSeconds(10))
                await Task.Delay(20);
            Check(window._programmers.Current is not null && window.BusList.SelectedItem as string == "SPI NOR" &&
                window.IdentifyButton.IsEnabled,
                "online SPI-capable backend enables the explicit NOR ID action");
            ChipEntry manuallySelectedNor = (ChipEntry)window.ChipList.SelectedItem;
            NorEraseType[] eraseChoices = manuallySelectedNor.EraseTypes.ToArray();
            string[] spiTransferChoices = window.SpiKindList.Items.Cast<ComboBoxItem>()
                .Select(item => item.Content?.ToString() ?? "").ToArray();
            Check(backend.IdentificationCount == 0 && eraseChoices.Length > 0 &&
                  spiTransferChoices.SequenceEqual(new[] { "写入", "读取", "命令后读取", "全双工" }) &&
                  window.ProgramFlowButton.ContextMenu?.Items.Cast<MenuItem>().Any(item =>
                      item.Header as string == "写入" && item.IsCheckable && item.StaysOpenOnClick) == true,
                "SPI transfer choices and write-flow dropdown are available before any chip-ID read");
            byte[] id = await window._programmers.ReadNorJedecIdAsync();
            Check(id.SequenceEqual(new byte[] { 0xEF, 0x40, 0x17 }) && backend.IdentificationCount == 1,
                "online UI fake delegates one ID read without native hardware");
            string selectedChipKey = ((ChipEntry)window.ChipList.SelectedItem).Key;
            var idDialogs = new List<string>();
            var offeredChips = new List<IReadOnlyList<ChipEntry>>();
            window._chipSelectionOverride = choices => { offeredChips.Add(choices); return null; };
            window._messageBoxOverride = (_, caption, _, _) => { idDialogs.Add(caption); return MessageBoxResult.OK; };
            window.IdentifyButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var idWait = System.Diagnostics.Stopwatch.StartNew();
            while (window._busy && idWait.Elapsed < TimeSpan.FromSeconds(10)) await Task.Delay(10);
            string matchedLog = window._logs.LastOrDefault(log => log.Contains("SPI NOR ID", StringComparison.Ordinal)) ?? "";
            Check(idWait.Elapsed < TimeSpan.FromSeconds(10) && backend.IdentificationCount == 2 &&
                idDialogs.Count == 0 && ((ChipEntry)window.ChipList.SelectedItem).Key == selectedChipKey &&
                matchedLog.Contains("EF4017", StringComparison.Ordinal),
                "matched JEDEC ID opens candidate selection; cancel preserves the current chip and logs the ID");
            Check(offeredChips.Count == 1 && offeredChips[0].Count >= 2 &&
                offeredChips[0].Any(chip => chip.IsImported) &&
                offeredChips[0].All(chip => MatchesChipQuery(chip, "EF4017")),
                "ID search includes original and imported matching models");
            window._detectionOptions = DetectionOptions.None;
            backend.JedecId = [0x12, 0x34, 0x56];
            window.IdentifyButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            idWait.Restart();
            while (window._busy && idWait.Elapsed < TimeSpan.FromSeconds(10)) await Task.Delay(10);
            string unmatchedLog = window._logs.LastOrDefault(log => log.Contains("SPI NOR ID", StringComparison.Ordinal)) ?? "";
            Check(idWait.Elapsed < TimeSpan.FromSeconds(10) && backend.IdentificationCount == 3 && idDialogs.Count == 0 &&
                unmatchedLog.Contains("123456", StringComparison.Ordinal) &&
                offeredChips.Count == 1 &&
                ((ChipEntry)window.ChipList.SelectedItem).Key == selectedChipKey &&
                window.SpiKindList.Items.Cast<ComboBoxItem>().Select(item => item.Content?.ToString() ?? "")
                    .SequenceEqual(spiTransferChoices) &&
                window.ProgramFlowButton.ContextMenu?.Items.Cast<MenuItem>().Any(item =>
                    item.Header as string == "写入" && item.IsCheckable && item.StaysOpenOnClick) == true,
                "unmatched JEDEC ID is logged without a modal or changing chip selection");
            backend.JedecId = [0xFF, 0xFF, 0xFF];
            window.IdentifyButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            idWait.Restart();
            while (window._busy && idWait.Elapsed < TimeSpan.FromSeconds(10)) await Task.Delay(10);
            string invalidLog = window._logs.LastOrDefault(log => log.Contains("SPI NOR ID", StringComparison.Ordinal)) ?? "";
            Check(idWait.Elapsed < TimeSpan.FromSeconds(10) && backend.IdentificationCount == 4 && idDialogs.Count == 0 &&
                invalidLog.Contains("FFFFFF", StringComparison.Ordinal) &&
                ((ChipEntry)window.ChipList.SelectedItem).Key == selectedChipKey,
                "all-FF JEDEC failure is logged without a modal or changing chip selection");
            backend.JedecId = [0xEF];
            window.IdentifyButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            idWait.Restart();
            while (window._busy && idWait.Elapsed < TimeSpan.FromSeconds(10)) await Task.Delay(10);
            string shortLog = window._logs.LastOrDefault(log => log.Contains("SPI NOR ID", StringComparison.Ordinal)) ?? "";
            Check(idWait.Elapsed < TimeSpan.FromSeconds(10) && backend.IdentificationCount == 5 && idDialogs.Count == 0 &&
                shortLog.Contains("invalid JEDEC ID length", StringComparison.Ordinal) &&
                ((ChipEntry)window.ChipList.SelectedItem).Key == selectedChipKey,
                "short JEDEC failure is logged without a modal or changing chip selection");
            foreach (Exception error in new Exception[] { new NotSupportedException("fake missing export"), new InvalidOperationException("fake native failure") })
            {
                backend.IdentificationError = error;
                window.IdentifyButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await WaitForUiActionAsync(window);
                Check(idDialogs.Count == 0 && window.StatusText.Text.Contains(error.Message, StringComparison.Ordinal),
                    "non-IO identification failure is log-only");
            }
            backend.IdentificationError = new OperationCanceledException();
            window.IdentifyButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitForUiActionAsync(window);
            Check(idDialogs.Count == 0 && window.StatusText.Text.StartsWith("已取消", StringComparison.Ordinal), "ID cancellation remains canceled without a dialog");
            backend.IdentificationError = null;
            ChipEntry sharedIdChip = window._catalog!.Chips.Single(chip => chip.Model == "W25Q32BV");
            window.ChipList.SelectedItem = sharedIdChip;
            window._chipSelectionOverride = choices =>
            {
                offeredChips.Add(choices);
                return choices.FirstOrDefault(chip => chip.Key == sharedIdChip.Key);
            };
            backend.JedecId = [0xEF, 0x40, 0x16];
            window.IdentifyButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitForUiActionAsync(window);
            string sharedIdLog = window._logs.Last(log => log.Contains("SPI NOR ID", StringComparison.Ordinal));
            Check(idDialogs.Count == 0 && ReferenceEquals(window.ChipList.SelectedItem, sharedIdChip) &&
                offeredChips.Last().Contains(sharedIdChip) && offeredChips.Last().Any(chip => chip.IsImported) &&
                sharedIdLog.Contains("EF4016", StringComparison.Ordinal),
                "shared JEDEC ID offers original and imported models and keeps the explicitly chosen configuration");
            backend.JedecId = [0x12, 0x34, 0x56];
            window.IdentifyButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitForUiActionAsync(window);
            window.ChipList.SelectedItem = window._catalog.Chips.Single(chip => chip.Key == selectedChipKey);
            window._messageBoxOverride = null;
            backend.JedecId = [0xEF, 0x40, 0x17];
            await window.CheckIdChipSearchAsync(backend.JedecId, (ChipEntry)window.ChipList.SelectedItem,
                Path.Combine(resultDirectory, "id-chip-selection-cancel.png"), confirm: false);
            ChipEntry alias = window._catalog.Chips.Single(chip => chip.Model == "W25Q64JV UI alias");
            await window.CheckIdChipSearchAsync(backend.JedecId, alias,
                Path.Combine(resultDirectory, "id-chip-selection-confirm.png"), confirm: true);
            window.ChipList.SelectedItem = window._catalog.Chips.Single(chip => chip.Key == selectedChipKey);

            window.FunctionMode_Click(window.SpiModeItem, new RoutedEventArgs());
            Check(window.SpiDebugPage.Visibility == Visibility.Visible && window.SpiExecuteButton.IsEnabled,
                "online fake SPI interface enables its debug panel");
            window.SpiOutputInput.Text = "9F";
            window.SpiKindList.SelectedIndex = 0;
            window.SpiExecuteButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitForUiActionAsync(window);
            Check(backend.SpiRequests.Last() == (SpiTransferKind.Write, "9F", 0) &&
                window.SpiResultOutput.Text == "", "SPI write dispatches exact bytes through the fake backend");
            window.SpiKindList.SelectedIndex = 2;
            window.SpiInputLengthInput.Text = "3";
            window.SpiExecuteButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitForUiActionAsync(window);
            Check(backend.SpiRequests.Last() == (SpiTransferKind.CommandRead, "9F", 3) &&
                window.SpiResultOutput.Text == "010203", "SPI command-read returns the requested fake bytes");
            window.SpiKindList.SelectedIndex = 1;
            window.SpiOutputInput.Clear();
            window.SpiInputLengthInput.Text = "2";
            window.SpiExecuteButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitForUiActionAsync(window);
            Check(backend.SpiRequests.Last() == (SpiTransferKind.Read, "", 2), "SPI read uses an empty MOSI prefix");
            window.SpiKindList.SelectedIndex = 3;
            window.SpiOutputInput.Text = "9FAA";
            window.SpiInputLengthInput.Text = "2";
            window.SpiExecuteButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitForUiActionAsync(window);
            Check(backend.SpiRequests.Last() == (SpiTransferKind.FullDuplex, "9FAA", 2), "SPI full-duplex enforces equal lengths");

            window.FunctionMode_Click(window.I2cModeItem, new RoutedEventArgs());
            window.I2cScanButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitForUiActionAsync(window);
            Check(window.I2cScanOutput.Text == "0x20" + Environment.NewLine + "0x50" && backend.I2cScanCount == 1,
                "I2C scan lists seven-bit fake addresses");
            window.I2cAddressInput.Text = "50";
            window.I2cRegisterInput.Text = "10";
            window.I2cReadLengthInput.Text = "2";
            window.I2cReadButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitForUiActionAsync(window);
            Check(backend.LastI2cRead == (0x50, "10", 2) && window.I2cResultOutput.Text == "0102",
                "I2C register read dispatches address, raw register bytes and length");
            window.I2cWriteDataInput.Text = "AABB";
            window._messageBoxOverride = (_, _, _, _) => MessageBoxResult.Yes;
            window.I2cWriteButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitForUiActionAsync(window);
            window._messageBoxOverride = null;
            Check(backend.LastI2cWrite == (0x50, "10AABB"), "I2C write confirms then dispatches register and data bytes");

            window.FunctionMode_Click(window.GpioModeItem, new RoutedEventArgs());
            window.GpioReadButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitForUiActionAsync(window);
            Check(backend.GpioReadCount == 1 && window._gpioPins[0].IsOutput && window._gpioPins[1].IsHigh,
                "GPIO read reflects fake direction and data masks");
            window._gpioPins[2].Selected = true;
            window._gpioPins[2].IsOutput = true;
            window._gpioPins[2].IsHigh = true;
            window._messageBoxOverride = (_, _, _, _) => MessageBoxResult.Yes;
            window.GpioApplyButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitForUiActionAsync(window);
            window._messageBoxOverride = null;
            Check(backend.LastGpioWrite == (4, 4, 4) && (backend.GpioDirection & 0x03) == 0x01 &&
                (backend.GpioData & 0x03) == 0x02,
                "GPIO apply changes only selected pins and preserves all other pins");
            window.FunctionMode_Click(window.ProgrammerModeItem, new RoutedEventArgs());
            await window.RunJtagUiChecksAsync(backend);
            await window.RunPeripheralUiChecksAsync(backend);
            await window.RunNorOperationUiChecksAsync(backend, resultDirectory);
            await window.RunSerialEepromUiChecksAsync(backend);
            ChipCatalog referenceCatalog = window._catalog!;
            window.BusList.SelectedItem = "I2C EEPROM";
            await window.RunEepromReadChecksAsync(backend);
            window.Attach(await BufferDocument.CreateAsync(((ChipEntry)window.ChipList.SelectedItem).CapacityBytes, 0xA5));
            DocumentTab eepromImage = window.Current!;
            Check(window.WriteButton.IsEnabled,
                "I2C EEPROM write is available for a supported profile");
            JsonNode enabledCatalog = JsonNode.Parse(await File.ReadAllTextAsync(referenceCatalog.FilePath))!;
            JsonNode eepromEntry = enabledCatalog["chips"]!.AsArray().First(chip =>
                chip!["bus"]!.GetValue<string>() == "I2C_EEPROM")!;
            string eepromCatalogPath = Path.Combine(Path.GetTempPath(), $"eeprom-write-ui-fake-{Guid.NewGuid():N}.json");
            await File.WriteAllTextAsync(eepromCatalogPath, enabledCatalog.ToJsonString());
            window._catalog = ChipCatalog.Load(eepromCatalogPath);
            window.RefreshChipSelection();
            window._detectedI2c = (window._programmers.Current!.SessionId, [0x53]);
            Check(window.WriteButton.IsEnabled,
                "synthetic verified EEPROM profile enables bounded programming with fake I2C interfaces");
            window.ChipCapacityInput.Text = "1";
            await window.CheckRejectedProgrammerActionAsync(window.WriteButton, backend);
            Check(window.WriteButton.IsEnabled,
                "edited EEPROM capacity is validated on click");
            window.ChipCapacityInput.Text = ((ChipEntry)window.ChipList.SelectedItem).CapacityBytes.ToString(
                System.Globalization.CultureInfo.InvariantCulture);
            window.ReadOnlyCheck.IsChecked = true;
            await window.CheckRejectedProgrammerActionAsync(window.WriteButton, backend);
            Check(window.WriteButton.IsEnabled,
                "read-only input is validated on click");
            window.ReadOnlyCheck.IsChecked = false;
            Check(window.WriteButton.IsEnabled,
                "restoring the validated capacity and writable document re-enables EEPROM programming");
            backend.EepromBytes.Clear();
            backend.I2cProbeAddresses.Clear();
            window._messageBoxOverride = (_, _, _, _) => MessageBoxResult.Yes;
            window.WriteButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitForUiActionAsync(window);
            window._messageBoxOverride = null;
            Check(backend.EepromBytes.Count == eepromImage.Document.Length && backend.EepromBytes.Values.All(value => value == 0xA5) &&
                backend.I2cProbeAddresses.Contains(0x53),
                $"I2C EEPROM programming writes the selected bank/pin address, polls ACK, and verifies the range (bytes={backend.EepromBytes.Count}, values={string.Join(',', backend.EepromBytes.Values.Distinct())}, probes={string.Join(',', backend.I2cProbeAddresses.Select(value => value.ToString("X2")))}, status={window.StatusText.Text})");
            window._messageBoxOverride = (_, _, _, _) => MessageBoxResult.Yes;
            window.EraseButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); await WaitForUiActionAsync(window);
            window._messageBoxOverride = null;
            Check(backend.EepromBytes.Count == eepromImage.Document.Length && backend.EepromBytes.Values.All(value => value == 0xFF),
                "EEPROM FF clear uses the page-write and readback path");
            window.Documents.Remove(eepromImage);
            eepromImage.Document.Discard(); eepromImage.Dispose();
            window._catalog = referenceCatalog;
            File.Delete(eepromCatalogPath);
            window.RefreshChipSelection();
            window.BusList.SelectedItem = "SPI NOR";
            window.EditorTabs.SelectedItem = null;
            window.RefreshNorButtons();
            Check(window.Current is null && window.ReadNorButton.IsEnabled && window.VerifyNorButton.IsEnabled && window.BlankCheckNorButton.IsEnabled,
                "ordinary NOR actions remain clickable without a selected document");
            await window.CheckRejectedProgrammerActionAsync(window.VerifyNorButton, backend, noDialog: true);
            window.BusList.SelectedItem = "SPI NAND";
            Check(OrdinaryActionsEnabled(window), "ordinary toolbar remains clickable on NAND");
            await window.RunNandReadChecksAsync(backend, resultDirectory);
            window.BusList.SelectedItem = "I2C EEPROM";
            Check(OrdinaryActionsEnabled(window), "ordinary toolbar remains clickable on EEPROM");
            window.BusList.SelectedItem = "SPI NOR";
            backend.CanReadNorMemory = false;
            window.RefreshNorButtons();
            Check(OrdinaryActionsEnabled(window), "missing NOR exports are checked on click");
            await window.CheckRejectedProgrammerActionAsync(window.ReadNorButton, backend, noDialog: true);
            backend.CanReadNorMemory = true;
            window.RefreshNorButtons();
            await window.IdleAsync();
            window.Capture(Path.Combine(resultDirectory, "nor-id-enabled-fake.png"));
            window.ChipCapacityInput.Text = "4";
            int readsBeforeDefaultRead = backend.MemoryReadCount;
            window.ReadNorButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var readWait = System.Diagnostics.Stopwatch.StartNew();
            while (window._busy && readWait.Elapsed < TimeSpan.FromSeconds(10)) await Task.Delay(10);
            await window.IdleAsync();
            DocumentTab memoryRead = window.Current!;
            Check(readWait.Elapsed < TimeSpan.FromSeconds(10) && backend.MemoryReadCount == readsBeforeDefaultRead + 1 &&
                backend.MemoryReads[^1] == (NorReadCommand.Read03, 0u, 4) && memoryRead.Document.SavedPath is null &&
                memoryRead.Document.IsDirty && memoryRead.Document.Length == 4 && window.OwnedWindows.Count == 0,
                "read defaults to address zero through the selected chip capacity and opens an unsaved buffer without prompts");
            window.Documents.Remove(memoryRead);
            memoryRead.Document.Discard(); memoryRead.Dispose();
            window.ChipCapacityInput.Text = ((ChipEntry)window.ChipList.SelectedItem).CapacityBytes.ToString(System.Globalization.CultureInfo.InvariantCulture);
            window.ChipCapacityInput.Text = "4";
            int readsBeforeBlank = backend.MemoryReadCount;
            await window.DriveNorCheckAsync(false, [("查空结果", MessageBoxResult.OK)]);
            Check(backend.MemoryReadCount == readsBeforeBlank + 1,
                "whole-chip blank check starts directly without confirmation");
            window.ChipCapacityInput.Text = ((ChipEntry)window.ChipList.SelectedItem).CapacityBytes.ToString(System.Globalization.CultureInfo.InvariantCulture);

            window.Attach(await BufferDocument.CreateAsync(32, 0xFF));
            DocumentTab dirty = window.Current!;
            dirty.Editor.ModifyByte(0x5A, 7, 1);
            dirty.MarkDirty();
            Check(window.VerifyNorButton.IsEnabled, "selecting a working document enables NOR verification");
            await window.IdleAsync();
            window.Capture(Path.Combine(resultDirectory, "nor-verify-enabled-fake.png"));
            int readsBeforeVerify = backend.MemoryReadCount;
            backend.ReadByte = at => at == 7 ? (byte)0x5A : (byte)0xFF;
            window.ChipCapacityInput.Text = "32";
            var verifyMessages = await window.DriveNorCheckAsync(true, []);
            Check(verifyMessages.Count == 0 && backend.MemoryReadCount == readsBeforeVerify + 1 &&
                backend.MemoryReads[^1] == (NorReadCommand.Read03, 0u, 32) && dirty.Document.IsDirty &&
                window.StatusText.Text == $"校验通过：{32:N0} 字节。",
                "real NOR verification compares the whole current document from zero without prompts or result dialogs");
            backend.ReadByte = null;
            ChipEntry chip = (ChipEntry)window.ChipList.SelectedItem;
            NorReadPlan referencePlan = CreateNorReadPlan(window._catalog!, chip, 0x5A, 1);
            string snapshotPath;
            using (FrozenNorReference frozen = await window.FreezeNorReferenceAsync(dirty, 7, 1, CancellationToken.None))
            {
                snapshotPath = frozen.Path;
                byte[] frozenByte = new byte[1];
                await frozen.Stream.ReadExactlyAsync(frozenByte);
                string expectedHash = Convert.ToHexString(SHA256.HashData(new byte[] { 0x5A }));
                Check(frozenByte[0] == 0x5A && frozen.Sha256 == expectedHash,
                    $"frozen reference includes committed editor-cache bytes and hashes selected range (byte={frozenByte[0]:X2}, hash={frozen.Sha256}, expected={expectedHash})");
                dirty.Editor.ModifyByte(0xA5, 7, 1);
                NorRangeCheckResult frozenMatch = await window._programmers.VerifyNorAsync(
                    window._programmers.Current!.SessionId, referencePlan, frozen.Stream);
                Check(frozenMatch.IsComplete && frozenMatch.DifferenceCount == 0 && dirty.Document.IsDirty &&
                    dirty.Editor.GetByte(7, true).Item1 == 0xA5,
                    "verification reads a frozen document-to-chip mapping while preserving later unsaved edits");
            }
            Check(!File.Exists(snapshotPath), "snapshot handle DeleteOnClose removes its own temporary reference");
            NorReadPlan plan = CreateNorReadPlan(window._catalog!, chip, 0x123, 65539);
            int readsBeforeInvalidOutput = backend.MemoryReadCount;
            int documentsBeforeInvalidOutput = window.Documents.Count;
            foreach (string extension in new[] { ".hex", ".ihex", ".dat" })
            {
                string invalidOutput = Path.Combine(resultDirectory, "must-not-read" + extension);
                bool rejected = false;
                try { await window.ReadNorIntoNewDocumentAsync(window._programmers.Current!.SessionId, plan, invalidOutput, CancellationToken.None); }
                catch (InvalidOperationException) { rejected = true; }
                Check(rejected && backend.MemoryReadCount == readsBeforeInvalidOutput && !File.Exists(invalidOutput + ".partial") &&
                    window.Documents.Count == documentsBeforeInvalidOutput && dirty.Document.IsDirty,
                    "non-BIN output is rejected before bus access or document changes");
            }
            Check(ValidateNorReadDestination(Path.Combine(resultDirectory, "case.BIN")).EndsWith("case.BIN", StringComparison.Ordinal),
                "raw BIN destination extension is case-insensitive");
            string output = Path.Combine(resultDirectory, "nor-read-fake.bin");
            int readsBeforeRead = backend.MemoryReadCount;
            backend.BeforeMemoryReadAsync = async (address, _) =>
            {
                if (address != 0x10123) return;
                await window.Dispatcher.InvokeAsync(() =>
                {
                    Check(window.Current is { IsReading: true } preview && preview != dirty && preview.Editor.ReadOnlyMode &&
                        preview.Editor.Length == 65536 && preview.Document.Length == 65536 &&
                        preview.Editor.GetByte(65535, true).Item1 == (byte)(plan.Address + 65535),
                        "NOR durable first chunk is visible read-only before the second transfer without unread padding");
                    window.Capture(Path.Combine(resultDirectory, "programmer-live-hex-received-prefix.png"));
                });
            };
            int documentsBeforeRead = window.Documents.Count;
            Check(await window.ExecuteAsync("UI fake NOR 分块读取…", token => window.ReadNorIntoNewDocumentAsync(
                window._programmers.Current!.SessionId, plan, output, token)), "online shared read action succeeds");
            backend.BeforeMemoryReadAsync = null;
            Check(window.Documents.Count == documentsBeforeRead + 1 && window.Current != dirty && dirty.Document.IsDirty &&
                dirty.Editor.GetByte(7, true).Item1 == 0xA5,
                "read opens a new document and preserves existing unsaved editor bytes");
            byte[] data = await File.ReadAllBytesAsync(output);
            Check(data.Length == plan.Length && data.Select((value, i) => value == (byte)(plan.Address + i)).All(v => v) &&
                backend.MemoryReadCount == readsBeforeRead + 2 && !File.Exists(output + ".partial") && File.Exists(output + ".read.json"),
                "two exact chunks promote a complete output and metadata");
            Check(window.Current!.Editor.Length == plan.Length && window.Current.Editor.GetByte(65538, true).Item1 == (byte)(plan.Address + 65538),
                "new editor renders the returned NOR bytes");
            await window.IdleAsync();
            window.Capture(Path.Combine(resultDirectory, "nor-read-completed-fake.png"));

            backend.FailReadAddress = 0x10123;
            string failedOutput = Path.Combine(resultDirectory, "nor-read-failed-fake.bin");
            int documents = window.Documents.Count;
            bool failed = false;
            try { await window.ReadNorIntoNewDocumentAsync(window._programmers.Current!.SessionId, plan, failedOutput, CancellationToken.None); }
            catch (IOException) { failed = true; }
            Check(failed && window.Documents.Count == documents && dirty.Document.IsDirty &&
                !File.Exists(failedOutput) && new FileInfo(failedOutput + ".partial").Length == 65536 && File.Exists(failedOutput + ".partial.json"),
                "failed read retains only its valid partial output and never changes documents");

            backend.FailReadAddress = null;
            string canceledOutput = Path.Combine(resultDirectory, "nor-read-canceled-fake.bin");
            DocumentTab? previouslySelectedTab = window.Current;
            backend.BeforeMemoryReadAsync = async (at, token) =>
            {
                if (at != 0x10123) return;
                await window.Dispatcher.InvokeAsync(() =>
                {
                    Check(window.Current is { IsReading: true } preview && preview.Editor.Length == NorReadPlan.ChunkBytes &&
                        preview.Editor.ReadOnlyMode, "NOR cancel operates on a received-prefix preview");
                    window.CancelButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    window.CancelButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Check(!window.CancelButton.IsEnabled, "stop is disabled while cancellation finishes");
                });
                await Task.Delay(Timeout.Infinite, token).ConfigureAwait(false);
            };
            var cancelMessages = new List<string>();
            window._messageBoxOverride = (_, caption, _, _) => { cancelMessages.Add(caption); return MessageBoxResult.OK; };
            bool readCanceled = !await window.ExecuteAsync("UI fake NOR 取消读取…", token => window.ReadNorIntoNewDocumentAsync(
                window._programmers.Current!.SessionId, plan, canceledOutput, token));
            window._messageBoxOverride = null;
            backend.BeforeMemoryReadAsync = null;
            Check(readCanceled && cancelMessages.Count == 0 && window.Documents.Count == documents + 1 &&
                window.Current is { IsReading: false, IsPartialRead: true } canceledPreview && canceledPreview.Editor.ReadOnlyMode &&
                canceledPreview.Document.Length == NorReadPlan.ChunkBytes &&
                canceledPreview.Document.WorkingStream.Length == NorReadPlan.ChunkBytes &&
                Enumerable.Range(0, NorReadPlan.ChunkBytes).All(i => canceledPreview.Editor.GetByte(i, true).Item1 == (byte)(plan.Address + i)) &&
                previouslySelectedTab is not null && window.Documents.Contains(previouslySelectedTab) &&
                window.StatusText.Text == "已取消。" &&
                !File.Exists(canceledOutput) && new FileInfo(canceledOutput + ".partial").Length == NorReadPlan.ChunkBytes,
                "manual stop preserves exactly the received HEX prefix read-only, keeps the prior tab, and opens no error dialog");
            await window.RunNorCompareChecksAsync(backend, resultDirectory);

            // Mutate the supplied catalog for synthetic UI checks, never maintain another chip table.
            JsonNode variant = JsonNode.Parse(await File.ReadAllTextAsync(window._catalog!.FilePath))!;
            JsonNode[] norChips = variant["chips"]!.AsArray().Where(c => c!["bus"]!.GetValue<string>() == "SPI_NOR").Select(c => c!).ToArray();
            foreach (JsonNode norChip in norChips)
            {
                norChip["clockHz"] = 400000;
                norChip["voltageMv"]!["min"] = 1800;
                norChip["voltageMv"]!["max"] = 1890;
                norChip["voltageMv"]!["selected"] = 1890;
                norChip["manufacturer"] = "UI fake";
                norChip["model"] = "Synthetic NOR (software check only)";
                norChip.AsObject().Remove("norStatusEditor");
                norChip.AsObject().Remove("norStatus");
                norChip.AsObject().Remove("statusRegisters");
            }
            string lowClockPath = Path.Combine(resultDirectory, "nor-low-clock-fake.json");
            await File.WriteAllTextAsync(lowClockPath, variant.ToJsonString());
            window._catalog = ChipCatalog.Load(lowClockPath);
            window.RefreshChipSelection();
            window.CheckChipSearch(resultDirectory, "chip-search-voltage-fake.png");
            bool lowClockRejected = false;
            try { CreateNorReadPlan(window._catalog, (ChipEntry)window.ChipList.SelectedItem, 0, 1); }
            catch (NotSupportedException) { lowClockRejected = true; }
            Check(lowClockRejected && window.ReadNorButton.IsEnabled && window.ChipDetails.Text.Contains("1.89 V", StringComparison.Ordinal),
                "low configured clock fails closed and millivolt requirements retain display precision");

            foreach (JsonNode norChip in norChips)
            {
                norChip["clockHz"] = 1000000;
                JsonNode parameters = variant["protocolProfiles"]![norChip["profile"]!.GetValue<string>()]!["parameters"]!;
                parameters["addressStrategy"] = "4-byte-opcodes";
                parameters["readOpcode"] = "13";
                parameters["programOpcode"] = "12";
                norChip["geometry"]!["capacityBytes"] = 32L << 20;
                foreach (JsonNode erase in norChip["geometry"]!["eraseTypes"]!.AsArray().Select(e => e!))
                    erase["opcode"] = erase["sizeBytes"]!.GetValue<long>() switch { 4096 => "21", 32768 => "5C", 65536 => "DC", _ => throw new InvalidDataException("Unexpected synthetic NOR erase size.") };
            }
            string fourBytePath = Path.Combine(resultDirectory, "nor-four-byte-fake.json");
            await File.WriteAllTextAsync(fourBytePath, variant.ToJsonString());
            window._catalog = ChipCatalog.Load(fourBytePath);
            window.RefreshChipSelection();
            Check(window.ReadNorButton.IsEnabled, "validated dedicated four-byte profile enables the read action");
            DocumentTab? selectedNorTab = window.Current;
            DocumentTab[] norTabs = window.Documents.ToArray();
            foreach (DocumentTab tab in norTabs) window.Documents.Remove(tab);
            ChipEntry syntheticNor = (ChipEntry)window.ChipList.SelectedItem;
            window.ChipCapacityInput.Text = syntheticNor.CapacityBytes.ToString(System.Globalization.CultureInfo.InvariantCulture);
            Check(window.Current is null && window.EraseButton.IsEnabled && window.WriteButton.IsEnabled,
                "NOR write and erase remain enabled without a document");
            window.ChipCapacityInput.Text = "0";
            int invalidCapacityTransfers = backend.SpiRequests.Count;
            window._messageBoxOverride = (_, _, _, _) => MessageBoxResult.OK;
            window.EraseButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitForUiActionAsync(window);
            window._messageBoxOverride = null;
            Check(backend.SpiRequests.Count == invalidCapacityTransfers,
                "invalid capacity is rejected before any erase transaction");
            window.ChipCapacityInput.Text = syntheticNor.CapacityBytes.ToString(System.Globalization.CultureInfo.InvariantCulture);
            int noDocumentWrites = backend.SpiRequests.Count;
            window._messageBoxOverride = (_, _, _, _) => MessageBoxResult.OK;
            window.WriteButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await window.IdleAsync();
            window._messageBoxOverride = null;
            Check(backend.SpiRequests.Count == noDocumentWrites,
                "NOR write without an input document does not dispatch a target transaction");
            var erasePrompts = new List<string>();
            int eraseTransfers = backend.SpiRequests.Count;
            int eraseReads = backend.MemoryReadCount;
            window._messageBoxOverride = (message, _, _, _) =>
            {
                erasePrompts.Add(message);
                return MessageBoxResult.No;
            };
            window.EraseButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            window._messageBoxOverride = null;
            Check(erasePrompts.Count == 1 && erasePrompts[0].Contains(
                    $"整片：{syntheticNor.CapacityBytes:N0} 字节", StringComparison.Ordinal) &&
                backend.SpiRequests.Count == eraseTransfers && backend.MemoryReadCount == eraseReads,
                "NOR erase confirmation shows the exact range and declining sends no transfer");
            window.Attach(await BufferDocument.CreateAsync(32, 0xFF));
            DocumentTab shortImage = window.Current!;
            Check(window.EraseButton.IsEnabled && window.WriteButton.IsEnabled,
                "NOR write/erase remain enabled independently of input-document length; the write handler checks the requested length");
            int shortImageWrites = backend.SpiRequests.Count;
            window._messageBoxOverride = (_, _, _, _) => MessageBoxResult.OK;
            window.WriteButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitForUiActionAsync(window);
            window._messageBoxOverride = null;
            Check(backend.SpiRequests.Count == shortImageWrites,
                "NOR write with a short input document is rejected before target transactions");
            window.Documents.Remove(shortImage);
            shortImage.Document.Discard(); shortImage.Dispose();
            foreach (DocumentTab tab in norTabs) window.Documents.Add(tab);
            window.EditorTabs.SelectedItem = selectedNorTab;
            window.RefreshNorButtons();
            NorReadPlan fourBytePlan = CreateNorReadPlan(window._catalog, (ChipEntry)window.ChipList.SelectedItem, 0x1000001, 3);
            backend.FailReadAddress = null;
            int readsBeforeFourByte = backend.MemoryReadCount;
            string fourByteOutput = Path.Combine(resultDirectory, "nor-read-four-byte-fake.bin");
            Check(await window.ExecuteAsync("UI fake NOR 专用 13 读取…", token => window.ReadNorIntoNewDocumentAsync(
                window._programmers.Current!.SessionId, fourBytePlan, fourByteOutput, token)), "dedicated four-byte UI action succeeds");
            byte[] fourByteData = await File.ReadAllBytesAsync(fourByteOutput);
            Check(backend.MemoryReadCount == readsBeforeFourByte + 1 && backend.LastReadCommand == NorReadCommand.Read13 &&
                backend.LastReadAddress == 0x1000001 && fourByteData.SequenceEqual(new byte[] { 1, 2, 3 }),
                $"dedicated 13 preserves the full address above 16 MiB (count={backend.MemoryReadCount - readsBeforeFourByte}, command={backend.LastReadCommand}, address=0x{backend.LastReadAddress:X}, bytes={Convert.ToHexString(fourByteData)})");
            Check(window.Documents.Count == norTabs.Length + 1 && dirty.Document.IsDirty && dirty.Editor.GetByte(7, true).Item1 == 0xA5,
                $"dedicated 13 attaches a new document without disturbing edits (documents={window.Documents.Count}, dirty={dirty.Document.IsDirty}, byte={dirty.Editor.GetByte(7, true).Item1:X2})");
            await window.IdleAsync();
            window.Capture(Path.Combine(resultDirectory, "nor-read-four-byte-completed-fake.png"));
            const int highLength = 0x1000004;
            window.Attach(await BufferDocument.CreateAsync(highLength, 0xFF));
            DocumentTab highReference = window.Current!;
            highReference.Editor.ModifyByte(0x5A, 0x1000001, 1);
            highReference.MarkDirty();
            backend.ReadByte = at => at == 0x1000001 ? (byte)0x5A : (byte)0xFF;
            backend.MemoryReads.Clear();
            window.ChipCapacityInput.Text = highLength.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var highVerify = await window.DriveNorCheckAsync(true, []);
            var highReads = Enumerable.Range(0, highLength / NorReadPlan.ChunkBytes + 1).Select(i =>
                (NorReadCommand.Read13, (uint)(i * NorReadPlan.ChunkBytes), Math.Min(NorReadPlan.ChunkBytes, highLength - i * NorReadPlan.ChunkBytes))).ToArray();
            Check(backend.MemoryReads.SequenceEqual(highReads) && highVerify.Count == 0 &&
                window.StatusText.Text == $"校验通过：{highLength:N0} 字节。" &&
                highReference.Document.IsDirty && dirty.Document.IsDirty &&
                dirty.Editor.GetByte(7, true).Item1 == 0xA5,
                "whole-chip verification crosses 16 MiB using dedicated Read13 and preserves edits");
            await window.IdleAsync();
            window.Capture(Path.Combine(resultDirectory, "nor-verify-four-byte-result-fake.png"));
            backend.MemoryReads.Clear();
            backend.ReadByte = at => at == 0x1000001 ? (byte)0x5B : at == 0x1000003 ? (byte)0xFE : (byte)0xFF;
            var highMismatch = await window.DriveNorCheckAsync(true, []);
            Check(backend.MemoryReads.SequenceEqual(highReads) && highMismatch.Count == 0 &&
                window.StatusText.Text == $"校验失败：差异字节总数 {2:N0}。首处芯片地址 0x01000001，文档偏移 0x1000001；期望 5A，实际 5B。",
                "automatic Read13 mismatch reports the exact total and high-address file-offset mapping without dialogs");
            backend.MemoryReads.Clear();
            backend.ReadByte = _ => 0xFF;
            window.ChipCapacityInput.Text = highLength.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var highBlank = await window.DriveNorCheckAsync(false, [("查空结果", MessageBoxResult.OK)]);
            Check(backend.MemoryReads.SequenceEqual(highReads) &&
                highBlank is [{ Text: "芯片为空", Image: MessageBoxImage.Information }] && window.StatusText.Text == "芯片为空",
            "whole-chip blank check crosses 16 MiB using dedicated Read13 without range prompts");
            await window.CheckBackgroundDiscoveryAsync(backend);
        }
        finally
        {
            window._catalogTimer.Stop();
            await window.StopDiscoveryAsync();
            await window._programmers.DisposeAsync();
            foreach (var tab in window.Documents) { tab.Document.Discard(); tab.Dispose(); }
            window._closeApproved = true;
            window.Close();
            File.Delete(referenceCatalogPath);
        }
    }

    private static async Task WaitForUiActionAsync(MainWindow window)
    {
        var timeout = System.Diagnostics.Stopwatch.StartNew();
        while (window._busy && timeout.Elapsed < TimeSpan.FromSeconds(10)) await Task.Delay(10);
        Check(timeout.Elapsed < TimeSpan.FromSeconds(10), "debug action completes");
        await window.IdleAsync();
    }

    private sealed class UiCheckBackend : IProgrammerBackend, IProgrammerNorIdReader, IProgrammerNorMemoryReader,
        IProgrammerSpiDebugger, IProgrammerI2cDebugger, IProgrammerI2cAddressProbe, IProgrammerGpioDebugger, IProgrammerJtagDebugger,
        IProgrammerI2cTransactionDebugger, IProgrammerGpioInterruptDebugger, IProgrammerGpioPinMap, IProgrammerGpioTransaction
    {
        public string Id => "ui-check";
        public string DisplayName => "Offline UI check";
        public ProgrammerConnection? Connection { get; private set; }
        public int ScanCount { get; private set; }
        public bool ExposeSpiDevice { get; set; }
        public bool ExposeGpioDevice { get; set; }
        public byte[] JedecId { get; set; } = [0xEF, 0x40, 0x17];
        public int IdentificationCount { get; set; }
        public Exception? IdentificationError { get; set; }
        public int MemoryReadCount { get; private set; }
        public byte LastReadClock { get; private set; }
        public NorReadCommand LastReadCommand { get; private set; }
        public uint LastReadAddress { get; private set; }
        public List<(NorReadCommand Command, uint Address, int Length)> MemoryReads { get; } = [];
        public bool CanDebugSpi => Connection is not null;
        public bool CanDebugI2c => Connection is not null;
        public bool CanProbeI2cAddress => Connection is not null;
        public bool CanDebugGpio => Connection is not null;
        public bool AllowJtag { get; set; } = true;
        public bool CanDebugJtag => AllowJtag && Connection?.Device.Functions.HasFlag(ProgrammerFunctions.Jtag) == true;
        public JtagTapState? JtagState { get; private set; }
        public byte JtagClock { get; private set; }
        public (JtagRegister Register, string Output, int Bits, JtagTapState End) LastJtagShift { get; private set; }
        public List<(SpiTransferKind Kind, string Output, int InputLength)> SpiRequests { get; } = [];
        public Func<SpiTransferKind, byte[], int, CancellationToken, Task<byte[]>>? SpiTransferOverride { get; set; }
        public SpiDebugSettings? LastSpiSettings { get; private set; }
        public bool CanDebugI2cTransactions => Connection is not null;
        public (string Output, I2cReadBoundary Boundary) LastI2cTransaction { get; private set; }
        public bool NackI2cTransaction { get; set; }
        public bool CanWatchGpioInterrupts => Connection is not null;
        public IReadOnlyList<GpioPinDescription> GpioPins { get; } = [new(0, 1, "GPIO0")];
        public bool InterruptDisposed { get; private set; }
        public int I2cScanCount { get; private set; }
        public (byte Address, string Register, int Length) LastI2cRead { get; private set; }
        public Func<byte, byte[], int, CancellationToken, Task<byte[]>>? I2cReadOverride { get; set; }
        public (byte Address, string Payload) LastI2cWrite { get; private set; }
        public Dictionary<(byte Address, int Offset), byte> EepromBytes { get; } = [];
        public List<byte> I2cProbeAddresses { get; } = [];
        public int GpioReadCount { get; private set; }
        public Func<CancellationToken, Task<GpioState>>? GpioReadOverride { get; set; }
        public bool CanTransactGpio => Connection is not null;
        public int GpioTransactionCount { get; private set; }
        public async Task<T> ExecuteGpioTransactionAsync<T>(Func<IProgrammerGpioDebugger, CancellationToken, Task<T>> operation, CancellationToken token = default)
        { token.ThrowIfCancellationRequested(); GpioTransactionCount++; return await operation(this, token); }
        public byte GpioDirection { get; private set; } = 0x01;
        public byte GpioData { get; private set; } = 0x02;
        public (byte Enable, byte Output, byte Data) LastGpioWrite { get; private set; }
        public Func<uint, byte>? ReadByte { get; set; }
        public Func<uint, CancellationToken, Task>? BeforeMemoryReadAsync { get; set; }
        public bool CanReadNorMemory { get; set; } = true;
        public uint? FailReadAddress { get; set; }
        public bool FailNextConnect { get; set; }
        public bool FailNextDisconnect { get; set; }
        public ProgrammerDevice Device(ProgrammerFunctions functions, bool known = true) => new(Id, 0,
            "offline-ui-check", "UI check adapter", functions, known, "Fake adapter — no native library or hardware access.");
        public Task<ProgrammerScanResult> ScanAsync(CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            ScanCount++;
            ProgrammerDevice[] devices = ExposeSpiDevice
                ? [Device(ProgrammerFunctions.Spi | ProgrammerFunctions.I2c | ProgrammerFunctions.Jtag | (ExposeGpioDevice ? ProgrammerFunctions.Gpio : ProgrammerFunctions.None))]
                : [];
            return Task.FromResult(new ProgrammerScanResult(devices, []));
        }
        public Task<ProgrammerConnection> ConnectAsync(ProgrammerDevice device, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            if (Connection is not null) throw new InvalidOperationException("Already connected.");
            if (FailNextConnect)
            {
                FailNextConnect = false;
                throw new IOException("Offline fake connect failure.");
            }
            Connection = new ProgrammerConnection(Guid.NewGuid(), device);
            return Task.FromResult(Connection);
        }
        public Task DisconnectAsync(CancellationToken token = default)
        {
            if (FailNextDisconnect)
            {
                FailNextDisconnect = false;
                throw new IOException("Offline fake cleanup failure.");
            }
            Connection = null;
            return Task.CompletedTask;
        }
        public Task<string> DiagnoseAsync(CancellationToken token = default) => Task.FromResult("Fake adapter; no native hardware.");
        public Task<byte[]> ReadJedecIdAsync(CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            IdentificationCount++;
            if (IdentificationError is { } error) throw error;
            return Task.FromResult(JedecId.ToArray());
        }
        public async Task<byte[]> ReadNorMemoryAsync(NorReadCommand command, uint address, int length, CancellationToken token = default, byte clock = 7)
        {
            token.ThrowIfCancellationRequested();
            NorReadPlan.BuildPrefix(command, address, length);
            MemoryReadCount++;
            LastReadClock = clock;
            LastReadCommand = command;
            LastReadAddress = address;
            MemoryReads.Add((command, address, length));
            if (BeforeMemoryReadAsync is { } before) await before(address, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (FailReadAddress is { } failure && address >= failure) throw new IOException("Fake NOR transfer failed.");
            var readByte = ReadByte;
            return Enumerable.Range(0, length).Select(i => readByte?.Invoke(address + (uint)i) ?? (byte)(address + i)).ToArray();
        }
        public Task<byte[]> ExecuteSpiTransferAsync(SpiTransferKind kind, byte[] output, int inputLength,
            SpiDebugSettings? settings = null, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            SpiRequests.Add((kind, Convert.ToHexString(output), inputLength));
            LastSpiSettings = settings;
            if (SpiTransferOverride is { } transfer) return transfer(kind, output, inputLength, token);
            return Task.FromResult(Enumerable.Range(1, inputLength).Select(value => (byte)value).ToArray());
        }
        public Task<byte[]> ScanI2cAsync(I2cSpeed speed = I2cSpeed.KHz100, CancellationToken token = default)
        { token.ThrowIfCancellationRequested(); I2cScanCount++; return Task.FromResult(new byte[] { 0x20, 0x50 }); }
        public Task WriteI2cAsync(byte address, byte[] payload, I2cSpeed speed = I2cSpeed.KHz100, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            LastI2cWrite = (address, Convert.ToHexString(payload));
            if (payload.Length > 2)
            {
                int offset = (payload[0] << 8) | payload[1];
                for (int i = 2; i < payload.Length; i++) EepromBytes[(address, offset + i - 2)] = payload[i];
            }
            return Task.CompletedTask;
        }
        public Task<byte[]> ReadI2cAsync(byte address, byte[] registerAddress, int length, I2cSpeed speed = I2cSpeed.KHz100,
            CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            LastI2cRead = (address, Convert.ToHexString(registerAddress), length);
            if (I2cReadOverride is { } read) return read(address, registerAddress, length, token);
            int offset = registerAddress.Aggregate(0, (value, next) => (value << 8) | next);
            byte[] data = Enumerable.Range(0, length).Select(i => EepromBytes.TryGetValue((address, offset + i), out byte value)
                ? value : (byte)(i + 1)).ToArray();
            return Task.FromResult(data);
        }
        public Task<bool> ProbeI2cAddressAsync(byte address, I2cSpeed speed = I2cSpeed.KHz100, CancellationToken token = default)
        { token.ThrowIfCancellationRequested(); I2cProbeAddresses.Add(address); return Task.FromResult(true); }
        public async Task<I2cTransactionResult> ExecuteI2cTransactionAsync(byte address, byte[] output, int inputLength,
            I2cReadBoundary boundary = I2cReadBoundary.RepeatedStart, I2cSpeed speed = I2cSpeed.KHz100, CancellationToken token = default)
        {
            LastI2cTransaction = (Convert.ToHexString(output), boundary);
            uint expected = (uint)(output.Length + (inputLength > 0 && output.Length > 0 ? 2 : 1));
            if (NackI2cTransaction) return new([], 0, expected);
            if (inputLength > 0) return new(await ReadI2cAsync(address, output, inputLength, speed, token), expected, expected);
            await WriteI2cAsync(address, output, speed, token); return new([], expected, expected);
        }
        public Task<IGpioInterruptSubscription> StartGpioInterruptsAsync(GpioInterruptSettings settings, CancellationToken token = default)
        { _ = settings.PinMask; InterruptDisposed = false; return Task.FromResult<IGpioInterruptSubscription>(new UiInterruptSubscription(this, Connection!.SessionId)); }
        private sealed class UiInterruptSubscription(UiCheckBackend backend, Guid sessionId) : IGpioInterruptSubscription
        {
            public Guid SessionId => sessionId;
            public long DroppedEvents => 3;
            public async IAsyncEnumerable<GpioInterruptEvent> ReadEventsAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token = default)
            {
                yield return new(sessionId, DateTimeOffset.UtcNow, [0, 1, 2, 3, 4, 5, 6, 7]);
                await Task.Delay(Timeout.Infinite, token);
            }
            public ValueTask DisposeAsync() { backend.InterruptDisposed = true; return ValueTask.CompletedTask; }
        }
        public Task<GpioState> ReadGpioAsync(CancellationToken token = default)
        { token.ThrowIfCancellationRequested(); GpioReadCount++; return GpioReadOverride?.Invoke(token) ?? Task.FromResult(new GpioState(GpioDirection, GpioData)); }
        public Task SetGpioAsync(byte enableMask, byte outputMask, byte dataMask, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            LastGpioWrite = (enableMask, outputMask, dataMask);
            GpioDirection = (byte)((GpioDirection & ~enableMask) | (outputMask & enableMask));
            GpioData = (byte)((GpioData & ~enableMask) | (dataMask & enableMask));
            return Task.CompletedTask;
        }
        public Task<byte> ConfigureJtagAsync(byte clock = 0, CancellationToken token = default)
        { token.ThrowIfCancellationRequested(); JtagClock = clock; JtagState = JtagTapState.TestLogicReset; return Task.FromResult(clock); }
        public Task ResetJtagAsync(bool pulseTrst = false, CancellationToken token = default)
        { token.ThrowIfCancellationRequested(); JtagState = JtagTapState.TestLogicReset; return Task.CompletedTask; }
        public Task MoveJtagStateAsync(JtagTapState state, CancellationToken token = default)
        { token.ThrowIfCancellationRequested(); JtagState = state; return Task.CompletedTask; }
        public Task RunJtagIdleAsync(int cycles, CancellationToken token = default)
        { token.ThrowIfCancellationRequested(); JtagState = JtagTapState.RunTestIdle; return Task.CompletedTask; }
        public Task<JtagChainDevice[]> ScanJtagChainAsync(int maximumDevices = 16, CancellationToken token = default)
        { token.ThrowIfCancellationRequested(); JtagState = JtagTapState.RunTestIdle; return Task.FromResult(new JtagChainDevice[] { new(0, 0x149511C3), new(1, null) }); }
        public Task<byte[]> ShiftJtagAsync(JtagRegister register, byte[] output, int bitLength,
            JtagTapState endState = JtagTapState.RunTestIdle, CancellationToken token = default)
        { token.ThrowIfCancellationRequested(); LastJtagShift = (register, Convert.ToHexString(output), bitLength, endState); JtagState = endState; return Task.FromResult(output.ToArray()); }
        public ValueTask DisposeAsync()
        {
            Connection = null;
            return ValueTask.CompletedTask;
        }
    }
}
