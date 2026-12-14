using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using FlashProgrammer.Core.Documents;
using FlashProgrammer.Core.Programmers;
using FlashProgrammer.Chips;

namespace FlashProgrammer.App;

public partial class MainWindow
{
    private async Task RunNandOperationChecksAsync(UiCheckBackend backend)
    {
        ChipCatalog originalCatalog = _catalog!;
        JsonNode root = JsonNode.Parse(await File.ReadAllTextAsync(originalCatalog.FilePath))!;
        JsonNode chip = root["chips"]!.AsArray().Single(entry => entry!["bus"]!.GetValue<string>() == "SPI_NAND")!;
        string path = Path.Combine(Path.GetTempPath(), $"ui-nand-{Guid.NewGuid():N}.json");
        string rawPath = Path.Combine(Path.GetTempPath(), $"ui-nand-raw-{Guid.NewGuid():N}.bin");
        await File.WriteAllTextAsync(path, root.ToJsonString());
        _catalog = ChipCatalog.Load(path); RefreshChipSelection();
        var pages = new Dictionary<int, byte[]>();
        int page = 0, writeEnables = 0;
        byte protection = 4, configuration = 0x18;
        bool dumpPreviewChecked = false, failDump = false, cancelDump = false;
        bool wel = false;
        byte[] load = [];
        backend.SpiTransferOverride = (kind, output, count, token) =>
        {
            token.ThrowIfCancellationRequested();
            byte[] result = [];
            int Row() => (output[1] << 16) | (output[2] << 8) | output[3];
            if (kind == SpiTransferKind.CommandRead)
            {
                if (output[0] == 0x03 && count == 2112 && page == 1 && configuration == 0x08)
                {
                    Dispatcher.Invoke(() =>
                    {
                        Check(Current is { IsReading: true } preview && preview.Editor.ReadOnlyMode && preview.Document.Length == 2112,
                            "NAND main+OOB displays the first received page before the second read");
                        dumpPreviewChecked = true;
                        if (cancelDump) CancelButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    });
                    token.ThrowIfCancellationRequested();
                    if (failDump) throw new IOException("Fake OOB read failure.");
                }
                result = output[0] switch
                {
                    0x9F => [0xEF, 0xAA, 0x21],
                    0x0F => [output[1] == 0xA0 ? protection : output[1] == 0xB0 ? configuration : output[1] == 0xC0 && wel ? (byte)2 : (byte)0],
                    0xA5 => new byte[count],
                    0x03 when count == 2112 => pages.TryGetValue(page, out byte[]? rawPage) && rawPage.Length == 2112
                        ? rawPage.ToArray() : Enumerable.Repeat((byte)0xFF, count).ToArray(),
                    0x03 when output[1] == 0x08 && count == 2 =>
                        pages.TryGetValue(page, out byte[]? markedPage) && markedPage.Length == 2112 ? markedPage[2048..2050] : [0xFF, 0xFF],
                    0x03 => Enumerable.Range((output[1] << 8) | output[2], count)
                        .Select(column => column < 2048 && pages.TryGetValue(page, out byte[]? bytes) ? bytes[column] : (byte)0xFF).ToArray(),
                    _ => throw new IOException("Unexpected NAND read command.")
                };
            }
            else
            {
                switch (output[0])
                {
                    case 0x1F: if (output[1] == 0xA0) protection = output[2]; else if (output[1] == 0xB0) configuration = output[2]; break;
                    case 0x13: page = Row(); break;
                    case 0x06: wel = true; writeEnables++; break;
                    case 0x04: wel = false; break;
                    case 0xD8:
                        Check(wel, "NAND erase requires WEL");
                        int first = Row();
                        foreach (int key in pages.Keys.Where(key => key >= first && key < first + 64).ToArray()) pages.Remove(key);
                        wel = false; break;
                    case 0x02: load = output[3..]; break;
                    case 0x10: Check(wel, "NAND program requires WEL"); pages[Row()] = load.ToArray(); wel = false; break;
                    default: throw new IOException("Unexpected NAND write command.");
                }
            }
            return Task.FromResult(result);
        };
        _messageBoxOverride = (_, _, _, _) => MessageBoxResult.Yes;
        try
        {
            NandCaptureMapButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); await WaitForUiActionAsync(this);
            Check(_nandMap is { BadBlockCount: 0, FactoryMarkersIntactConfirmed: false,
                Origin: SpiNandBadBlockMapOrigin.CurrentSpareMarkerScan } map && map.Markers.Count == 1024 && configuration == 0x18,
                "NAND scans current spare markers without a label or factory assertion and restores ECC");
            using var saved = new MemoryStream();
            _nandMap!.Save(saved); saved.Position = 0; _nandMap = SpiNandBadBlockMap.Load(saved);
            SpiNandBadBlockMap savedMap = _nandMap;
            _nandMap = null;
            Check(EraseButton.IsEnabled && WriteButton.IsEnabled, "NAND map mismatch is validated on click");
            await CheckRejectedProgrammerActionAsync(EraseButton, backend);
            _nandMap = savedMap;
            int writes = writeEnables;
            _messageBoxOverride = (_, _, _, _) => MessageBoxResult.No;
            EraseButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); await WaitForUiActionAsync(this);
            Check(writeEnables == writes, "declining whole-chip NAND erase sends no WREN");
            _messageBoxOverride = (_, _, _, _) => MessageBoxResult.Yes;
            NandReadProtectionButton.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent)); await WaitForUiActionAsync(this);
            Check(ReadNorButton.IsEnabled && NandProtectionOutput.Text.Contains("A0=04", StringComparison.Ordinal) && NandProtectButton.IsEnabled,
                "NAND A0 read/protection is independent of the selected data area");
            NandProtectButton.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent)); await WaitForUiActionAsync(this);
            Check(protection == 0x7C, "NAND protection keeps TB while setting BP");
            NandUnprotectButton.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent)); await WaitForUiActionAsync(this);
            Check(protection == 4, "NAND unprotect preserves TB and verifies readback");
            NandReadLutButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); await WaitForUiActionAsync(this);
            Check(NandDiagnosticOutput.Text.Split(Environment.NewLine).Length == 20, "NAND shows all twenty read-only LUT slots");
            NandAreaInput.SelectedIndex = 1; NandRawCheck.IsChecked = true;
            DocumentTab? image = Current;
            int documents = Documents.Count;
            failDump = true;
            ReadNorButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); await WaitForUiActionAsync(this);
            Check(dumpPreviewChecked && Documents.Count == documents && Current == image && configuration == 0x18, "NAND OOB failure restores B0 and the preceding document");
            failDump = false; cancelDump = true;
            ReadNorButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); await WaitForUiActionAsync(this);
            DocumentTab canceledDump = Current!;
            Check(Documents.Count == documents + 1 && canceledDump is { IsReading: false, IsPartialRead: true } &&
                canceledDump.Editor.ReadOnlyMode && canceledDump.Document.Length == 2112 && (image is null || Documents.Contains(image)) && configuration == 0x18,
                "NAND OOB cancellation retains the received page prefix and restores B0 without replacing the prior document");
            Documents.Remove(canceledDump); canceledDump.Document.Discard(); canceledDump.Dispose(); EditorTabs.SelectedItem = image;
            cancelDump = false; NandRawCheck.IsChecked = false;
            NandAreaInput.SelectedIndex = 2;
            SpiNandLogicalReadPlan logical = CreateNandLogicalPlan();
            Check(logical.Address == 0 && logical.Length == logical.CapacityBytes && logical.Segments.Count == 1024,
                "logical NAND toolbar plans cover every good block in the bound map");
            _messageBoxOverride = (_, _, _, _) => MessageBoxResult.No;
            EraseButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); await WaitForUiActionAsync(this);
            Check(writeEnables == writes, "declining the complete logical NAND erase sends no WREN");
            _nandMap = null;
            int transfers = backend.SpiRequests.Count;
            foreach (int area in new[] { 0, 1, 2 })
            {
                NandAreaInput.SelectedIndex = area;
                EraseButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); await WaitForUiActionAsync(this);
                WriteButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); await WaitForUiActionAsync(this);
            }
            Check(backend.SpiRequests.Count == transfers, "missing NAND map/input prevents target I/O in all data areas");
        }
        finally
        {
            backend.SpiTransferOverride = null; _messageBoxOverride = null; _nandMap = null; _nandProtection = null; _nandRawImagePath = null;
            NandAreaInput.SelectedIndex = 0;
            _catalog = originalCatalog; RefreshChipSelection(); File.Delete(path); File.Delete(rawPath);
        }
    }
}
