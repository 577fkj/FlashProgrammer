using System.IO;
using System.Windows;
using System.Windows.Controls;
using FlashProgrammer.Chips;
using FlashProgrammer.Core.Programmers;
using Microsoft.Win32;

namespace FlashProgrammer.App;

public partial class MainWindow
{
    private SpiNandBadBlockMap? _nandMap;
    private Guid? _nandMapSession;
    private static string NandDeviceBinding(ProgrammerConnection session)
        => $"{session.Device.BackendId}:{session.Device.Identity}";

    private bool NandMapMatches(SpiNandProgramProfile profile, ProgrammerConnection session, string label)
        => _nandMap is { } map && map.ChipKey == profile.ChipKey && map.CatalogSha256 == profile.CatalogSha256 &&
           map.DeviceBinding == NandDeviceBinding(session) && map.TargetLabel == label;

    private void RefreshNandOperations()
    {
        if (_nandMap is { } current && (_programmers.Current?.SessionId != _nandMapSession ||
            ChipList.SelectedItem is not ChipEntry selected || current.ChipKey != selected.Key)) _nandMap = null;
        foreach (Button button in new[] { NandCaptureMapButton, NandOpenMapButton }) button.IsEnabled = !_busy;
        NandSaveMapButton.IsEnabled = !_busy && _nandMap is not null;
        NandMapOutput.Text = _nandMap is { } map ? $"坏块 {map.BadBlockCount} / {map.Markers.Count}" : "";
    }

