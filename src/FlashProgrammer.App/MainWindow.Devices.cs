using System.IO;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using FlashProgrammer.Core.Documents;
using Microsoft.Win32;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using FlashProgrammer.Chips;
using FlashProgrammer.Core.Programmers;

namespace FlashProgrammer.App;

public partial class MainWindow
{
    private readonly DispatcherTimer _discoveryTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private Task? _discoveryTask;
    private CancellationTokenSource? _discoveryCancellation;
    private string? _lastDiscoveryMessage;

    private async Task DiscoverAsync(bool automatic)
    {
        if (!_hardwareEnabled || _busy || _closing || _discoveryTask is not null) return;
        using var cancellation = new CancellationTokenSource();
        _discoveryCancellation = cancellation;
        DeviceBar.IsEnabled = false;
        try
        {
            _discoveryTask = automatic && AutoConnectCheck.IsChecked == true
                ? AutoConnectCoreAsync(cancellation.Token) : _programmers.ScanAsync(cancellation.Token);
            await _discoveryTask;
            string? selectedIdentity = (DeviceList.SelectedItem as ProgrammerDevice)?.Identity;
            DeviceList.ItemsSource = _programmers.LastScan.Devices;
            DeviceList.SelectedItem = _programmers.LastScan.Devices.FirstOrDefault(d =>
                string.Equals(d.Identity, selectedIdentity, StringComparison.OrdinalIgnoreCase))
                ?? _programmers.LastScan.Devices.FirstOrDefault();
            string message = _programmers.Current is { } session
                ? $"已连接 {session.Device.DisplayName}。"
                : $"扫描到 {_programmers.LastScan.Devices.Count} 个可用接口。";
            string discoveryState = message + "\n" + string.Join("\n", _programmers.LastScan.Issues);
            if (!automatic || discoveryState != _lastDiscoveryMessage)
            {
                bool connected = _programmers.Current is not null;
                Log(message, !connected);
                foreach (string issue in _programmers.LastScan.Issues) Log(issue);
                if (connected) ShowPosition();
                _lastDiscoveryMessage = discoveryState;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            string message = "设备发现未完成：" + ex.Message;
            if (message != _lastDiscoveryMessage) { Log(message); _lastDiscoveryMessage = message; }
        }
        finally
        {
            _discoveryTask = null;
            _discoveryCancellation = null;
            DeviceBar.IsEnabled = !_busy;
            RefreshProgrammerView();
        }
    }

    private async Task AutoConnectCoreAsync(CancellationToken token) => await _programmers.AutoConnectAsync(token);

    private async Task StopDiscoveryAsync()
    {
        _discoveryTimer.Stop();
        _discoveryCancellation?.Cancel();
        if (_discoveryTask is { } task)
        {
            try { await task; }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Log("设备扫描收尾：" + ex.Message); }
        }
    }

    private async void IdentifyNor_Click(object sender, RoutedEventArgs e)
        => await DetectChipAsync();

    private static NorReadPlan CreateNorReadPlan(ChipCatalog catalog, ChipEntry chip, long address, long length)
        => CreateNorReadPlan(catalog, chip, address, length, chip.CapacityBytes);

    private static NorReadPlan CreateNorReadPlan(ChipCatalog catalog, ChipEntry chip, long address, long length, long capacityBytes,
        int maximumClockHz = int.MaxValue)
    {
        if (!catalog.SelectableChips.Contains(chip) || chip.Bus != "SPI_NOR")
            throw new NotSupportedException("请选择有效的 NOR 配置。");
        NorReadCommand command = (chip.ReadOpcode, chip.AddressStrategy) switch
        {
            ("03", "3-byte") => NorReadCommand.Read03,
            ("13", "4-byte-opcodes") => NorReadCommand.Read13,
            _ => throw new NotSupportedException("仅实现 03/3-byte 与 13/专用 4-byte 的 NOR 读取。")
        };
        return new NorReadPlan(chip.Key, catalog.Sha256, capacityBytes, address, length, command, Math.Min(chip.ClockHz, maximumClockHz));
    }

