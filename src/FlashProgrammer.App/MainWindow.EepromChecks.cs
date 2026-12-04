using System.IO;
using System.Windows;
using System.Windows.Controls;
using FlashProgrammer.Core.Documents;

namespace FlashProgrammer.App;

public partial class MainWindow
{
    private async Task RunEepromReadChecksAsync(UiCheckBackend backend)
    {
        Check(Current is null && ReadNorButton.IsEnabled && WriteButton.IsEnabled,
            "EEPROM supports full-capacity reading without an input document");
        _detectedI2c = (_programmers.Current!.SessionId, [0x53]);
        long capacity = ((FlashProgrammer.Chips.ChipEntry)ChipList.SelectedItem).CapacityBytes;
        Attach(await BufferDocument.CreateAsync(16, 0xA5));
        DocumentTab original = Current!;
        int documents = Documents.Count, scans = backend.I2cScanCount, probes = backend.I2cProbeAddresses.Count;
        var lastWrite = backend.LastI2cWrite;
        var reads = new List<(byte Device, int Address, int Length)>();
        int mode = 0, dialogs = 0;
        backend.I2cReadOverride = (device, word, length, token) =>
        {
            token.ThrowIfCancellationRequested();
            int address = word.Aggregate(0, (value, next) => (value << 8) | next);
            reads.Add((device, address, length));
            if (reads.Count == 3) Dispatcher.Invoke(() =>
                Check(Current is { IsReading: true } preview && preview != original && preview.Editor.ReadOnlyMode &&
                    preview.Document.Length == 256 && preview.Editor.Length == 256 &&
                    preview.Editor.GetByte(255, true).Item1 == unchecked((byte)255),
                    "EEPROM first chunk is visible read-only while the next chunk is pending, without unread padding"));
            if (address == 256 && mode == 1) throw new IOException("Fake EEPROM second-chunk read failure.");
            if (address == 256 && mode == 2) { _operation!.Cancel(); token.ThrowIfCancellationRequested(); }
            return Task.FromResult(Enumerable.Range(address, length).Select(value => (byte)value).ToArray());
        };
        _messageBoxOverride = (_, _, _, _) => { dialogs++; return MessageBoxResult.OK; };
        try
        {
            ReadNorButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitForUiActionAsync(this);
            DocumentTab completed = Current!;
            Check(Documents.Count == documents + 1 && completed != original && completed.Document.SavedPath is null &&
                completed.Document.IsDirty && !completed.IsReading && completed.Document.Length == capacity &&
                reads.SequenceEqual(Enumerable.Range(0, checked((int)(capacity / 256)))
                    .SelectMany(index => Enumerable.Repeat(((byte)0x53, index * 256, 256), 2))) &&
                Enumerable.Range(0, checked((int)capacity)).All(i => completed.Editor.GetByte(i, true).Item1 == (byte)i) &&
                original.Document.IsDirty && original.Editor.GetByte(0, true).Item1 == 0xA5 && dialogs == 0,
                "EEPROM read uses manual pins and whole-chip range in 256-byte chunks, creating a new unsaved document");
            var readPreviewFake = backend.I2cReadOverride;
            backend.I2cReadOverride = (_, word, length, _) => Task.FromResult(Enumerable.Range(
                word.Aggregate(0, (value, next) => (value << 8) | next), length).Select(value => (byte)value).ToArray());
            VerifyNorButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); await WaitForUiActionAsync(this);
            Check(StatusText.Text.StartsWith("EEPROM 校验通过", StringComparison.Ordinal) && Current == completed,
                "EEPROM standalone verify compares a frozen document without adding a read document");
            backend.I2cReadOverride = (_, _, length, _) => Task.FromResult(Enumerable.Repeat((byte)0xFF, length).ToArray());
            BlankCheckNorButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); await WaitForUiActionAsync(this);
            Check(StatusText.Text.StartsWith("EEPROM 查空通过", StringComparison.Ordinal), "EEPROM standalone blank check reads FF across the whole chip");
            backend.I2cReadOverride = readPreviewFake;
            Documents.Remove(completed);
            completed.Document.Discard(); completed.Dispose();
            EditorTabs.SelectedItem = original;
            reads.Clear(); mode = 1;
            ReadNorButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitForUiActionAsync(this);
            Check(Documents.Count == documents && Current == original && reads.Count == 6 && dialogs == 1,
                "EEPROM read failure after a complete chunk never publishes the partial document");
            reads.Clear(); mode = 2;
            ReadNorButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitForUiActionAsync(this);
            Check(Documents.Count == documents + 1 && Current is { IsReading: false, IsPartialRead: true } canceled && canceled != original &&
                canceled.Editor.ReadOnlyMode && canceled.Document.Length == 256 && canceled.Document.WorkingStream.Length == 256 &&
                Enumerable.Range(0, 256).All(i => canceled.Editor.GetByte(i, true).Item1 == (byte)i) &&
                Documents.Contains(original) && reads.Count == 3 && dialogs == 1 &&
                StatusText.Text.StartsWith("已取消", StringComparison.Ordinal),
                "canceled EEPROM read preserves exactly the received HEX prefix and prior documents without an error");
            Check(backend.I2cScanCount == scans && backend.I2cProbeAddresses.Skip(probes).All(address => address == 0x53) &&
                backend.LastI2cWrite == lastWrite, "EEPROM document reads do not scan, probe or write");
            DocumentTab retainedPrefix = Current!;
            Documents.Remove(retainedPrefix);
            retainedPrefix.Document.Discard(); retainedPrefix.Dispose();
            Documents.Remove(original);
            original.Document.Discard(); original.Dispose();
        }
        finally
        {
            backend.I2cReadOverride = null;
            _messageBoxOverride = null;
        }
    }
}
