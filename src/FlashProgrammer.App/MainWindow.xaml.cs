using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using FlashProgrammer.Chips;
using FlashProgrammer.Core.Documents;
using FlashProgrammer.Core.Programmers;
using FlashProgrammer.Devices;
using Microsoft.Win32;
using Wpf.Ui.Appearance;
using FluentButton = Wpf.Ui.Controls.Button;
using FluentTextBox = Wpf.Ui.Controls.TextBox;

namespace FlashProgrammer.App;

public partial class MainWindow
{
    public ObservableCollection<DocumentTab> Documents { get; } = [];
    private readonly ObservableCollection<string> _logs = [];
    private readonly IReadOnlyList<IProgrammerBackend> _backends;
    private readonly ProgrammerManager _programmers;
    private readonly bool _hardwareEnabled;
    private ChipCatalog? _catalog;
    private readonly string _catalogPath = Path.Combine(AppContext.BaseDirectory, "chips.json");
    private readonly DispatcherTimer _catalogTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private DateTime? _catalogWriteTimeUtc;
    private bool _catalogLoading;
    private CancellationTokenSource? _operation;
    private bool _busy, _closing, _closeApproved, _dark;
    private DocumentTab? Current => EditorTabs.SelectedItem as DocumentTab;

    public MainWindow(bool hardwareEnabled = true, IEnumerable<IProgrammerBackend>? backends = null, string? settingsPath = null)
    {
        _hardwareEnabled = hardwareEnabled;
        _settingsPath = settingsPath;
        _backends = Array.AsReadOnly((backends ?? [new Ch347Backend(), new Ch341Backend()]).ToArray());
        _programmers = new ProgrammerManager(_backends);
        InitializeComponent();
        InitializeDebugViews();
        DataContext = this;
        StateChanged += (_, _) => { if (WindowState != WindowState.Minimized) _lastWindowState = WindowState; };
        RestoreSettings();
        ApplyIconTheme();
        Closing += Window_Closing;
        Closing += (_, e) =>
        {
            if (!e.Cancel && IsLoaded) SystemThemeWatcher.UnWatch(this);
        };
        ApplicationThemeManager.Changed += ApplicationTheme_Changed;
        Closed += (_, _) => ApplicationThemeManager.Changed -= ApplicationTheme_Changed;
        PreviewKeyDown += Window_KeyDown;
        _discoveryTimer.Tick += async (_, _) => await DiscoverAsync(true);
        _catalogTimer.Tick += async (_, _) => await LoadCatalogAsync();
        Loaded += async (_, _) =>
        {
            ApplySelectedTheme();
            // Preserve initial sizes while constraining both resizable rows to the available height.
            WorkAreaRow.Height = new GridLength(WorkAreaRow.ActualHeight, GridUnitType.Star);
            LogPaneRow.Height = new GridLength(LogPaneRow.ActualHeight, GridUnitType.Star);
            if (_catalog is null) await LoadCatalogAsync();
            _catalogTimer.Start();
            AutoConnectCheck.IsEnabled = _hardwareEnabled;
            if (!_hardwareEnabled) AutoConnectCheck.IsChecked = false;
            RefreshProgrammerView();
            if (_hardwareEnabled)
            {
                await DiscoverAsync(true);
                _discoveryTimer.Start();
            }
        };
    }

    private void Log(string message, bool updateStatus = true, bool error = false)
    {
        string entry = $"{DateTime.Now:HH:mm:ss}  {message}";
        _logs.Add(entry);
        var paragraph = new Paragraph(new Run(entry)) { Margin = new Thickness(0) };
        if (error) paragraph.Foreground = Brushes.Red;
        LogTextBox.Document.Blocks.Add(paragraph);
        while (_logs.Count > 300)
        {
            _logs.RemoveAt(0);
            LogTextBox.Document.Blocks.Remove(LogTextBox.Document.Blocks.FirstBlock);
        }
        LogTextBox.ScrollToEnd();
        if (updateStatus) StatusText.Text = message;
    }

    private Func<string, string, MessageBoxButton, MessageBoxImage, MessageBoxResult>? _messageBoxOverride;

    private MessageBoxResult ShowOperationMessage(string text, string caption, MessageBoxButton buttons, MessageBoxImage image)
        => _messageBoxOverride?.Invoke(text, caption, buttons, image) ?? MessageBox.Show(this, text, caption, buttons, image);