    private async void ReadNor_Click(object sender, RoutedEventArgs e)
    {
        if (!CanStartProgrammerOperation("SPI NOR", requireChip: true, requireDocument: false)) return;
        if (!_programmers.CanReadNorMemory) { Log("操作未执行：当前设备未提供 NOR 读取校验接口。"); return; }
        ProgrammerConnection session = _programmers.Current!;
        ChipCatalog catalog = _catalog!;
        ChipEntry chip = (ChipEntry)ChipList.SelectedItem;
        try
        {
            long capacity = SelectedChipCapacityBytes(chip);
            NorReadPlan plan = CreateNorReadPlan(catalog, chip, 0, capacity, capacity, _spiFrequency.Hertz);
            string destination = Path.Combine(Path.GetTempPath(), $"flashprogrammer-read-{Guid.NewGuid():N}.bin");
            await ExecuteAsync($"正在读取 NOR（0x0–0x{capacity - 1:X}）…", token =>
                ReadNorIntoNewDocumentAsync(session.SessionId, plan, destination, token, retainEvidence: false));
        }
        catch (Exception ex)
        {
            Log("读取计划未执行：" + ex.Message);

        }
    }

    private async void VerifyNor_Click(object sender, RoutedEventArgs e)
    {
        if (!CanStartProgrammerOperation("SPI NOR", requireChip: true, requireDocument: true)) return;
        if (!_programmers.CanReadNorMemory) { Log("操作未执行：当前设备未提供 NOR 读取校验接口。"); return; }
        ProgrammerConnection session = _programmers.Current!;
        ChipCatalog catalog = _catalog!;
        ChipEntry chip = (ChipEntry)ChipList.SelectedItem;
        DocumentTab tab = Current!;

        FrozenNorReference? frozen = null;
        try
        {
            long capacity = SelectedChipCapacityBytes(chip);
            RequireWholeChipDocument(capacity);
            NorReadPlan plan = CreateNorReadPlan(catalog, chip, 0, capacity, capacity, _spiFrequency.Hertz);
            const long fileOffset = 0;

            SetNorReport(null);
            NorRangeCheckResult? result = null;
            bool completed = await ExecuteAsync("正在校验 NOR…", async token =>
            {
                frozen = await FreezeNorReferenceAsync(tab, fileOffset, plan.Length, token);
                BusyProgress.IsIndeterminate = false;
                BusyProgress.Maximum = plan.Length;
                BusyProgress.Value = 0;
                var progress = CreateNorProgress(plan.Length, "NOR 校验", token);
                try
                {
                    result = await _programmers.VerifyNorAsync(session.SessionId, plan, frozen.Stream, 0, progress, token);
                }
                catch (NorRangeCheckException error)
                {
                    RecordNorReport("verification", session, plan, error.PartialResult, "failed", fileOffset,
                        frozen.Sha256, error.Message);
                    throw;
                }
            });
            if (!completed || result is null || frozen is null) return;
            RecordNorReport("verification", session, plan, result,
                !result.IsComplete ? "incomplete" : result.DifferenceCount == 0 ? "match" : "mismatch",
                fileOffset, frozen.Sha256);
            if (!result.IsComplete)
            {
                string incomplete = $"校验未完成：已比较 {result.BytesChecked:N0} / {result.RequestedBytes:N0} 字节。";
                Log(incomplete);
                return;
            }

            if (result.DifferenceCount == 0)
            {
                string passed = $"校验通过：{result.BytesChecked:N0} 字节。";
                Log(passed);
            }
            else
            {
                long mismatchOffset = checked(fileOffset + result.FirstDifferenceAddress!.Value - plan.Address);
                string failed = $"校验失败：差异字节总数 {result.DifferenceCount:N0}。首处芯片地址 0x{result.FirstDifferenceAddress:X8}，文档偏移 0x{mismatchOffset:X}；期望 {FormatByte(result.Expected)}，实际 {FormatByte(result.Actual)}。";
                Log(failed);
            }
        }
        catch (Exception ex)
        {
            Log("校验计划未执行：" + ex.Message);
        }
        finally
        {
            BusyProgress.IsIndeterminate = true;
            BusyProgress.Value = 0;
            try { frozen?.Dispose(); }
            catch (Exception ex) { Log($"校验快照清理失败：{frozen?.Path}；{ex.Message}"); }
        }
    }

