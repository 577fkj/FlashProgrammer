using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using FlashProgrammer.Chips;
using FlashProgrammer.Core.Documents;

namespace FlashProgrammer.App;

public partial class MainWindow
{
    private async Task CheckCatalogReloadAsync()
    {
        ChipCatalog previous = _catalog!;
        ChipEntry imported = previous.SelectableChips.First(c => c.IsImported && c.Bus == "AVR");
        SelectChip(imported);
        Check(previous.FilePath == Path.Combine(AppContext.BaseDirectory, "chips.json"), "catalog comes from the application directory");
        _catalogWriteTimeUtc = null;
        Check(await ExecuteAsync("UI 芯片库后台重载检查…", async _ =>
        {
            await LoadCatalogAsync();
            Check(ReferenceEquals(previous, _catalog), "catalog reload does not replace an active operation's catalog");
        }), "catalog reload guard check");
        var watch = Stopwatch.StartNew();
        while (ReferenceEquals(previous, _catalog) && watch.Elapsed < TimeSpan.FromSeconds(5)) await Task.Delay(20);
        Check(!ReferenceEquals(previous, _catalog) && _catalog!.Sha256 == previous.Sha256,
            "real catalog timer reloads a changed file stamp without changing the source file");
        Check(ChipList.SelectedItem is ChipEntry reloaded && reloaded.Key == imported.Key &&
            _catalog.SelectableChips.Contains(reloaded) && BusList.SelectedItem as string == imported.TypeName,
            "catalog reload preserves an imported chip selection using the new snapshot");
        previous = _catalog;
        await LoadCatalogAsync();
        Check(ReferenceEquals(previous, _catalog), "unchanged catalog is not reparsed");
    }

    private async Task CheckCancelActionAsync()
    {
        var messages = new List<string>();
        _messageBoxOverride = (_, caption, _, _) => { messages.Add(caption); return MessageBoxResult.OK; };
        try
        {
            bool completed = await ExecuteAsync("UI 手动终止检查…", token =>
            {
                Check(!ReadNorButton.IsEnabled && !WriteButton.IsEnabled && !EraseButton.IsEnabled && !VerifyNorButton.IsEnabled &&
                    !BlankCheckNorButton.IsEnabled && !IdentifyButton.IsEnabled && !NorFlowWriteItem.IsEnabled,
                    "busy state disables ordinary toolbar, menu and bus-specific operations");
                CancelButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(token.IsCancellationRequested && !CancelButton.IsEnabled, "stop requests cancellation once");
                return Task.FromCanceled(token);
            });
            Check(!completed && messages.Count == 0 && !_busy && _operation is null && MainMenu.IsEnabled &&
                WorkArea.IsEnabled && !CancelButton.IsEnabled && StatusText.Text == "已取消。",
                "cancelled task does not escape the UI action or produce an error dialog");
        }
        finally { _messageBoxOverride = null; }
    }

    private async Task CheckPresentationAsync(string resultDirectory)
    {
        Check(ProgrammerFileMenu.Items.OfType<MenuItem>().Select(item => (string)item.Header).SequenceEqual(
            new[] { "新建", "打开…", "保存", "另存为…", "关闭", "退出" }), "file menu contains the document actions and exit");
        Check(ProgrammerEditMenu.Items.OfType<MenuItem>().Select(item => (string)item.Header).SequenceEqual(
            new[] { "查找…", "替换…", "跳转…", "撤销", "重做", "只读查看", "选择范围…", "填充所选缓冲区…", "比较文件…" }),
            "edit menu contains only editing actions");
        await CheckPaneResizingAsync(resultDirectory);
        Check(FindName("ChipsGrid") is null && FindName("CatalogPathText") is null && FindName("ScanButton") is null &&
            FindName("DisconnectButton") is null,
            "catalog tab and manual device refresh controls are removed");
        Check(ConnectButton.ActualHeight == 38 && ConnectButton.Content is TextBlock { FontSize: 18 },
            "connection button has a full-height icon target");
        Check(OptionsMenu.Items.Contains(DiagnosticsMenuItem) && (string)DiagnosticsMenuItem.Header == "设备诊断",
            "device diagnostics is in the options menu");
        Check(LogTextBox.IsReadOnly &&
            new TextRange(LogTextBox.Document.ContentStart, LogTextBox.Document.ContentEnd).Text.TrimEnd('\r', '\n') == string.Join(Environment.NewLine, _logs),
            "log is selectable, copyable plain text with one line per entry");
        foreach (Button button in new[] { ProgramFlowButton, StatusRegisterButton })
        {
            ContextMenu menu = button.ContextMenu!;
            try
            {
                if (button == ProgramFlowButton) button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                else { menu.PlacementTarget = button; menu.IsOpen = true; }
                await IdleAsync();
                await Task.Delay(250);
                Check((button.Content is Image || button.Content is TextBlock { FontFamily.Source: "Segoe MDL2 Assets" }) &&
                    button.FontFamily.Source != "Segoe MDL2 Assets" &&
                    menu.Items.OfType<MenuItem>().All(item => item.FontFamily.Source != "Segoe MDL2 Assets"),
                    "Chinese menu labels do not inherit the icon-only font");
                CaptureElement(menu, Path.Combine(resultDirectory, button == ProgramFlowButton ? "program-flow-menu-dark.png" : "status-register-menu-dark.png"));
            }
            finally { menu.IsOpen = false; }
        }
    }