    private async Task<bool> ExecuteAsync(string stage, Func<CancellationToken, Task> action, bool logErrorsOnly = false)
    {
        if (_busy) return false;
        _busy = true;
        bool resumeDiscovery = _discoveryTimer.IsEnabled;
        _operation = new CancellationTokenSource();
        MainMenu.IsEnabled = DeviceBar.IsEnabled = WorkArea.IsEnabled = OperationToolbar.IsEnabled = false;
        CancelButton.IsEnabled = true;
        RefreshNorButtons();

        RefreshDebugViews();
        BusyProgress.IsIndeterminate = true;
        BusyProgress.Value = 0;
        Mouse.OverrideCursor = Cursors.Wait;
        Log(stage);
        try
        {
            await StopDiscoveryAsync();
            if (_operation.IsCancellationRequested)
            {
                Log("已取消。");
                return false;
            }
            Task work = action(_operation.Token);
            // Cancellation is a normal UI outcome; do not rethrow a cancelled worker at the event boundary.
            await work.ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
            if (work.IsCanceled)
            {
                Log("已取消。");
                return false;
            }
            work.GetAwaiter().GetResult();
            return true;
        }
        catch (OperationCanceledException) { Log("已取消。"); }
        catch (IOException ex) when (ex.GetBaseException().Message.StartsWith("CH347StreamI2C_RetACK(", StringComparison.Ordinal))
        {
            Log("芯片无响应", error: true);
        }
        catch (Exception ex)
        {
            Log($"失败：{ex.Message}");
            if (!logErrorsOnly) ShowOperationMessage(ex.Message, "操作未完成", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            ShowPosition();
            _operation.Dispose(); _operation = null;
            _busy = false;
            MainMenu.IsEnabled = DeviceBar.IsEnabled = WorkArea.IsEnabled = OperationToolbar.IsEnabled = true;
            CancelButton.IsEnabled = false;
            BusyProgress.IsIndeterminate = false;
            BusyProgress.Value = 0;
            Mouse.OverrideCursor = null;
            RefreshProgrammerView();
            if (resumeDiscovery && _hardwareEnabled && !_closing)
            {
                await DiscoverAsync(true);
                _discoveryTimer.Start();
            }
        }
        return false;
    }

    private void SmallAction(Action action)
    {
        if (_busy) return;
        try { action(); }
        catch (Exception ex)
        {
            Log($"操作未完成：{ex.Message}");
            MessageBox.Show(this, ex.Message, "检查输入", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private DocumentTab Attach(BufferDocument document, bool reading = false)
    {
        DocumentTab tab;
        try { tab = new DocumentTab(document); }
        catch { document.Dispose(); throw; }
        tab.ApplyTheme(_dark);
        tab.IsReading = reading;
        tab.Editor.ReadOnlyMode = reading || ReadOnlyCheck.IsChecked == true;
        tab.Editor.SelectionStartChanged += (_, _) => ShowPosition();
        Documents.Add(tab);
        EditorTabs.SelectedItem = tab;
        Log($"已打开：{document.Length:N0} 字节；偏移 0 对应 HEX 地址 0x{document.BaseAddress:X8}。");
        return tab;
    }

    private async void New_Click(object sender, RoutedEventArgs e)
    {
        string? value = Prompt("新建缓冲区", "长度（字节，十进制或 0x 前缀）；填充值 FF", "0x100000");
        if (value is null) return;
        await ExecuteAsync("正在创建 FF 缓冲区…", async token =>
        {
            long length = ParseNumber(value);
            Attach(await BufferDocument.CreateAsync(length, 0xFF, token));
        });
    }

    private async void Open_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "打开 BIN / 连续地址 Intel HEX",
            Filter = "镜像文件|*.bin;*.img;*.rom;*.dat;*.hex;*.ihex|Intel HEX|*.hex;*.ihex|所有文件（HEX 扩展名按格式解析）|*.*"
        };
        if (dialog.ShowDialog(this) != true) return;
        await ExecuteAsync("正在打开文件…", async token =>
            Attach(await Task.Run(() => BufferDocument.OpenAsync(dialog.FileName, token), token)));
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        if (Current is { } tab) await SaveDocumentAsync(tab, false);
    }

    private async void SaveAs_Click(object sender, RoutedEventArgs e)
    {
        if (Current is { } tab) await SaveDocumentAsync(tab, true);
    }

    private async Task<bool> SaveDocumentAsync(DocumentTab tab, bool saveAs)
    {
        string? target = saveAs ? null : tab.Document.SavedPath;
        if (target is null)
        {
            bool hex = tab.Document.SavedPath is { } path && IntelHexFile.HasExtension(path);
            var dialog = new SaveFileDialog
            {
                Title = "保存文档（BIN / Intel HEX）", Filter = "二进制文件|*.bin|Intel HEX|*.hex;*.ihex|所有文件|*.*",
                FilterIndex = hex ? 2 : 1, DefaultExt = hex ? ".hex" : ".bin",
                FileName = tab.Document.SavedPath is null ? "buffer.bin" : Path.GetFileName(tab.Document.SavedPath)
            };
            if (dialog.ShowDialog(this) != true) return false;
            target = dialog.FileName;
        }
        if (!IntelHexFile.HasExtension(target) && tab.Document.BaseAddress != 0 &&
            MessageBox.Show(this, $"将保存原始字节。BIN 不包含 HEX 首地址 0x{tab.Document.BaseAddress:X8}；重新打开 BIN 时地址从零开始。继续？",
                "保存格式与地址", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK)
            return false;
        string savedTarget = target;
        bool saved = await ExecuteAsync("正在提交编辑并安全保存…", async token =>
        {
            long position = tab.Editor.SelectionStart, selectionLength = tab.Editor.SelectionLength;
            tab.Commit();
            await Task.Run(() => tab.Document.SaveAsync(savedTarget, token), token);
            tab.RefreshTitle();
            if (position >= 0)
            {
                tab.Editor.SetPosition(position);
                if (selectionLength > 0) tab.Editor.SetPosition(position, selectionLength);
            }
            Log("保存完成。");
        });
        if (saved) ShowPosition();
        return saved;
    }

    private async Task<bool> ConfirmCloseAsync(DocumentTab tab)
    {
        if (!tab.Document.IsDirty && !tab.Editor.IsModified) return true;
        var result = ShowOperationMessage($"“{tab.Title}”有未保存修改。保存后关闭？", "保留修改",
            MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
        return result switch
        {
            MessageBoxResult.Yes => await SaveDocumentAsync(tab, false),
            MessageBoxResult.No => true,
            _ => false
        };
    }

    private async void CloseDocument_Click(object sender, RoutedEventArgs e)
    {
        var tab = (sender as FrameworkElement)?.DataContext as DocumentTab ?? Current;
        if (_busy || tab is null || !await ConfirmCloseAsync(tab)) return;
        Documents.Remove(tab);
        tab.Document.Discard();
        tab.Dispose();
        ShowPosition();
    }

    private async void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_closeApproved)
        {
            SaveSettings();
            return;
        }
        e.Cancel = true;
        if (_closing) return;
        if (_busy)
        {
            _operation?.Cancel();
            Log("已请求取消；请待任务收尾后再次关闭窗口。");
            return;
        }
        _closing = true;
        _catalogTimer.Stop();
        try
        {
            await StopDiscoveryAsync();
            foreach (var tab in Documents.ToArray())
                if (!await ConfirmCloseAsync(tab)) return;
            if (!await ExecuteAsync("正在释放编程器…", async _ => await _programmers.DisposeAsync())) return;
            foreach (var tab in Documents)
            {
                tab.Document.Discard(); tab.Dispose();
            }
            _closeApproved = true;
            _ = Dispatcher.BeginInvoke(new Action(Close));
        }
        catch (Exception ex)
        {
            Log($"关闭失败：{ex.Message}。工作副本保留，请先另存为。");
        }
        finally
        {
            _closing = false;
            if (!_closeApproved) _catalogTimer.Start();
            if (!_closeApproved && _hardwareEnabled) _discoveryTimer.Start();
        }
    }

    private void Undo_Click(object sender, RoutedEventArgs e) => SmallAction(() => Current?.Editor.Undo());
    private void Redo_Click(object sender, RoutedEventArgs e) => SmallAction(() => Current?.Editor.Redo());
    private void Exit_Click(object sender, RoutedEventArgs e) => Close();
    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        if (_operation is not { IsCancellationRequested: false } operation) return;
        CancelButton.IsEnabled = false;
        Log("正在终止…");
        operation.Cancel();
    }
    private void Goto_Click(object sender, RoutedEventArgs e) => SmallAction(() =>
    {
        var tab = RequireDocument();
        long address = ParseNumber(AddressInput.Text);
        if (address >= tab.Document.Length) throw new ArgumentOutOfRangeException(nameof(address), "地址超出文档范围。");
        tab.Editor.SetPosition(address); tab.Editor.Focus(); ShowPosition();
    });

    private async void Find_Click(object sender, RoutedEventArgs e)
    {
        if (Current is not { } tab) return;
        await ExecuteAsync("正在分块查找…", async token =>
        {
            byte[] pattern = ParseHex(PatternInput.Text);
            tab.Commit();
            long start = tab.Editor.SelectionStart < 0 ? 0 : Math.Min(tab.Document.Length, tab.Editor.SelectionStart + 1);
            long hit = await FileSearch.FindAsync(tab.Document.WorkPath, pattern, start, token);
            if (hit < 0 && start > 0) hit = await FileSearch.FindAsync(tab.Document.WorkPath, pattern, 0, token);
            if (hit < 0) { Log("未找到匹配项。"); return; }
            tab.Editor.SetPosition(hit, pattern.Length);
            Log($"找到匹配项：0x{hit:X}（{pattern.Length} 字节）。");
        });
    }

    private void Replace_Click(object sender, RoutedEventArgs e) => SmallAction(() =>
    {
        var tab = RequireWritableDocument();
        byte[] pattern = ParseHex(PatternInput.Text), replacement = ParseHex(ReplacementInput.Text);
        if (pattern.Length != replacement.Length) throw new InvalidOperationException("固定长度模式仅允许等长替换。");
        long start = tab.Editor.SelectionStart;
        if (start < 0 || pattern.Length > tab.Document.Length - start || tab.Editor.SelectionLength != pattern.Length)
            throw new InvalidOperationException("请先查找并选中完整匹配项。");
        for (int i = 0; i < pattern.Length; i++)
            if (tab.Editor.GetByte(start + i, true).Item1 != pattern[i])
                throw new InvalidOperationException("当前选择与查找字节不符，未执行替换。");
        for (int i = 0; i < replacement.Length; i++)
            tab.Editor.ModifyByte(replacement[i], start + i, replacement.Length);
        tab.MarkDirty(); tab.Editor.RefreshView();
        Log($"已替换缓冲区 0x{start:X} 起 {replacement.Length} 字节。");
    });

    private void SelectRange_Click(object sender, RoutedEventArgs e) => SmallAction(() =>
    {
        var tab = RequireDocument();
        string? input = Prompt("选择文档范围", "起始地址,长度（支持 0x 前缀）", "0x0,0x100");
        if (input is null) return;
        string[] parts = input.Split(',');
        if (parts.Length != 2) throw new FormatException("请输入 起始地址,长度。");
        long start = ParseNumber(parts[0]), length = ParseNumber(parts[1]);
        if (length <= 0 || start > tab.Document.Length || length > tab.Document.Length - start)
            throw new ArgumentOutOfRangeException(nameof(input), "选择范围超出文档。");
        tab.Editor.SetPosition(start, length);
        ShowPosition();
    });

    private void Fill_Click(object sender, RoutedEventArgs e) => SmallAction(() =>
    {
        var tab = RequireWritableDocument();
        long length = tab.Editor.SelectionLength;
        if (length <= 0) throw new InvalidOperationException("请先选择要填充的文档范围。");
        // ponytail: cap cached edits at 64 KiB per fill; add disk-backed bulk-edit undo if needed.
        if (length > 65536) throw new InvalidOperationException("单次填充最多 64 KiB，以限制控件修改缓存。大缓冲区请用新建 FF 文件。");
        string? input = Prompt("填充缓冲区", $"填充值 (HEX)，{length:N0} 字节", "FF");
        if (input is null) return;
        byte[] value = ParseHex(input);
        if (value.Length != 1) throw new FormatException("填充值必须恰为一个字节。");
        tab.Editor.FillWithByte(tab.Editor.SelectionStart, length, value[0]);
        tab.MarkDirty();
        Log($"已填充文档缓冲区 {length:N0} 字节。");
    });

    private async void Compare_Click(object sender, RoutedEventArgs e)
    {
        if (Current is not { } tab) return;
        var dialog = new OpenFileDialog { Title = "选择要比较的原始二进制文件", Filter = "所有文件|*.*" };
        if (dialog.ShowDialog(this) != true) return;
        await ExecuteAsync("正在比较文件…", async token =>
        {
            tab.Commit();
            var result = await Task.Run(() => FileCompare.CompareAsync(tab.Document.WorkPath, dialog.FileName, token), token);
            if (result.DifferenceCount == 0) { Log($"比较通过：{result.ExpectedLength:N0} 字节全部相同。"); return; }
            Log($"比较失败：共 {result.DifferenceCount:N0} 处不同；首处 0x{result.FirstDifference:X}；长度 {result.ExpectedLength:N0} / {result.ActualLength:N0}。");
            MessageBox.Show(this, $"差异总数：{result.DifferenceCount:N0}\n首处偏移：0x{result.FirstDifference:X}\n当前文档 / 文件长度：{result.ExpectedLength:N0} / {result.ActualLength:N0}\n期望 / 实际：{FormatByte(result.Expected)} / {FormatByte(result.Actual)}", "比较结果");
        });
    }

    private void ReadOnly_Changed(object sender, RoutedEventArgs e)
    {
        ReadOnlyMenuItem.IsChecked = ReadOnlyCheck.IsChecked == true;
        foreach (var tab in Documents) tab.Editor.ReadOnlyMode = tab.IsReading || tab.IsPartialRead || ReadOnlyCheck.IsChecked == true;

        RefreshNorButtons();
    }

    private void ReadOnlyMenu_Click(object sender, RoutedEventArgs e)
        => ReadOnlyCheck.IsChecked = ReadOnlyMenuItem.IsChecked;

    private void FindPanel_Click(object sender, RoutedEventArgs e)
        => ShowEditPanel(FindPanel, "查找", PatternInput);

    private void ReplacePanel_Click(object sender, RoutedEventArgs e)
    {
        ReplacePatternInput.Text = PatternInput.Text;
        ShowEditPanel(ReplacePanel, "替换", ReplacePatternInput);
    }

    private void GotoPanel_Click(object sender, RoutedEventArgs e)
        => ShowEditPanel(GotoPanel, "跳转", AddressInput);

    private void ShowEditPanel(FrameworkElement panel, string title, FluentTextBox input)
    {
        FindPanel.Visibility = ReplacePanel.Visibility = GotoPanel.Visibility = Visibility.Collapsed;
        panel.Visibility = EditOverlay.Visibility = Visibility.Visible;
        EditOverlayTitle.Text = title;
        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() => { input.Focus(); input.SelectAll(); }));
    }

    private void DismissEditOverlay_Click(object sender, RoutedEventArgs e) => EditOverlay.Visibility = Visibility.Collapsed;

    private void ReplacePattern_Changed(object sender, TextChangedEventArgs e) => PatternInput.Text = ReplacePatternInput.Text;

    private void FunctionMode_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem selected) return;
        foreach (MenuItem item in new[] { ProgrammerModeItem, SpiModeItem, I2cModeItem, JtagModeItem, GpioModeItem })
            item.IsChecked = ReferenceEquals(item, selected);
        switch (selected.Tag as string)
        {
            case "Programmer": if (BusList.SelectedIndex < 0 && BusList.Items.Count > 0) BusList.SelectedIndex = 0; break;
            case "SPI": BusList.SelectedItem = BusList.Items.Contains("SPI NOR") ? "SPI NOR" : BusList.Items.Cast<string>().FirstOrDefault(s => s.StartsWith("SPI ", StringComparison.Ordinal)); break;
            case "I2C": BusList.SelectedItem = "I2C EEPROM"; break;
            case "JTAG":
            case "GPIO": BusList.SelectedIndex = -1; break;
        }
        RefreshChipSelection();
        RefreshDebugViews();
    }

    private void ProgramFlow_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || !ProgrammerModeItem.IsChecked) return;
        ProgramFlowButton.ContextMenu!.PlacementTarget = ProgramFlowButton;
        ProgramFlowButton.ContextMenu.IsOpen = !ProgramFlowButton.ContextMenu.IsOpen;
    }

    private void StatusRegister_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { IsEnabled: false }) return;
        StatusRegisterButton.ContextMenu!.PlacementTarget = sender as FrameworkElement ?? StatusRegisterButton;
        StatusRegisterButton.ContextMenu.IsOpen = true;
    }

    private void ChipCapacity_Changed(object sender, TextChangedEventArgs e)
    {
        if (ChipBitsText is null) return;
        try { ChipBitsText.Text = FormatBitCapacity(ParseNumber(ChipCapacityInput.Text)); }
        catch (FormatException) { }
        catch (OverflowException) { }

        if (IsInitialized) RefreshNorButtons();
    }

    private long SelectedChipCapacityBytes(ChipEntry chip)
    {
        long capacity = string.IsNullOrWhiteSpace(ChipCapacityInput.Text) ? chip.CapacityBytes : ParseNumber(ChipCapacityInput.Text);
        if (capacity <= 0) throw new ArgumentOutOfRangeException(nameof(ChipCapacityInput), "芯片容量必须大于零。");
        return capacity;
    }

    private static string FormatBitCapacity(long capacityBytes)
    {
        decimal bits = capacityBytes * 8m;
        return bits >= 1_048_576 ? $"{bits / 1_048_576m:0.##} Mbit" : $"{bits / 1_024m:0.##} kbit";
    }

    private void FindChip_Click(object sender, RoutedEventArgs e)
        => ShowChipSearch();

    private Func<IReadOnlyList<ChipEntry>, ChipEntry?>? _chipSelectionOverride;

    private void ShowChipSearch(byte[]? id = null, IReadOnlyList<ChipEntry>? matches = null)
    {
        if (_catalog is null) return;
        IReadOnlyList<ChipEntry> candidates = matches ?? _catalog.SelectableChips;
        if (_chipSelectionOverride is { } selectChip)
        {
            var filtered = candidates.Where(chip => MatchesChipQuery(chip, id is null ? "" : Convert.ToHexString(id))).ToArray();
            if (selectChip(filtered) is { } chosen && filtered.Contains(chosen)) SelectChip(chosen);
            return;
        }
        var dialog = new Window
        {
            Title = "查找芯片", Owner = this, Width = 960, Height = 560,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.CanResize
        };
        var search = new FluentTextBox { Text = id is null ? "" : Convert.ToHexString(id), Margin = new Thickness(0, 0, 0, 8) };
        System.Windows.Automation.AutomationProperties.SetName(search, "型号 / ID");
        var list = new DataGrid
        {
            AutoGenerateColumns = false, IsReadOnly = true, CanUserAddRows = false,
            SelectionMode = DataGridSelectionMode.Single, SelectionUnit = DataGridSelectionUnit.FullRow,
            MinHeight = 300, EnableRowVirtualization = true
        };
        list.Columns.Add(new DataGridTextColumn { Header = "厂商", Binding = new Binding(nameof(ChipEntry.Manufacturer)), Width = 130 });
        list.Columns.Add(new DataGridTextColumn { Header = "型号", Binding = new Binding(nameof(ChipEntry.Model)), Width = 190 });
        list.Columns.Add(new DataGridTextColumn { Header = "ID", Binding = new Binding(nameof(ChipEntry.IdText)), Width = 130 });
        list.Columns.Add(new DataGridTextColumn { Header = "类型", Binding = new Binding(nameof(ChipEntry.TypeName)), Width = 130 });
        list.Columns.Add(new DataGridTextColumn { Header = "电压 (V)", Binding = new Binding(nameof(ChipEntry.VoltageText)), Width = 100 });
        list.Columns.Add(new DataGridTextColumn { Header = "容量 (字节)", Binding = new Binding(nameof(ChipEntry.CapacityText)), Width = 130 });
        list.Columns.Add(new DataGridTextColumn { Header = "页 (字节)", Binding = new Binding(nameof(ChipEntry.PageText)), Width = 90 });
        var select = new FluentButton { Content = "选择", IsDefault = true, MinWidth = 90 };
        select.Click += (_, _) => dialog.DialogResult = list.SelectedItem is ChipEntry;
        list.MouseDoubleClick += (_, _) => { if (list.SelectedItem is ChipEntry) dialog.DialogResult = true; };
        void Filter()
        {
            string query = search.Text.Trim();
            list.ItemsSource = candidates.Where(chip => MatchesChipQuery(chip, query)).ToArray();
            list.SelectedIndex = list.Items.Count > 0 ? 0 : -1;
            select.IsEnabled = list.SelectedItem is ChipEntry;
        }
        search.TextChanged += (_, _) => Filter();
        Filter();
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 8, 0, 0) };
        buttons.Children.Add(select);
        buttons.Children.Add(new FluentButton { Content = "取消", IsCancel = true, MinWidth = 90 });
        var content = new DockPanel { Margin = new Thickness(12) };
        DockPanel.SetDock(search, Dock.Top); DockPanel.SetDock(buttons, Dock.Bottom);
        content.Children.Add(search); content.Children.Add(buttons); content.Children.Add(list);
        dialog.Content = content;
        dialog.Loaded += (_, _) => search.Focus();
        if (dialog.ShowDialog() == true && list.SelectedItem is ChipEntry chip)
            SelectChip(chip);
    }

    private void SelectChip(ChipEntry chip)
    {
        chip = _catalog?.SelectableChips.FirstOrDefault(candidate => candidate.Key == chip.Key) ?? chip;
        BusList.SelectedItem = chip.TypeName;
        ChipList.SelectedItem = chip;
    }

    private static bool MatchesChipQuery(ChipEntry chip, string query)
        => query.Length == 0 || chip.Model.Contains(query, StringComparison.OrdinalIgnoreCase) ||
           chip.Manufacturer.Contains(query, StringComparison.OrdinalIgnoreCase) ||
           chip.Bus.Contains(query, StringComparison.OrdinalIgnoreCase) ||
           chip.TypeName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
           chip.IdText.Contains(query.Replace(" ", "").Replace("0x", "", StringComparison.OrdinalIgnoreCase), StringComparison.OrdinalIgnoreCase);

    private void EditorTabs_PreviewGotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        // HEX resize refreshes must not steal focus and cancel an active splitter drag.
        if (LogPaneSplitter.IsMouseCaptured) e.Handled = true;
    }

    private void EditorTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        ShowPosition();
        RefreshNorButtons();

    }
    private void ShowPosition()
    {
        BufferSizeText.Text = $"缓冲区大小：{Current?.Document.Length ?? 0:N0} B";
        CaretPositionText.Text = $"当前位置：0x{Math.Max(0, Current?.Editor.SelectionStart ?? 0):X8}";
        if (_busy) return;
        StatusText.Text = Current is { } tab
            ? $"{tab.Title} · {tab.Document.Length:N0} 字节 · 文件偏移 0x{Math.Max(0, tab.Editor.SelectionStart):X} · HEX 地址 0x{tab.Document.BaseAddress + Math.Max(0, tab.Editor.SelectionStart):X8} · 选中 {tab.Editor.SelectionLength:N0} 字节"
            : "就绪";
    }

    private async Task LoadCatalogAsync()
    {
        if (_busy || _closing || _catalogLoading) return;
        _catalogLoading = true;
        DateTime? writeTime = null;
        try
        {
            writeTime = File.GetLastWriteTimeUtc(_catalogPath);
            if (_catalogWriteTimeUtc == writeTime) return;
            var candidate = await Task.Run(() => ChipCatalog.Load(_catalogPath));
            if (_busy || _closing) return;
            _catalog = candidate;
            _catalogWriteTimeUtc = writeTime;
            RefreshChipTypes();
            RefreshChipSelection();
            Log($"芯片库已加载：{candidate.SelectableChips.Count} 条。", updateStatus: false);
        }
        catch (Exception error)
        {
            _catalogWriteTimeUtc = writeTime;
            Log("芯片库加载失败：" + error.Message);
        }
        finally { _catalogLoading = false; }
    }

    private void Theme_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Header: RadioButton option }) return;
        option.IsChecked = true;
        ApplySelectedTheme();
    }

    private void ApplySelectedTheme()
    {
        SystemThemeWatcher.UnWatch(this);
        if (AutoThemeOption.IsChecked == true)
        {
            SystemThemeWatcher.Watch(this, Wpf.Ui.Controls.WindowBackdropType.None);
            ApplicationThemeManager.ApplySystemTheme();
            WindowBackgroundManager.UpdateBackground(this, ApplicationThemeManager.GetAppTheme(), Wpf.Ui.Controls.WindowBackdropType.None);
        }
        else
            ApplicationThemeManager.Apply(DarkThemeOption.IsChecked == true ? ApplicationTheme.Dark : ApplicationTheme.Light,
                Wpf.Ui.Controls.WindowBackdropType.None);
    }

    private void ApplicationTheme_Changed(ApplicationTheme theme, Color accent)
    {
        _dark = theme == ApplicationTheme.Dark;
        foreach (var tab in Documents) tab.ApplyTheme(_dark);
    }

    private void SaveLogs_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var dialog = new SaveFileDialog { Title = "保存日志", Filter = "文本文件|*.txt", FileName = "flashprogrammer-log.txt" };
        if (dialog.ShowDialog(this) == true) SmallAction(() => File.WriteAllLines(dialog.FileName, _logs, Encoding.UTF8));
    }

    private void About_Click(object sender, RoutedEventArgs e) => MessageBox.Show(this,
        "FlashProgrammer", "FlashProgrammer");

    private DocumentTab RequireDocument() => Current ?? throw new InvalidOperationException("请先打开或新建文档。");
    private DocumentTab RequireWritableDocument()
    {
        var tab = RequireDocument();
        if (tab.Editor.ReadOnlyMode) throw new InvalidOperationException("当前是只读模式。");
        return tab;
    }

    private static long ParseNumber(string value)
    {
        value = value.Trim();
        long number = value.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? long.Parse(value[2..], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture)
            : long.Parse(value, NumberStyles.None, CultureInfo.InvariantCulture);
        if (number < 0) throw new FormatException("地址和长度不能为负数或超过 Int64 最大值。");
        return number;
    }

    private static byte[] ParseHex(string input)
    {
        string text = string.Concat(input.Where(c => !char.IsWhiteSpace(c)));
        if (text.Length is < 2 or > 8192 || text.Length % 2 != 0)
            throw new FormatException("请输入 1～4096 个完整 HEX 字节（不加 0x）。");
        return Convert.FromHexString(text);
    }

    private static string FormatByte(byte? value) => value?.ToString("X2") ?? "EOF";

    private string? Prompt(string title, string label, string initial)
    {
        var window = new Window { Title = title, Owner = this, SizeToContent = SizeToContent.WidthAndHeight,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize };
        var panel = new StackPanel { Margin = new Thickness(20), MinWidth = 430 };
        panel.Children.Add(new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap, MaxWidth = 550 });
        var box = new FluentTextBox { Text = initial, Margin = new Thickness(0, 12, 0, 12), MinWidth = 380 };
        panel.Children.Add(box);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var ok = new FluentButton { Content = "确定", IsDefault = true };
        ok.Click += (_, _) => window.DialogResult = true;
        buttons.Children.Add(ok);
        buttons.Children.Add(new FluentButton { Content = "取消", IsCancel = true });
        panel.Children.Add(buttons); window.Content = panel;
        window.Loaded += (_, _) => { box.Focus(); box.SelectAll(); };
        return window.ShowDialog() == true ? box.Text : null;
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (!ProgrammerModeItem.IsChecked || _busy) return;
        if (Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift) && e.Key == Key.S)
        {
            SaveAs_Click(this, e); e.Handled = true; return;
        }
        if (Keyboard.Modifiers != ModifierKeys.Control) return;
        switch (e.Key)
        {
            case Key.N: New_Click(this, e); e.Handled = true; break;
            case Key.O: Open_Click(this, e); e.Handled = true; break;
            case Key.S: Save_Click(this, e); e.Handled = true; break;
            case Key.W: CloseDocument_Click(this, e); e.Handled = true; break;
            case Key.Z: Undo_Click(this, e); e.Handled = true; break;
            case Key.Y: Redo_Click(this, e); e.Handled = true; break;
            case Key.F: FindPanel_Click(this, e); e.Handled = true; break;
            case Key.H: ReplacePanel_Click(this, e); e.Handled = true; break;
            case Key.G: GotoPanel_Click(this, e); e.Handled = true; break;
        }
    }
}