    private async void NandAction_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || sender is not FrameworkElement { Tag: string action }) return;
        await NandActionAsync(action);
    }

    private async Task<bool> NandActionAsync(string action)
    {
        if (_busy) return false;
        bool succeeded = false;
        if (action is "OpenMap" or "SaveMap")
        {
            try
            {
                if (action == "OpenMap")
                {
                    var dialog = new OpenFileDialog { Filter = "NAND 坏块图|*.json" };
                    if (dialog.ShowDialog(this) != true) return false;
                    using var source = File.OpenRead(dialog.FileName);
                    _nandMap = SpiNandBadBlockMap.Load(source);
                    _nandMapSession = _programmers.Current?.SessionId;
                }
                else if (_nandMap is { } map)
                {
                    var dialog = new SaveFileDialog { Filter = "NAND 坏块图|*.json", FileName = "nand-bad-block-map.json" };
                    if (dialog.ShowDialog(this) != true) return false;
                    using var destination = new FileStream(dialog.FileName, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    map.Save(destination);
                    destination.Flush(true);
                }
                RefreshNandReadControls();
                succeeded = true;
            }
            catch (Exception error) { ShowOperationMessage(error.Message, "坏块图未完成", MessageBoxButton.OK, MessageBoxImage.Warning); }
            return succeeded;
        }
        if (!CanStartProgrammerOperation("SPI NAND", requireDocument: action is "Program" or "Verify")) return false;
        ProgrammerConnection session = _programmers.Current!;
        ChipCatalog catalog = _catalog!;
        ChipEntry chip = (ChipEntry)ChipList.SelectedItem;
        try
        {
            var request = CreateNandReadRequest();
            if (action is "Program" or "Verify") RequireWholeChipDocument(request.Length);
            string label = _nandMap?.TargetLabel ?? "", binding = NandDeviceBinding(session);
            DocumentTab? image = Current;
            bool completed = await ExecuteAsync("NAND 操作中…", async token =>
            {
                IProgrammerSpiDebugger spi = RequireActiveDebugger<IProgrammerSpiDebugger>(session.SessionId);
                if (!spi.CanDebugSpi) throw new NotSupportedException("当前设备未提供 SPI 事务。");
                BusyProgress.IsIndeterminate = false; BusyProgress.Maximum = request.Length; BusyProgress.Value = 0;
                switch (action)
                {
                    case "Identify":
                        try
                        {
                            byte[] id = await spi.ExecuteSpiTransferAsync(SpiTransferKind.CommandRead, [request.Profile.Protocol.ReadIdOpcode, 0],
                                3, new SpiDebugSettings(Clock: request.Profile.ClockIndex), token);
                            Log($"NAND JEDEC ID：{Convert.ToHexString(id)}；{(id.SequenceEqual(new byte[] { 0xEF, 0xAA, 0x21 }) ? "匹配" : "未匹配")}。");
                        }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception error) { Log("NAND ID 未匹配；读取失败：" + error.Message); }
                        break;
                    case "Verify":
                        if (image is null) throw new InvalidOperationException("请先打开或读取文档。");
                        using (FrozenNorReference frozen = await FreezeNorReferenceAsync(image, 0, request.Length, token))
                            await SpiNandProgrammer.VerifyMainAsync(request.Profile, request.Address, request.Length,
                                frozen.Stream, 0, spi, CreateNorProgress(request.Length, "NAND 校验", token), token);
                        Log($"NAND 主区校验通过：{request.Length:N0} 字节。");
                        break;
                    case "Blank":
                        await SpiNandProgrammer.BlankCheckMainAsync(request.Profile, request.Address, request.Length, spi,
                            CreateNorProgress(request.Length, "NAND 查空", token), token);
                        Log($"NAND 主区查空通过：{request.Length:N0} 字节。");
                        break;
                    case "CaptureMap":
                        SpiNandProgramProfile capture = SpiNandProgramProfile.FromCatalog(catalog, chip, _spiFrequency.Hertz);
                        BusyProgress.Maximum = capture.Protocol.BlockCount;
                        _nandMap = null;
                        _nandMap = await SpiNandDiagnostics.ScanBadBlocksAsync(capture, binding,
                            spi, new InlineProgress(completed => Dispatcher.Invoke(() =>
                            { BusyProgress.Value = completed; StatusText.Text = $"NAND 坏块扫描：{completed} / {capture.Protocol.BlockCount} 块"; })), token);
                        _ = RequireActiveDebugger<IProgrammerSpiDebugger>(session.SessionId);
                        _nandMapSession = session.SessionId;
                        await ReadNandStatusAsync(session.SessionId, request.Profile, spi, token);
                        Log($"NAND 坏块图：{_nandMap.BadBlockCount} / {_nandMap.Markers.Count} 块标记为坏或不可信。");
                        break;
                    case "Program":
                    case "Erase":
            SpiNandProgramProfile profile = SpiNandProgramProfile.FromCatalog(catalog, chip, _spiFrequency.Hertz);
                        if (!NandMapMatches(profile, session, label)) throw new InvalidOperationException("坏块图与当前设备或芯片配置不匹配。");
                        FrozenNorReference? frozenImage = null;
                        try
                        {
                            if (action == "Program")
                            {
                                if (image is null || image.Editor.ReadOnlyMode) throw new InvalidOperationException("需要可写文档作为输入。");
                                frozenImage = await FreezeNorReferenceAsync(image, 0, request.Length, token);
                            }
                            string prompt = $"编程器：{binding}\n芯片：{chip.Model}\n" +
                                $"设备可见主区：0x{request.Address:X8}–0x{request.Address + request.Length - 1:X8}（{request.Length:N0} 字节）\n" +
                                $"块大小：{profile.BlockBytes:N0} 字节\n镜像 SHA-256：{frozenImage?.Sha256 ?? "—"}\n\n确认{(action == "Program" ? "擦除、写入并校验" : "擦除并查空")}？";
                            if (ShowOperationMessage(prompt, "确认 NAND 计划", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
                            _ = RequireActiveDebugger<IProgrammerSpiDebugger>(session.SessionId);
                            SpiNandOperationResult result = frozenImage is not null
                                ? await SpiNandProgrammer.ProgramAsync(SpiNandOperationPlan.CreateProgram(profile, _nandMap!, binding, label,
                                    request.Address, request.Length, frozenImage.Sha256, true), frozenImage.Stream, 0, binding, label, spi,
                                    CreateNorProgress(request.Length, "NAND 擦写校验", token), token)
                                : await SpiNandProgrammer.EraseAsync(SpiNandOperationPlan.CreateErase(profile, _nandMap!, binding, label,
                                    request.Address, request.Length, true), binding, label, spi, CreateNorProgress(request.Length, "NAND 擦除", token), token);
                            Log($"NAND 完成：验证 {result.VerifiedBytes:N0} 字节，擦除 {result.ErasedBlocks} 块，编程 {result.ProgrammedPages} 页。");
                        }
                        finally { frozenImage?.Dispose(); }
                        break;
                }
                _ = RequireActiveDebugger<IProgrammerSpiDebugger>(session.SessionId);
                succeeded = true;
            }, logErrorsOnly: action == "Identify");
            return completed && succeeded;
        }
        catch (Exception error) { Log("NAND 未执行：" + error.Message); if (action != "Identify") ShowOperationMessage(error.Message, "检查 NAND 计划", MessageBoxButton.OK, MessageBoxImage.Warning); }
        finally { BusyProgress.IsIndeterminate = true; BusyProgress.Value = 0; }
        return false;
    }
}
