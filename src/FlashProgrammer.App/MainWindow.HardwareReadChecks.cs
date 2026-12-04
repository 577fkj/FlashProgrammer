using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using FlashProgrammer.Chips;
using FlashProgrammer.Core.Documents;
using FlashProgrammer.Core.Programmers;

namespace FlashProgrammer.App;

public partial class MainWindow
{
    private Action<long>? _norReadPreviewObservedForCheck;
    private Action<NorStatusEditorWindow>? _norStatusEditorOpenedForCheck;

    /// <summary>Explicit real-CH347 read-only WPF acceptance for the manually confirmed EF4016 target.</summary>
    public async Task RunHardwareReadCheckAsync(string resultDirectory)
    {
        resultDirectory = Path.GetFullPath(resultDirectory);
        Directory.CreateDirectory(resultDirectory);
        var report = new StringBuilder("FlashProgrammer WPF real-CH347 read-only check\n");
        var unexpectedDialogs = new List<string>();
        int exitCode = 0;
        void Pass(string text)
        {
            report.AppendLine("PASS: " + text);
            File.WriteAllText(Path.Combine(resultDirectory, "ui-hardware-read-test.txt"), report.ToString());
        }
        try
        {
            Check(_hardwareEnabled, "hardware read check requires explicit hardware startup");
            var startup = Stopwatch.StartNew();
            while ((_catalog is null || _catalogLoading || _discoveryTask is not null || _programmers.Current is null) && startup.Elapsed < TimeSpan.FromSeconds(30))
                await Task.Delay(20);
            _catalogTimer.Stop();
            await StopDiscoveryAsync();
            AutoConnectCheck.IsChecked = false;
            Check(_catalog is not null && _programmers.Current is { Device.BackendId: "ch347" } &&
                _programmers.LastScan.Devices.Count(device => device.Functions.HasFlag(ProgrammerFunctions.Spi)) == 1,
                "exactly one real CH347 SPI target is connected");
            ProgrammerConnection session = _programmers.Current!;
            report.AppendLine($"Device: {session.Device.DisplayName}; identity: {session.Device.Identity}; catalog: {_catalog!.Sha256}");
            ChipEntry chip = _catalog.Chips.Single(item => item.Model == "W25Q32BV");
            BusList.SelectedItem = "SPI NOR";
            ChipList.SelectedItem = chip;
            RefreshNorButtons();
            Check(chip.CapacityBytes == 4 * 1024 * 1024 && chip.ClockHz == 30000000 && ReadNorButton.IsEnabled && NorReadStatusItem.IsEnabled && NorWriteStatusItem.IsEnabled,
                "manual EF4016 profile exposes read and declared SREG actions");
            _messageBoxOverride = (text, caption, _, _) =>
            {
                unexpectedDialogs.Add(caption + ": " + text);
                return MessageBoxResult.No;
            };

            await CheckIdChipSearchAsync([0xEF, 0x40, 0x16], chip,
                Path.Combine(resultDirectory, "real-id-chip-selection.png"), confirm: true);
            string identification = _logs.Last(log => log.Contains("SPI NOR ID", StringComparison.Ordinal));
            Check(identification.Contains("EF4016", StringComparison.Ordinal) &&
                ReferenceEquals(ChipList.SelectedItem, chip) && unexpectedDialogs.Count == 0,
                "real ID matches the manual configuration without automatic suffix selection or a dialog");
            Pass(identification);

            NorReadStatusItem.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            await WaitForHardwareUiIdleAsync();
            string menuStatus = _logs.Last(log => log.Contains($"NOR SREG {chip.Model}：", StringComparison.Ordinal));
            Check(menuStatus.Contains("SR1=", StringComparison.Ordinal) && menuStatus.Contains("SR2=", StringComparison.Ordinal) &&
                unexpectedDialogs.Count == 0, "production read-SREG menu reads real SR1/SR2 and logs binary plus HEX");
            Pass(menuStatus);

            var editorDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _norStatusEditorOpenedForCheck = editor => editor.Loaded += async (_, _) =>
            {
                try
                {
                    Check(!editor.WriteButtonForTest.IsEnabled && editor.ReadButtonForTestEnabled,
                        "production editor starts without a writable snapshot");
                    editor.ReadButtonForTest.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    var wait = Stopwatch.StartNew();
                    while (!editor.ReadButtonForTestEnabled && wait.Elapsed < TimeSpan.FromSeconds(30)) await Task.Delay(20);
                    Check(editor.ReadButtonForTestEnabled && editor.WriteButtonForTest.IsEnabled && editor.ReadOnlyFieldsDisabledForTest &&
                        editor.HasDisabledFieldForTest(0, "WEL") && editor.HasDisabledFieldForTest(0, "BUSY"),
                        "real editor read enables write only after success and leaves RO/OTP choices disabled");
                    foreach (int register in new[] { 0, 1 })
                    {
                        byte value = Convert.ToByte(editor.RegisterTextForTest(register), 16);
                        Check(menuStatus.Contains($"SR{register + 1}={Convert.ToString(value, 2).PadLeft(8, '0')} ({value:X2})", StringComparison.Ordinal),
                            "editor HEX agrees with independently invoked real menu read");
                        for (int bit = 0; bit < 8; bit++)
                        {
                            var options = editor.BitOptionsForTest(register, (byte)(1 << bit));
                            Check(options.One.IsChecked == ((value & (1 << bit)) != 0) && options.Zero.IsChecked != options.One.IsChecked,
                                "every real SREG bit including RO/reserved/OTP reflects the read HEX");
                        }
                    }
                    await IdleAsync();
                    CaptureElement(editor, Path.Combine(resultDirectory, "real-sreg-editor-read.png"));
                    Pass("Production SREG editor: unread write disabled; real Read refreshes both HEX bytes and all 0/1 radios; write enabled; WEL/BUSY/OTP disabled. No SREG write invoked.");
                    editorDone.SetResult();
                }
                catch (Exception error) { editorDone.SetException(error); }
                finally { editor.Close(); }
            };
            NorWriteStatusItem.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            await editorDone.Task.WaitAsync(TimeSpan.FromSeconds(40));
            _norStatusEditorOpenedForCheck = null;

            DocumentTab previous = Attach(await BufferDocument.CreateAsync(16, 0xA5));
            int documentsBeforeRead = Documents.Count;
            long received = 0;
            _norReadPreviewObservedForCheck = completed =>
            {
                Check(received == 0 && completed == NorReadPlan.ChunkBytes && completed < chip.CapacityBytes,
                    "first persisted real read chunk is observed before another chunk starts");
                received = completed;
                Check(Current is { IsReading: true } tab && tab != previous && tab.Editor.ReadOnlyMode &&
                    tab.Document.Length == completed && tab.Editor.Length == completed &&
                    tab.Editor.GetByte(0, true).Item1 == 0xFF && tab.Editor.GetByte(completed - 1, true).Item1 == 0xFF,
                    "real received prefix is visible in HEX without unread padding");
                Current!.Editor.RefreshView(controlResize: true);
                Capture(Path.Combine(resultDirectory, "real-read-live-prefix.png"));
                Check(CancelButton.IsEnabled, "production cancel is enabled during real read");
                CancelButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(!CancelButton.IsEnabled, "real cancel click disables stop while cancellation completes");
            };
            ReadNorButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitForHardwareUiIdleAsync();
            _norReadPreviewObservedForCheck = null;
            DocumentTab partial = Current!;
            Check(received == NorReadPlan.ChunkBytes && Documents.Count == documentsBeforeRead + 1 &&
                partial.IsPartialRead && !partial.IsReading && partial.Editor.ReadOnlyMode &&
                partial.Document.Length == received && Documents.Contains(previous) && previous.Editor.GetByte(0, true).Item1 == 0xA5 &&
                _logs.Any(log => log.Contains($"HEX 保留 {received:N0}", StringComparison.Ordinal)) && unexpectedDialogs.Count == 0,
                "real cancellation retains exactly received prefix read-only and preserves the previous document without errors");
            byte[] prefix = ReadHardwareDocument(partial);
            Check(prefix.All(value => value == 0xFF), "all retained prefix bytes match the hardware qualification final erased state");
            await File.WriteAllBytesAsync(Path.Combine(resultDirectory, "real-canceled-prefix.bin"), prefix);
            await IdleAsync();
            Capture(Path.Combine(resultDirectory, "real-read-canceled-prefix.png"));
            Pass($"Real 4 MiB toolbar read canceled through CancelButton after {received} bytes; current partial has exactly that prefix; previous A5 document preserved; no error dialog.");

            var fullReadWatch = Stopwatch.StartNew();
            ReadNorButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitForHardwareUiIdleAsync();
            fullReadWatch.Stop();
            DocumentTab complete = Current!;
            Check(complete != partial && !complete.IsReading && !complete.IsPartialRead && complete.Document.Length == chip.CapacityBytes &&
                complete.Editor.Length == chip.CapacityBytes && Documents.Contains(partial) && Documents.Contains(previous) &&
                complete.Editor.GetByte(0, true).Item1 == 0xFF && complete.Editor.GetByte(chip.CapacityBytes - 1, true).Item1 == 0xFF,
                "a second production read completes the full real target after cancellation");
            byte[] full = ReadHardwareDocument(complete);
            Check(full.All(value => value == 0xFF) && full.AsSpan(0, prefix.Length).SequenceEqual(prefix) && unexpectedDialogs.Count == 0,
                "full real read is erased FF and exactly matches retained prefix");
            await File.WriteAllBytesAsync(Path.Combine(resultDirectory, "real-read-full.bin"), full);
            await IdleAsync();
            Capture(Path.Combine(resultDirectory, "real-read-complete.png"));
            Pass($"Real retry completed {full.Length} bytes at {chip.ClockHz} Hz in {fullReadWatch.Elapsed.TotalSeconds:F3} s ({full.Length / 1048576.0 / fullReadWatch.Elapsed.TotalSeconds:F2} MiB/s), all FF; prefix matches retained partial; SHA-256 {Convert.ToHexString(SHA256.HashData(full))}.");
            Pass("Read-only entry called only production Identify, read-SREG/editor Read and NOR Read/Cancel actions; no write/erase/unlock/auto action invoked.");
        }
        catch (Exception error) { exitCode = 1; report.AppendLine("FAIL: " + error); }
        finally
        {
            _norReadPreviewObservedForCheck = null;
            _norStatusEditorOpenedForCheck = null;
            _messageBoxOverride = null;
            _chipSelectionOverride = null;
            _catalogTimer.Stop();
            try
            {
                await StopDiscoveryAsync();
                await _programmers.DisposeAsync();
                report.AppendLine("DISCONNECTED: real CH347 disposed.");
            }
            catch (Exception error) { exitCode = 1; report.AppendLine("FAIL: cleanup: " + error); }
            report.AppendLine("Unexpected dialogs: " + unexpectedDialogs.Count);
            foreach (string dialog in unexpectedDialogs) report.AppendLine(dialog);
            await File.WriteAllLinesAsync(Path.Combine(resultDirectory, "application-log.txt"), _logs);
            await File.WriteAllTextAsync(Path.Combine(resultDirectory, "ui-hardware-read-test.txt"), report.ToString());
            foreach (DocumentTab tab in Documents) { tab.Document.Discard(); tab.Dispose(); }
            _closeApproved = true;
            Application.Current.Shutdown(exitCode);
        }
    }

    private async Task WaitForHardwareUiIdleAsync()
    {
        var wait = Stopwatch.StartNew();
        while (_busy && wait.Elapsed < TimeSpan.FromMinutes(4)) await Task.Delay(20);
        if (_busy) { _operation?.Cancel(); throw new TimeoutException("Real WPF action exceeded four minutes."); }
        await IdleAsync();
    }

    private static byte[] ReadHardwareDocument(DocumentTab tab)
    {
        FileStream stream = tab.Document.WorkingStream;
        long position = stream.Position;
        try
        {
            stream.Position = 0;
            byte[] bytes = new byte[checked((int)stream.Length)];
            stream.ReadExactly(bytes);
            return bytes;
        }
        finally { stream.Position = position; }
    }
}
