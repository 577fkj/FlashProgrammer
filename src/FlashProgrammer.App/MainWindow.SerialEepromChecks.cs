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
    private async Task RunSerialEepromUiChecksAsync(UiCheckBackend backend)
    {
        ChipCatalog originalCatalog = _catalog!;
        DocumentTab? original = Current;
        BusList.SelectedItem = "SPI EEPROM";
        Check(ReadNorButton.IsEnabled && EraseButton.IsEnabled && WriteButton.IsEnabled,
            "supported SPI EEPROM controls remain available");
        JsonNode root = JsonNode.Parse(await File.ReadAllTextAsync(originalCatalog.FilePath))!;
        string path = Path.Combine(Path.GetTempPath(), $"ui-serial-eeprom-{Guid.NewGuid():N}.json");
        await File.WriteAllTextAsync(path, root.ToJsonString());
        byte[] memory = Enumerable.Range(0, 32768).Select(value => (byte)value).ToArray();
        byte status = 0x80;
        bool fail = false, cancel = false, prefixSeen = false;
        backend.SpiTransferOverride = (kind, output, count, token) =>
        {
            token.ThrowIfCancellationRequested();
            byte[] result = [];
            int address = output.Length >= 3 ? output[1] << 8 | output[2] : 0;
            switch (output[0])
            {
                case 0x05: result = [status]; break;
                case 0x06: status |= 2; break;
                case 0x04: status &= 0xFD; break;
                case 0x01: Check((status & 3) == 2, "SPI EEPROM persistent status requires WEL"); status = (byte)(output[1] & 0xFD); break;
                case 0x03:
                    if (address == 4093)
                    {
                        Dispatcher.Invoke(() =>
                        {
                            Check(Current is { IsReading: true } preview && preview.Editor.ReadOnlyMode && preview.Document.Length == 4093 &&
                                preview.Editor.GetByte(4092, true).Item1 == unchecked((byte)(4092)),
                                "SPI EEPROM first received chunk is visible before the second transfer");
                            prefixSeen = true;
                            if (cancel) CancelButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        });
                        token.ThrowIfCancellationRequested();
                        if (fail) throw new IOException("Fake SPI EEPROM read failure.");
                    }
                    result = memory.AsSpan(address, count).ToArray(); break;
                case 0x02:
                    Check((status & 3) == 2, "SPI EEPROM UI programming waits for WEL");
                    output.AsSpan(3).CopyTo(memory.AsSpan(address)); status &= 0xFD; break;
                default: throw new IOException("Unexpected SPI EEPROM UI command.");
            }
            return Task.FromResult(result);
        };
        _messageBoxOverride = (_, _, _, _) => MessageBoxResult.Yes;
        var created = new List<DocumentTab>();
        try
        {
            _catalog = ChipCatalog.Load(path); RefreshChipSelection();
            SerialReadStatusButton.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent)); await WaitForUiActionAsync(this);
            Check(SerialStatusOutput.Text.Contains("SR=80", StringComparison.Ordinal) && SerialProtectButton.IsEnabled,
                "SPI EEPROM SR read is independent of memory-range input");
            SerialProtectButton.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent)); await WaitForUiActionAsync(this);
            Check(status == 0x8C, "SPI EEPROM persistent protection preserves WPEN");
            SerialUnprotectButton.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent)); await WaitForUiActionAsync(this);
            Check(status == 0x80, "SPI EEPROM explicit unprotect verifies BP while preserving WPEN");
            Attach(await BufferDocument.CreateAsync(4, 0xA5));
            DocumentTab preceding = Current!; created.Add(preceding);
            ReadNorButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); await WaitForUiActionAsync(this);
            DocumentTab read = Current!; created.Add(read);
            Check(prefixSeen && read != preceding && read.Document.Length == memory.Length && !read.IsReading && preceding.Document.IsDirty,
                "SPI EEPROM whole-chip read retains a separate unsaved document");
            Documents.Remove(read); read.Document.Discard(); read.Dispose(); created.Remove(read); EditorTabs.SelectedItem = preceding;
            int documents = Documents.Count;
            fail = true;
            ReadNorButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); await WaitForUiActionAsync(this);
            Check(Documents.Count == documents && Current == preceding, "SPI EEPROM read failure removes only its preview");
            fail = false; cancel = true;
            ReadNorButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); await WaitForUiActionAsync(this);
            DocumentTab canceledRead = Current!;
            Check(Documents.Count == documents + 1 && canceledRead is { IsReading: false, IsPartialRead: true } &&
                canceledRead != preceding && canceledRead.Editor.ReadOnlyMode && canceledRead.Document.Length == 4093 &&
                Enumerable.Range(0, 4093).All(i => canceledRead.Editor.GetByte(i, true).Item1 == (byte)(i)) &&
                Documents.Contains(preceding), "SPI EEPROM cancellation preserves the completed HEX prefix and preceding tab");
            Documents.Remove(canceledRead); canceledRead.Document.Discard(); canceledRead.Dispose(); EditorTabs.SelectedItem = preceding;
            cancel = false;
            Attach(await BufferDocument.CreateAsync(memory.Length, 0xA5));
            DocumentTab image = Current!; created.Add(image);
            WriteButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); await WaitForUiActionAsync(this);
            Check(memory.AsSpan().ToArray().All(value => value == 0xA5), "SPI EEPROM UI writes all pages and reads them back");
            VerifyNorButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); await WaitForUiActionAsync(this);
            Check(StatusText.Text.Contains("校验完成", StringComparison.Ordinal), $"SPI EEPROM UI standalone verification uses the frozen document (status={StatusText.Text}; logs={string.Join(" | ", _logs.TakeLast(5))})");
            EraseButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); await WaitForUiActionAsync(this);
            BlankCheckNorButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); await WaitForUiActionAsync(this);
            Check(memory.AsSpan().ToArray().All(value => value == 0xFF) && StatusText.Text.Contains("查空完成", StringComparison.Ordinal),
                "SPI EEPROM UI FF clear and blank checking use the whole chip");
            int transfers = backend.SpiRequests.Count;
            _messageBoxOverride = (_, _, _, _) => MessageBoxResult.No;
            EraseButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); await WaitForUiActionAsync(this);
            Check(backend.SpiRequests.Count == transfers, "declined SPI EEPROM modification performs no transactions");
            backend.SpiTransferOverride = null;

            BusList.SelectedItem = "Microwire";
            Check(SelectedMicrowirePins() == new MicrowirePins(0, 1, 2, 3), "Microwire uses the fixed GPIO pin assignment");
            _messageBoxOverride = (_, _, _, _) => MessageBoxResult.Yes;
            int samples = 0;
            bool mwFail = false, mwCancel = false, wordSeen = false;
            backend.GpioReadOverride = token =>
            {
                token.ThrowIfCancellationRequested();
                int sample = samples++ - 1;
                if (sample < 0) return Task.FromResult(new GpioState(backend.GpioDirection, backend.GpioData));
                if (sample == 17)
                {
                    Dispatcher.Invoke(() =>
                    {
                        Check(Current is { IsReading: true } preview && preview.Editor.ReadOnlyMode && preview.Document.Length == 2 &&
                            preview.Editor.GetByte(0, true).Item1 == 0x12 && preview.Editor.GetByte(1, true).Item1 == 0x34,
                            "Microwire displays each completed big-endian word before the next word");
                        wordSeen = true;
                        if (mwCancel) CancelButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    });
                    token.ThrowIfCancellationRequested();
                    if (mwFail) throw new IOException("Fake Microwire read failure.");
                }
                int bit = sample % 17;
                ushort value = sample / 17 == 0 ? (ushort)0x1234 : (ushort)0x5678;
                bool high = bit != 0 && (value & (1 << (16 - bit))) != 0;
                return Task.FromResult(new GpioState(backend.GpioDirection, (byte)((backend.GpioData & ~8) | (high ? 8 : 0))));
            };
            DocumentTab priorMw = Current!;
            int readDialogs = 0;
            _messageBoxOverride = (_, _, _, _) => { readDialogs++; return MessageBoxResult.No; };
            ReadNorButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); await WaitForUiActionAsync(this);
            DocumentTab mwRead = Current!; created.Add(mwRead);
            Check(readDialogs == 0 && wordSeen && mwRead != priorMw && mwRead.Document.Length == ((FlashProgrammer.Chips.ChipEntry)ChipList.SelectedItem).CapacityBytes && !mwRead.IsReading &&
                mwRead.Editor.GetByte(2, true).Item1 == 0x56 && mwRead.Editor.GetByte(3, true).Item1 == 0x78,
                "Microwire x16 read starts without confirmation and retains exact high-byte/low-byte data");
            Documents.Remove(mwRead); mwRead.Document.Discard(); mwRead.Dispose(); created.Remove(mwRead); EditorTabs.SelectedItem = priorMw;
            int countBefore = Documents.Count;
            samples = 0; mwFail = true;
            ReadNorButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); await WaitForUiActionAsync(this);
            Check(Documents.Count == countBefore && Current == priorMw, "Microwire failed word removes the temporary preview");
            samples = 0; mwFail = false; mwCancel = true;
            ReadNorButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); await WaitForUiActionAsync(this);
            Check(Documents.Count == countBefore + 1 && Current is { IsReading: false, IsPartialRead: true } canceledMw &&
                canceledMw != priorMw && canceledMw.Editor.ReadOnlyMode && canceledMw.Document.Length == 2 &&
                canceledMw.Editor.GetByte(0, true).Item1 == 0x12 && canceledMw.Editor.GetByte(1, true).Item1 == 0x34 &&
                Documents.Contains(priorMw), "Microwire cancellation preserves the received word prefix and preceding document");
        }
        finally
        {
            backend.SpiTransferOverride = null; backend.GpioReadOverride = null; _messageBoxOverride = null;
            foreach (DocumentTab tab in created) { Documents.Remove(tab); tab.Document.Discard(); tab.Dispose(); }
            _catalog = originalCatalog; BusList.SelectedItem = "SPI NOR"; RefreshChipSelection(); EditorTabs.SelectedItem = original;
            File.Delete(path);
        }
    }
}