    private async void BlankCheckNor_Click(object sender, RoutedEventArgs e)
    {
        if (!CanStartProgrammerOperation("SPI NOR", requireChip: true, requireDocument: false)) return;
        if (!_programmers.CanReadNorMemory) { Log("操作未执行：当前设备未提供 NOR 读取校验接口。"); return; }
        ProgrammerConnection session = _programmers.Current!;
        ChipCatalog catalog = _catalog!;
        ChipEntry chip = (ChipEntry)ChipList.SelectedItem;
        try
        {
            long capacity = SelectedChipCapacityBytes(chip);
            NorReadPlan plan = CreateNorReadPlan(catalog, chip, 0, capacity, capacity, _spiFrequency.Hertz);

            SetNorReport(null);
            NorRangeCheckResult? result = null;
            bool completed = await ExecuteAsync("正在只读查空 NOR…", async token =>
            {
                BusyProgress.IsIndeterminate = false;
                BusyProgress.Maximum = plan.Length;
                BusyProgress.Value = 0;
                try
                {
                    result = await _programmers.CheckNorErasedAsync(session.SessionId, plan, false,
                        CreateNorProgress(plan.Length, "NOR 查空", token), token);
                }
                catch (NorRangeCheckException error)
                {
                    RecordNorReport("blank check", session, plan, error.PartialResult, "failed", error: error.Message);
                    throw;
                }
            });
            if (!completed || result is null) return;
            RecordNorReport("blank check", session, plan, result,
                !result.IsComplete ? "incomplete" : result.DifferenceCount == 0 ? "blank" : "nonblank");
            if (!result.IsComplete)
            {
                Log("查空未完成。");
                return;
            }
            string report = result.DifferenceCount == 0 ? "芯片为空" : "芯片不为空";
            Log(report);
            ShowOperationMessage(report, "查空结果", MessageBoxButton.OK,
                result.DifferenceCount == 0 ? MessageBoxImage.Information : MessageBoxImage.Warning);
        }
        catch (Exception ex)
        {
            Log("查空计划未执行：" + ex.Message);
            ShowOperationMessage(ex.Message, "检查查空计划", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            BusyProgress.IsIndeterminate = true;
            BusyProgress.Value = 0;
        }
    }

    private IProgress<long> CreateNorProgress(long total, string label, CancellationToken token)
        => new Progress<long>(completed =>
        {
            if (_operation is { } operation && operation.Token == token && !token.IsCancellationRequested)
            {
                BusyProgress.IsIndeterminate = false;
                BusyProgress.Maximum = total;
                BusyProgress.Value = completed;
                StatusText.Text = $"{label}：{completed:N0} / {total:N0} 字节";
            }
        });

    private async Task<FrozenNorReference> FreezeNorReferenceAsync(
        DocumentTab tab, long offset, long length, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(tab);
        if (offset < 0 || length <= 0 || offset > tab.Document.Length || length > tab.Document.Length - offset)
            throw new ArgumentOutOfRangeException(nameof(offset), "冻结参考范围超出当前文档。");
        tab.Commit();
        string path = Path.Combine(Path.GetTempPath(), $"FlashProgrammer-{Guid.NewGuid():N}.snapshot");
        var snapshot = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read,
            NorReadPlan.ChunkBytes, FileOptions.Asynchronous | FileOptions.SequentialScan | FileOptions.DeleteOnClose);
        try
        {
            // The document's existing read/write handle permits readers only; this reader must share that handle's write access.
            await using var source = new FileStream(tab.Document.WorkPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
                NorReadPlan.ChunkBytes, FileOptions.Asynchronous | FileOptions.SequentialScan);
            source.Position = offset;
            byte[] buffer = new byte[NorReadPlan.ChunkBytes];
            using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long remaining = length;
            while (remaining > 0)
            {
                token.ThrowIfCancellationRequested();
                int count = (int)Math.Min(buffer.Length, remaining);
                await source.ReadExactlyAsync(buffer.AsMemory(0, count), token);
                hash.AppendData(buffer, 0, count);
                await snapshot.WriteAsync(buffer.AsMemory(0, count), token);
                remaining -= count;
            }
            await snapshot.FlushAsync(token);
            snapshot.Position = 0;
            string sha256 = Convert.ToHexString(hash.GetHashAndReset());
            token.ThrowIfCancellationRequested();
            return new FrozenNorReference(path, snapshot, sha256);
        }
        catch
        {
            await snapshot.DisposeAsync();
            throw;
        }
    }

