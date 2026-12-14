using System.IO;
using System.Windows;
using System.Windows.Controls;
using FlashProgrammer.Core.Documents;
using FlashProgrammer.Core.Programmers;

namespace FlashProgrammer.App;

public partial class MainWindow
{
    private async Task RunNandReadChecksAsync(UiCheckBackend backend, string resultDirectory)
    {
        Check(ReadNorButton.IsEnabled && NandReadPanel.Visibility == Visibility.Visible &&
            WriteButton.IsEnabled && EraseButton.IsEnabled,
            "NAND main-area read remains available and generic NOR toolbar controls stay enabled by default");
        Attach(await BufferDocument.CreateAsync(16, 0xA5));
        DocumentTab original = Current!;
        int documents = Documents.Count;
        bool wrongId = true, failEcc = false, cancel = false;
        int page = 0;
        var cacheRanges = new List<(int Address, int Length)>();
        var dialogs = new List<string>();
        backend.SpiTransferOverride = (kind, output, inputLength, token) =>
        {
            token.ThrowIfCancellationRequested();
            byte[] response;
            if (kind == SpiTransferKind.CommandRead && output.SequenceEqual(new byte[] { 0x9F, 0 }))
            {
                page = 0;
                response = wrongId ? [0, 0, 0] : [0xEF, 0xAA, 0x21];
            }
            else if (kind == SpiTransferKind.CommandRead && output.SequenceEqual(new byte[] { 0x0F, 0xB0 }))
                response = [0x18];
            else if (kind == SpiTransferKind.CommandRead && output.SequenceEqual(new byte[] { 0x0F, 0xA0 }))
                response = [0];
            else if (kind == SpiTransferKind.CommandRead && output.SequenceEqual(new byte[] { 0x0F, 0xC0 }))
                response = [failEcc && page == 1 ? (byte)0x20 : (byte)0];
            else if (kind == SpiTransferKind.Write && output.Length == 4 && output[0] == 0x13)
            {
                page = (output[1] << 16) | (output[2] << 8) | output[3];
                if (page == 1) Dispatcher.Invoke(() =>
                    Check(Current is { IsReading: true } preview && preview != original && preview.Editor.ReadOnlyMode &&
                        preview.Editor.Length == 2048 && preview.Document.Length == 2048 && preview.Editor.GetByte(2047, true).Item1 == 0xFF,
                        "NAND first page prefix is visible read-only before the next page without unread padding"));
                if (cancel && page == 1) { _operation!.Cancel(); token.ThrowIfCancellationRequested(); }
                response = [];
            }
            else if (kind == SpiTransferKind.CommandRead && output.Length == 4 && output[0] == 0x03)
            {
                if (output[1] == 0x08 && output[2] == 0 && inputLength == 2)
                    return Task.FromResult(new byte[] { 0xFF, 0xFF });
                int address = page * 2048 + (output[1] << 8) + output[2];
                cacheRanges.Add((address, inputLength));
                response = Enumerable.Range(0, inputLength).Select(i => (byte)(address + i)).ToArray();
            }
            else throw new IOException("Unexpected NAND UI fake transaction.");
            return Task.FromResult(response);
        };
        _messageBoxOverride = (_, caption, _, _) => { dialogs.Add(caption); return MessageBoxResult.OK; };
        try
        {
            ReadNorButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitForUiActionAsync(this);
            Check(Documents.Count == documents && Current == original && cacheRanges.Count == 0 && dialogs.Count == 1,
                "fresh NAND ID mismatch commits no document or cache data");
            wrongId = false; failEcc = true;
            ReadNorButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitForUiActionAsync(this);
            Check(Documents.Count == documents && Current == original &&
                cacheRanges.SequenceEqual(new[] { (0, 2048) }) && dialogs.Count == 2,
                "NAND ECC failure after a partial page range never commits the partial document");
            failEcc = false; cancel = true; cacheRanges.Clear();
            ReadNorButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitForUiActionAsync(this);
            Check(Documents.Count == documents + 1 && Current is { IsReading: false, IsPartialRead: true } canceledPreview &&
                canceledPreview != original && canceledPreview.Editor.ReadOnlyMode && canceledPreview.Document.Length == 2048 &&
                canceledPreview.Editor.GetByte(2047, true).Item1 == 0xFF && Documents.Contains(original) && dialogs.Count == 2 &&
                StatusText.Text.StartsWith("已取消", StringComparison.Ordinal),
                "canceled NAND read preserves the received HEX prefix and original document without completion/error dialogs");
            DocumentTab retainedPrefix = Current!;
            await IdleAsync();
            Capture(Path.Combine(resultDirectory, "nand-main-read-fake.png"));
            Documents.Remove(retainedPrefix);
            retainedPrefix.Document.Discard(); retainedPrefix.Dispose();
            Documents.Remove(original);
            original.Document.Discard(); original.Dispose();
            await RunNandOperationChecksAsync(backend);
        }
        finally
        {
            backend.SpiTransferOverride = null;
            _messageBoxOverride = null;
        }
    }
}