    private async Task CheckDocumentTabsAsync(string hexPath, string resultDirectory)
    {
        static Button? FindCloseButton(DependencyObject parent)
        {
            if (parent is Button { Name: "CloseTabButton" } button) return button;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
                if (FindCloseButton(VisualTreeHelper.GetChild(parent, i)) is { } found) return found;
            return null;
        }
        DocumentTab? previous = Current;
        MenuItem previousTheme = AutoThemeOption.IsChecked == true ? AutoThemeItem : _dark ? DarkThemeItem : LightThemeItem;
        var bin = Attach(await BufferDocument.CreateAsync(16, 0xFF));
        await bin.Document.SaveAsync(Path.Combine(resultDirectory, "tab-close.bin"));
        bin.RefreshTitle();
        var hex = Attach(await BufferDocument.OpenAsync(hexPath));
        try
        {
            await IdleAsync();
            var binClose = FindCloseButton((DependencyObject)EditorTabs.ItemContainerGenerator.ContainerFromItem(bin));
            var hexClose = FindCloseButton((DependencyObject)EditorTabs.ItemContainerGenerator.ContainerFromItem(hex));
            foreach (bool theme in new[] { false, true })
            {
                (theme ? DarkThemeItem : LightThemeItem).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                await IdleAsync();
                Check(new[] { binClose, hexClose }.All(button => button is { IsVisible: true, ActualWidth: 24, ActualHeight: 24 } &&
                    button.Content is TextBlock { Text: "\uE711" }), "BIN and HEX tabs render close buttons in both themes");
                Check(new[] { ChipPaneSplitter, LogPaneSplitter }.All(splitter =>
                    splitter.Background is SolidColorBrush { Color.A: 0 }), "pane dividers are transparent in both themes");
                Capture(Path.Combine(resultDirectory, theme ? "document-tabs-dark.png" : "document-tabs-light.png"));
            }
            Check(await ExecuteAsync("UI 标签关闭检查…", _ =>
            {
                hexClose!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(Documents.Contains(hex), "busy operation prevents closing a tab");
                return Task.CompletedTask;
            }), "busy tab close check completes");
            binClose!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(!Documents.Contains(bin) && Current == hex, "close button targets its inactive tab, not the current tab");
            hex.Editor.ModifyByte(0x5A, 0, 1);
            hex.MarkDirty();
            int prompts = 0;
            MessageBoxResult response = MessageBoxResult.Cancel;
            _messageBoxOverride = (text, caption, buttons, _) =>
            {
                Check(caption == "保留修改" && text.Contains(hex.Title) && buttons == MessageBoxButton.YesNoCancel,
                    "tab close uses the existing unsaved-change confirmation");
                prompts++;
                return response;
            };
            hexClose!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(prompts == 1 && Documents.Contains(hex) && hex.Editor.GetByte(0, true).Item1 == 0x5A,
                "canceling close preserves the HEX tab and cached edits");
            response = MessageBoxResult.No;
            hexClose.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(prompts == 2 && !Documents.Contains(hex) && File.Exists(hexPath), "discard closes the selected HEX tab and preserves its source");
        }
        finally
        {
            _messageBoxOverride = null;
            foreach (DocumentTab tab in new[] { bin, hex })
                if (Documents.Remove(tab)) { tab.Document.Discard(); tab.Dispose(); }
            EditorTabs.SelectedItem = previous;
            previousTheme.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            await IdleAsync();
        }
    }