    private sealed class FrozenNorReference(string path, FileStream stream, string sha256) : IDisposable
    {
        public string Path { get; } = path;
        public FileStream Stream { get; } = stream;
        public string Sha256 { get; } = sha256;

        // DeleteOnClose owns cleanup of this handle; never delete a potentially substituted path.
        public void Dispose() => Stream.Dispose();
    }

    private static string ValidateNorReadDestination(string destination)
    {
        destination = Path.GetFullPath(destination);
        if (!string.Equals(Path.GetExtension(destination), ".bin", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("NOR 存储区读取只输出原始 BIN；请使用 .bin 扩展名，避免按 Intel HEX 解析原始字节。");
        return destination;
    }

    private async Task ReadNorIntoNewDocumentAsync(Guid sessionId, NorReadPlan plan, string destination,
        CancellationToken token, bool retainEvidence = true)
    {
        if (!_hardwareEnabled) throw new InvalidOperationException("离线模式不允许访问硬件。");
        destination = ValidateNorReadDestination(destination);
        BusyProgress.IsIndeterminate = false;
        BusyProgress.Maximum = plan.Length;
        BusyProgress.Value = 0;
        using ReadPreview preview = await ReadPreview.StartAsync(this, plan.Length, token);
        void PreserveCanceledPrefix()
        {
            preview.PreserveReceivedPrefix();
            if (preview.Received > 0)
                Log($"NOR 读取已取消：HEX 保留 {preview.Received:N0} 个已接收字节；范围从 0x{plan.Address:X8} 开始，读取不完整。");
        }
        FileStream? previewSource = null;
        byte[] previewBytes = new byte[NorReadPlan.ChunkBytes];
        var progress = new InlineProgress(completed => Dispatcher.Invoke(() =>
        {
            token.ThrowIfCancellationRequested();
            previewSource ??= new FileStream(destination + ".partial", FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, NorReadPlan.ChunkBytes, FileOptions.SequentialScan);
            while (preview.Received < completed)
            {
                int count = (int)Math.Min(previewBytes.Length, completed - preview.Received);
                previewSource.ReadExactly(previewBytes.AsSpan(0, count));
                preview.Append(previewBytes.AsSpan(0, count));
            }
            BusyProgress.Value = completed;
            StatusText.Text = $"NOR 读取：{completed:N0} / {plan.Length:N0} 字节";
            _norReadPreviewObservedForCheck?.Invoke(completed);
        }));
        try
        {
            NorReadResult result;
            try { result = await _programmers.ReadNorToFileAsync(sessionId, plan, destination, progress, token); }
            catch (OperationCanceledException)
            {
                PreserveCanceledPrefix();
                throw;
            }
            catch
            {
                Log($"读取失败，恢复文件：{destination}.partial");
                throw;
            }
            try { token.ThrowIfCancellationRequested(); }
            catch (OperationCanceledException)
            {
                PreserveCanceledPrefix();
                throw;
            }
            _ = RequireActiveDebugger<IProgrammerNorMemoryReader>(sessionId);
            preview.Complete();
            if (retainEvidence)
                Log($"读取完成：{result.ValidLength:N0} 字节；文件：{result.OutputPath}；元数据：{result.MetadataPath}。");
            else
            {
                try { File.Delete(result.OutputPath); File.Delete(result.MetadataPath); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { Log("读取完成；临时文件清理未完成：" + ex.Message); }
                Log($"读取完成：{result.ValidLength:N0} 字节。");
            }
        }
        finally { previewSource?.Dispose(); BusyProgress.IsIndeterminate = true; }
    }

    private async void Connect_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _discoveryTask is not null) return;
        if (_programmers.HasOwnedAdapter)
        {
            AutoConnectCheck.IsChecked = false;
            await ExecuteAsync("正在释放编程器…", async _ =>
            {
                await _programmers.DisconnectAsync(CancellationToken.None);
                Log("设备已断开。");
            });
            return;
        }
        if (DeviceList.SelectedItem is not ProgrammerDevice selected) return;
        await ExecuteAsync("正在独占连接编程器…", async token =>
        {
            await _programmers.ConnectAsync(selected, token);
            Log("设备已连接。");
        });
        if (_programmers.HasOwnedAdapter && _hardwareEnabled && AutoConnectCheck.IsChecked == true)
            _discoveryTimer.Start();
        RefreshProgrammerView();
    }

    private async void AutoConnect_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized) return;
        if (AutoConnectCheck.IsChecked == true) await DiscoverAsync(true);
        RefreshProgrammerView();
    }

    private async void Diagnostics_Click(object sender, RoutedEventArgs e)
    {
        await ExecuteAsync("正在检查编程器后端…", async token =>
        {
            var text = new StringBuilder();
            foreach (var backend in _backends)
            {
                text.AppendLine(backend.DisplayName);
                try { text.AppendLine(await backend.DiagnoseAsync(token)); }
                catch (Exception ex) when (ex is not OperationCanceledException) { text.AppendLine(ex.Message); }
                text.AppendLine();
            }
            MessageBox.Show(this, text.ToString(), "FlashProgrammer · 设备诊断");
        });
    }

    private void RefreshProgrammerView()
    {
        if (!IsInitialized) return;
        ProgrammerDevice? device = _programmers.Current?.Device;
        bool known = device?.CapabilitiesKnown == true && !_programmers.RequiresCleanup;
        ProgrammerFunctions functions = known ? device!.Functions : ProgrammerFunctions.None;
        ConnectionText.Text = _programmers.RequiresCleanup ? "设备释放失败"
            : device is null
                ? (!_hardwareEnabled ? "离线模式"
                    : AutoConnectCheck.IsChecked == true ? "未连接" : "未连接")
                : $"已连接 {device.Name}";
        DeviceDetails.Text = device?.Details ?? (_hardwareEnabled ? "CH347 / CH341A" : "");
        DiagnosticsMenuItem.IsEnabled = _hardwareEnabled;
        bool ownsDevice = _programmers.HasOwnedAdapter;
        ConnectButton.IsEnabled = ownsDevice || _hardwareEnabled && DeviceList.SelectedItem is ProgrammerDevice;
        string connectionAction = _programmers.RequiresCleanup ? "重试断开设备" : ownsDevice ? "断开设备" : "连接所选设备";
        ConnectButton.ToolTip = connectionAction;
        System.Windows.Automation.AutomationProperties.SetName(ConnectButton, connectionAction);
        ConnectionButtonIcon.Text = ownsDevice ? "\uE711" : "\uE703";
        SpiFeature.Visibility = functions.HasFlag(ProgrammerFunctions.Spi) ? Visibility.Visible : Visibility.Collapsed;
        I2cFeature.Visibility = functions.HasFlag(ProgrammerFunctions.I2c) ? Visibility.Visible : Visibility.Collapsed;
        JtagFeature.Visibility = functions.HasFlag(ProgrammerFunctions.Jtag) ? Visibility.Visible : Visibility.Collapsed;
        GpioFeature.Visibility = functions.HasFlag(ProgrammerFunctions.Gpio) ? Visibility.Visible : Visibility.Collapsed;
        UartFeature.Visibility = functions.HasFlag(ProgrammerFunctions.Uart) ? Visibility.Visible : Visibility.Collapsed;
        NoFeaturesText.Visibility = functions == ProgrammerFunctions.None ? Visibility.Visible : Visibility.Collapsed;
        SpiModeItem.IsEnabled = functions.HasFlag(ProgrammerFunctions.Spi);
        I2cModeItem.IsEnabled = functions.HasFlag(ProgrammerFunctions.I2c);
        JtagModeItem.IsEnabled = functions.HasFlag(ProgrammerFunctions.Jtag);
        GpioModeItem.IsEnabled = functions.HasFlag(ProgrammerFunctions.Gpio);
        ChipOperationBar.Visibility = Visibility.Visible;
        RefreshChipTypes();
        RefreshNorButtons();

        RefreshDebugViews();
    }

    private void RefreshChipTypes()
    {
        var buses = _catalog?.SelectableChips.Select(c => c.TypeName).Distinct().ToArray() ?? [];
        if (!BusList.Items.Cast<string>().SequenceEqual(buses))
        {
            string? selectedBus = BusList.SelectedItem as string;
            BusList.ItemsSource = buses;
            BusList.SelectedItem = selectedBus is not null && buses.Contains(selectedBus) ? selectedBus : buses.FirstOrDefault();
        }
    }

    private void Bus_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsInitialized) return;
        RefreshChipSelection();
        RefreshNorButtons();

    }

    private void RefreshNorButtons()
    {
        RefreshSerialEepromControls();
        RefreshNandReadControls();
        RefreshNorStatusControls();
        IdentifyButton.IsEnabled = DetectChipButton.IsEnabled = ReadNorButton.IsEnabled = VerifyNorButton.IsEnabled =
            BlankCheckNorButton.IsEnabled = WriteButton.IsEnabled = EraseButton.IsEnabled =
            ProgramFlowButton.IsEnabled = !_busy;
        RefreshProgramFlow();
        RefreshChipFeatures();
    }

    private bool CanStartProgrammerOperation(string bus, bool requireChip = true, bool requireDocument = false,
        ProgrammerFunctions? requiredFunction = null, bool requireSelectedBus = true)
    {
        if (_busy) return false;
        string? reason = !ProgrammerModeItem.IsChecked ? "请切换到编程器模式。"
            : !_hardwareEnabled ? "离线模式不允许访问硬件。"
            : _programmers.Current is null ? "请先连接编程器。"
            : _programmers.RequiresCleanup ? "设备需要先完成断开清理。"
            : requireSelectedBus && BusList.SelectedItem as string != bus ? $"请选择 {bus}。"
            : !_programmers.Current.Device.CapabilitiesKnown ? "当前设备能力未知。" : null;
        if (reason is null)
        {
            ProgrammerFunctions function = requiredFunction ?? (bus is "I2C EEPROM" or "I2C SPD" ? ProgrammerFunctions.I2c : bus is "Microwire" or "MCU" ? ProgrammerFunctions.Gpio : ProgrammerFunctions.Spi);
            if (!_programmers.Current!.Device.Functions.HasFlag(function)) reason = "当前编程器不支持所选接口。";
            else if (requireChip && (_catalog is null || ChipList.SelectedItem is not ChipEntry chip || !_catalog.SelectableChips.Contains(chip) ||
                chip.IsImported && !((bus is "I2C EEPROM" or "I2C SPD") && chip.I2cEepromProtocol is not null ||
                    bus == "SPI NOR" && chip.ReadOpcode is not null || chip.AvrOptions is not null || chip.McuOptions is not null || chip.I2cOptions?.Protection is not null)))
                reason = "请选择有效芯片配置。";
            else if (requireDocument && Current is null) reason = "请先打开或读取文档。";
        }
        if (reason is null) return true;
        Log($"操作未执行：{reason}");
        return false;
    }
    private bool SelectedChipCapacityDiffers(ChipEntry chip)
    {
        try { return SelectedChipCapacityBytes(chip) != chip.CapacityBytes; }
        catch (Exception error) when (error is FormatException or OverflowException or ArgumentOutOfRangeException) { return true; }
    }

    private void RefreshChipSelection()
    {
        if (!IsInitialized) return;
        string? bus = BusList.SelectedItem as string;
        string? selected = (ChipList.SelectedItem as ChipEntry)?.Key;
        var chips = _catalog?.SelectableChips.Where(c => c.TypeName == bus).ToArray() ?? [];
        ChipList.ItemsSource = chips;
        ChipList.SelectedItem = chips.FirstOrDefault(c => c.Key == selected) ?? chips.FirstOrDefault();
        RefreshChipDetails();
    }

    private void Chip_SelectionChanged(object sender, SelectionChangedEventArgs e) => RefreshChipDetails();

    private void RefreshChipDetails()
    {
        if (!IsInitialized) return;
        ChipDetails.Text = ChipList.SelectedItem is ChipEntry chip
            ? $"{chip.Manufacturer}\n容量：{chip.CapacityText} 字节\n页大小：{chip.PageText} 字节\n电压：{chip.VoltageText} V"
            : "";
        if (ChipList.SelectedItem is ChipEntry selectedChip)
        {
            ChipManufacturerText.Text = selectedChip.Manufacturer;
            ChipBitsText.Text = selectedChip.CapacityBytes > 0 ? FormatBitCapacity(selectedChip.CapacityBytes) : "";
            ChipCapacityInput.Text = selectedChip.CapacityText;
            ChipPageInput.Text = selectedChip.PageText;
        }
        else
        {
            ChipManufacturerText.Text = ChipBitsText.Text = ChipCapacityInput.Text = ChipPageInput.Text = "";
        }
        RefreshNorButtons();

        RefreshChipConnectionGuide();
    }
}
