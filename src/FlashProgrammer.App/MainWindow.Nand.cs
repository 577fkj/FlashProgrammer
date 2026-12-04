using System.IO;
using System.Windows;
using System.Windows.Controls;
using FlashProgrammer.Chips;
using FlashProgrammer.Core.Documents;
using FlashProgrammer.Core.Programmers;

namespace FlashProgrammer.App;

public partial class MainWindow
{
    private (SpiNandReadProfile Profile, long Address, long Length) CreateNandReadRequest()
    {
        if (_catalog is not { } catalog || ChipList.SelectedItem is not ChipEntry chip)
            throw new InvalidOperationException("请选择 NAND 芯片配置。");
        SpiNandReadProfile profile = SpiNandReadProfile.FromCatalog(catalog, chip, _spiFrequency.Hertz);
        if (SelectedChipCapacityBytes(chip) != profile.CapacityBytes)
            throw new InvalidOperationException("编辑的容量与 NAND 读取配置不一致。");
        return (profile, 0, profile.CapacityBytes);
    }

    private void RefreshNandReadControls()
    {
        bool selected = BusList.SelectedItem as string == "SPI NAND";
        NandReadPanel.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
        RefreshNandOperations();
        RefreshNandDiagnostics();
        RefreshNandDetails();
    }

    private SpiNandReadOptions NandReadOptions() => new(NandRawCheck.IsChecked == true,
        NandIgnoreEccErrorsCheck.IsChecked == true, NandIgnoreBadBlocksCheck.IsChecked != true);

    private void RefreshNandDetails()
    {
        ChipEntry? chip = ChipList.SelectedItem as ChipEntry;
        NandOobSizeText.Text = chip?.SpiNandProgrammingProtocol is { } protocol ? $"{protocol.OobBytes} B" : "—";
        NandEccStateText.Text = "未读取";
        if (_nandProtection is not { } shown || shown.Session != _programmers.Current?.SessionId ||
            shown.ChipKey != chip?.Key || shown.CatalogHash != _catalog?.Sha256) return;
        NandEccStateText.Text = (shown.State.Configuration & 0x10) == 0 ? "关闭" :
            "开启 · " + ((shown.State.Status & 0x30) switch { 0 => "正常", 0x10 => "已纠正", _ => "不可纠正" });
    }

    private async void ReadNand_Click(object sender, RoutedEventArgs e)
    {
        if (!CanStartProgrammerOperation("SPI NAND")) return;
        ProgrammerConnection session = _programmers.Current!;
        try
        {
            var request = CreateNandReadRequest();
            await ExecuteAsync("NAND 主区读取中…", token => ReadNandIntoNewDocumentAsync(session.SessionId,
                request.Profile, request.Address, request.Length, token));
        }
        catch (Exception error)
        {
            Log("NAND 读取计划未执行：" + error.Message);
            ShowOperationMessage(error.Message, "检查 NAND 读取范围", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async Task ReadNandIntoNewDocumentAsync(Guid sessionId, SpiNandReadProfile profile,
        long address, long length, CancellationToken token)
    {
        if (!_hardwareEnabled) throw new InvalidOperationException("离线模式不允许访问硬件。");
        IProgrammerSpiDebugger spi = RequireActiveDebugger<IProgrammerSpiDebugger>(sessionId);
        if (_programmers.Current is not { Device.CapabilitiesKnown: true } session ||
            !session.Device.Functions.HasFlag(ProgrammerFunctions.Spi))
            throw new InvalidOperationException("当前设备会话不支持 SPI。");
        SpiNandReadResult? result = null;
        SpiNandReadOptions options = NandReadOptions();
        await ReadNandStatusAsync(sessionId, profile, spi, token);
        await ReadIntoNewDocumentAsync(sessionId, length, async destination =>
        {
            result = await SpiNandReader.ReadMainAsync(profile, address, length,
                destination, spi, CreateNorProgress(length, "NAND 主区读取", token), token, options);
            return result.BytesWritten;
        }, token);
        await ReadNandStatusAsync(sessionId, profile, spi, token);
        Log($"NAND 主区读取完成：设备可见地址 0x{address:X}–0x{address + length - 1:X}，{length:N0} 字节；ECC 已纠正页 {result!.CorrectedPages:N0}；未保存。");
    }

    private async Task ReadIntoNewDocumentAsync(Guid sessionId, long length,
        Func<Stream, Task<long>> read, CancellationToken token)
    {
        if (!_hardwareEnabled) throw new InvalidOperationException("离线模式不允许访问硬件。");
        BusyProgress.IsIndeterminate = false;
        BusyProgress.Maximum = length;
        BusyProgress.Value = 0;
        using ReadPreview preview = await ReadPreview.StartAsync(this, length, token);
        try
        {
            using var destination = new PreviewWriteStream(this, preview);
            try
            {
                if (await read(destination) != length) throw new IOException("读取未返回完整范围。");
                token.ThrowIfCancellationRequested();
                if (_programmers.RequiresCleanup || _programmers.Current?.SessionId != sessionId)
                    throw new InvalidOperationException("读取期间设备会话已变更。");
                preview.Complete();
            }
            catch (OperationCanceledException)
            {
                preview.PreserveReceivedPrefix();
                if (preview.Received > 0)
                    Log($"读取已取消：HEX 保留 {preview.Received:N0} 个已接收字节；读取不完整。");
                throw;
            }
            catch (SpiNandReadException error)
            {
                if (error.Status is byte status && _nandProtection is { } shown && shown.Session == sessionId)
                {
                    _nandProtection = (shown.Session, shown.ChipKey, shown.CatalogHash, shown.State with { Status = status });
                    RefreshNandDetails();
                }
                throw;
            }
        }
        finally
        {
            BusyProgress.IsIndeterminate = true;
            BusyProgress.Value = 0;
        }
    }
}