    private async Task CheckPaneResizingAsync(string resultDirectory)
    {
        static async Task DragAsync(GridSplitter splitter, double x, double y, Action<double> checkDuringDrag)
        {
            Check(splitter.Focus(), "pane divider receives keyboard focus when dragging starts");
            Check(Mouse.Capture(splitter), "pane divider captures the mouse while dragging");
            try
            {
                splitter.RaiseEvent(new System.Windows.Controls.Primitives.DragStartedEventArgs(0, 0)
                    { RoutedEvent = System.Windows.Controls.Primitives.Thumb.DragStartedEvent });
                for (int step = 1; step <= 2; step++)
                {
                    splitter.RaiseEvent(new System.Windows.Controls.Primitives.DragDeltaEventArgs(x / 2, y / 2)
                        { RoutedEvent = System.Windows.Controls.Primitives.Thumb.DragDeltaEvent });
                    await splitter.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                    Check(splitter.IsKeyboardFocusWithin && splitter.IsMouseCaptured,
                        "pane divider retains focus and mouse capture throughout dragging");
                    checkDuringDrag(step / 2d);
                }
                splitter.RaiseEvent(new System.Windows.Controls.Primitives.DragCompletedEventArgs(x, y, false)
                    { RoutedEvent = System.Windows.Controls.Primitives.Thumb.DragCompletedEvent });
            }
            finally { splitter.ReleaseMouseCapture(); }
        }
        Grid root = (Grid)LogPaneSplitter.Parent;
        GridLength chipWidth = WorkArea.ColumnDefinitions[0].Width;
        GridLength workHeight = WorkAreaRow.Height, logHeight = LogPaneRow.Height;
        double previousWidth = ProgrammerSelector.ActualWidth, previousHeight = LogPaneRow.ActualHeight;
        double previousEditorHeight = Current!.Editor.ActualHeight;
        long selectionStart = Current.Editor.SelectionStart, selectionLength = Current.Editor.SelectionLength;
        double windowHeight = Height;
        void CheckPaneBounds()
        {
            Check(root.RowDefinitions.Sum(row => row.ActualHeight) <= root.ActualHeight + 1 &&
                LogPane.TranslatePoint(new Point(0, LogPane.ActualHeight), root).Y <= root.ActualHeight + 1,
                "editor and log remain within the window");
        }
        async Task DragLogToLimitAsync(double direction)
        {
            double? limit = null;
            await DragAsync(LogPaneSplitter, 0, direction * ActualHeight * 2, _ =>
            {
                CheckPaneBounds();
                double height = LogPaneRow.ActualHeight;
                Check(limit is null || Math.Abs(height - limit.Value) < 1,
                    "continued dragging at a limit leaves the log pane stationary");
                limit = height;
            });
            await IdleAsync();
            CheckPaneBounds();
            Check(Math.Abs(LogPaneRow.ActualHeight - limit!.Value) < 1,
                "releasing the divider preserves its clamped position");
            RowDefinition minimumRow = direction < 0 ? WorkAreaRow : LogPaneRow;
            Check(Math.Abs(minimumRow.ActualHeight - minimumRow.MinHeight) < 1,
                "divider stops at the adjacent pane minimum height");
        }
        try
        {
            Current!.Editor.Focus();
            await IdleAsync();
            Point center = LogPaneSplitter.TranslatePoint(new Point(LogPaneSplitter.ActualWidth / 2, LogPaneSplitter.ActualHeight / 2), this);
            var hit = InputHitTest(center) as DependencyObject;
            Check(hit == LogPaneSplitter || hit is not null && LogPaneSplitter.IsAncestorOf(hit),
                $"log divider receives mouse input with an open HEX editor; hit {hit?.GetType().Name}");
            await DragAsync(ChipPaneSplitter, 48, 0, fraction => Check(
                Math.Abs(ProgrammerSelector.ActualWidth - previousWidth - 48 * fraction) < 1,
                "chip pane width follows each mouse movement before release")); await IdleAsync();
            Check(ProgrammerSelector.ActualWidth > previousWidth + 40, "chip/editor divider resizes the panels");
            double resizedWidth = ProgrammerSelector.ActualWidth;
            RefreshDebugViews(); await IdleAsync();
            Check(Math.Abs(ProgrammerSelector.ActualWidth - resizedWidth) < 1, "refresh preserves the resized chip panel");
            await DragAsync(LogPaneSplitter, 0, -32, fraction => Check(
                Math.Abs(LogPaneRow.ActualHeight - previousHeight - 32 * fraction) < 1 &&
                Math.Abs(Current.Editor.ActualHeight - previousEditorHeight + 32 * fraction) < 1,
                "log and HEX editor heights follow each upward mouse movement before release")); await IdleAsync();
            Check(LogPaneRow.ActualHeight > previousHeight + 25, "editor/log divider resizes the panels");
            await DragAsync(LogPaneSplitter, 0, 32, fraction => Check(
                Math.Abs(LogPaneRow.ActualHeight - previousHeight - 32 * (1 - fraction)) < 1 &&
                Math.Abs(Current.Editor.ActualHeight - previousEditorHeight + 32 * (1 - fraction)) < 1,
                "log and HEX editor heights follow each downward mouse movement before release")); await IdleAsync();
            Check(Math.Abs(LogPaneRow.ActualHeight - previousHeight) < 1, "log pane can also be made smaller with an open HEX editor");
            Check(Current.Editor.SelectionStart == selectionStart && Current.Editor.SelectionLength == selectionLength,
                "live pane resizing preserves the HEX selection");
            await DragLogToLimitAsync(-1);
            Capture(Path.Combine(resultDirectory, "log-upper-limit.png"));
            Height = MinHeight;
            await IdleAsync();
            CheckPaneBounds();
            await DragLogToLimitAsync(-1);
            Capture(Path.Combine(resultDirectory, "log-upper-limit-minimum-window.png"));
            await DragLogToLimitAsync(1);
        }
        finally
        {
            Height = windowHeight;
            WorkArea.ColumnDefinitions[0].Width = _programmerPaneWidth = chipWidth;
            WorkAreaRow.Height = workHeight; LogPaneRow.Height = logHeight;
            await IdleAsync();
        }
    }

    private void CheckChipSearch(string resultDirectory, string imageName)
    {
        Exception? failure = null;
        bool seen = false;
        ChipEntry previous = (ChipEntry)ChipList.SelectedItem;
        ChipEntry importedTarget = _catalog!.SelectableChips.Single(c => c.IsImported && c.Model == "MX25L6433F");
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            Window? dialog = OwnedWindows.Cast<Window>().FirstOrDefault(window => window.Title == "查找芯片");
            try
            {
                Check(dialog is not null, "real chip search window is open");
                var content = (DockPanel)dialog!.Content;
                DataGrid list = content.Children.OfType<DataGrid>().Single();
                var search = content.Children.OfType<Wpf.Ui.Controls.TextBox>().Single();
                Check(list.Columns.Select(column => (string)column.Header).SequenceEqual(
                    new[] { "厂商", "型号", "ID", "类型", "电压 (V)", "容量 (字节)", "页 (字节)" }), "chip search displays the seven expected columns");
                Check(list.Items.Count == _catalog!.SelectableChips.Count, "unfiltered search includes every selectable chip");
                search.Text = "__no_match__";
                Check(list.Items.Count == 0, "chip search filters out absent terms");
                search.Text = _catalog!.Chips[0].Model;
                Check(list.Items.Count > 0, "chip search filters by model");
                list.UpdateLayout();
                var chip = (ChipEntry)list.Items[0];
                Check(list.Columns[4].GetCellContent(chip) is TextBlock voltage &&
                    voltage.Text == (chip.VoltageSelectedMv / 1000m).ToString("0.###", CultureInfo.CurrentCulture),
                    "rendered voltage retains fractional volts without rounding millivolts away");
                search.Text = importedTarget.Model;
                Check(list.Items.Contains(importedTarget), "model search includes normalized catalog entries");
                list.SelectedItem = importedTarget;
                list.UpdateLayout();
                CaptureElement(dialog, Path.Combine(resultDirectory, imageName));
                seen = true;
            }
            catch (Exception error) { failure = error; }
            finally { if (dialog is not null) dialog.DialogResult = seen; }
        };
        try { timer.Start(); FindChipButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); }
        finally { timer.Stop(); }
        if (failure is not null) throw new InvalidOperationException("Chip search UI check failed.", failure);
        Check(seen && ReferenceEquals(ChipList.SelectedItem, importedTarget) &&
            ChipCapacityInput.Text == "8388608" && ChipPageInput.Text == "256",
            "confirming the real imported search result updates the model and geometry");
        foreach (string bus in new[] { "SPI_NOR", "SPI_NAND", "I2C_EEPROM", "SPI_EEPROM", "MICROWIRE", "AVR", "MCU", "PARALLEL" })
        {
            ChipEntry imported = _catalog!.SelectableChips.First(c => c.IsImported && c.Bus == bus);
            _chipSelectionOverride = candidates =>
            {
                Check(candidates.Contains(imported) && MatchesChipQuery(imported, imported.Model), "search contains imported " + bus);
                return imported;
            };
            try { FindChipButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); }
            finally { _chipSelectionOverride = null; }
            Check(ReferenceEquals(ChipList.SelectedItem, imported) && BusList.SelectedItem as string == imported.TypeName &&
                ChipManufacturerText.Text == imported.Manufacturer && ChipCapacityInput.Text == imported.CapacityText &&
                ChipPageInput.Text == imported.PageText, "selecting imported " + bus + " updates type, model and parameters");
            RefreshProgrammerView();
            Check(ReferenceEquals(ChipList.SelectedItem, imported), "device refresh retains imported " + bus);
        }
        SelectChip(previous);
    }

    private async Task CheckIdChipSearchAsync(byte[] expectedId, ChipEntry chosen, string imagePath, bool confirm)
    {
        Exception? failure = null;
        bool seen = false;
        ChipEntry previous = (ChipEntry)ChipList.SelectedItem;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
        timer.Tick += (_, _) =>
        {
            Window? dialog = OwnedWindows.Cast<Window>().FirstOrDefault(window =>
                window.Title == "查找芯片");
            if (dialog is null) return;
            timer.Stop();
            try
            {
                var content = (DockPanel)dialog.Content;
                DataGrid list = content.Children.OfType<DataGrid>().Single();
                var search = content.Children.OfType<Wpf.Ui.Controls.TextBox>().Single();
                Check(search.Text == Convert.ToHexString(expectedId), "ID read pre-fills the search input");
                Check(!_busy && list.Items.Cast<ChipEntry>().All(chip => chip.HasExactIdMatch(expectedId)) &&
                    list.Items.Contains(chosen) && ReferenceEquals(ChipList.SelectedItem, previous),
                    "real ID search opens after reading and waits for an explicit candidate selection");
                list.SelectedItem = chosen;
                list.UpdateLayout();
                CaptureElement(dialog, imagePath);
                seen = true;
                dialog.DialogResult = confirm;
            }
            catch (Exception error) { failure = error; dialog.DialogResult = false; }
        };
        try
        {
            _chipSelectionOverride = null;
            timer.Start();
            IdentifyButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitForUiActionAsync(this);
        }
        finally { timer.Stop(); }
        if (failure is not null) throw new InvalidOperationException("ID chip selection check failed.", failure);
        Check(seen && ReferenceEquals(ChipList.SelectedItem, confirm ? chosen : previous),
            "confirm applies the selected ID candidate; cancel preserves the previous chip");
    }

    private async Task CheckBackgroundDiscoveryAsync(UiCheckBackend backend)
    {
        string chipKey = ((ChipEntry)ChipList.SelectedItem).Key;
        ChipCapacityInput.Text = "1024";
        Guid sessionId = _programmers.Current!.SessionId;
        await DiscoverAsync(true);
        Check(ChipCapacityInput.Text == "1024" && ((ChipEntry)ChipList.SelectedItem).Key == chipKey &&
            _programmers.Current?.SessionId == sessionId, "background refresh preserves the session, model and edited capacity");
        Check(ConnectButton.IsEnabled && (string)ConnectButton.ToolTip == "断开设备" && ConnectionButtonIcon.Text == "\uE711",
            "connected state uses the single button to disconnect");
        ConnectButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        while (_busy) await Task.Delay(10);
        Check(_programmers.Current is null && AutoConnectCheck.IsChecked == false, "manual release pauses automatic connection");
        backend.ExposeSpiDevice = false;
        _discoveryTimer.Interval = TimeSpan.FromMilliseconds(40);
        _discoveryTimer.Start();
        int reads = backend.MemoryReadCount;
        var watch = Stopwatch.StartNew();
        while (DeviceList.Items.Count != 0 && watch.Elapsed < TimeSpan.FromSeconds(3)) await Task.Delay(20);
        Check(DeviceList.Items.Count == 0, "background timer removes absent devices");
        backend.ExposeSpiDevice = true;
        watch.Restart();
        while (DeviceList.Items.Count == 0 && watch.Elapsed < TimeSpan.FromSeconds(3)) await Task.Delay(20);
        Check(DeviceList.Items.Count == 1 && _programmers.Current is null && backend.MemoryReadCount == reads,
            "background timer refreshes released devices without reconnecting or issuing chip commands");
        Check(ConnectButton.IsEnabled && (string)ConnectButton.ToolTip == "连接所选设备" && ConnectionButtonIcon.Text == "\uE703",
            "disconnected state uses the same button to connect");
        Check(System.Windows.Automation.AutomationProperties.GetName(ConnectButton) == (string)ConnectButton.ToolTip,
            "connection button accessible name follows its current action");
        ConnectButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        while (_busy) await Task.Delay(10);
        Check(_programmers.Current is not null && (string)ConnectButton.ToolTip == "断开设备" &&
            ConnectionButtonIcon.Text == "\uE711", "single connection button reconnects and switches its action and icon");
    }
}
