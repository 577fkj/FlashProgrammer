using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using FlashProgrammer.Core.Documents;
using FlashProgrammer.Core.Programmers;

namespace FlashProgrammer.App;

public partial class MainWindow
{
    private async Task RunNorCompareChecksAsync(UiCheckBackend backend, string resultDirectory)
    {
        const int address = 0, offset = 0, length = 2 * NorReadPlan.ChunkBytes + 17;
        const uint hexBase = 0x0800FFF0;
        byte[] reference = Enumerable.Range(0, length).Select(i => (byte)i).ToArray();
        string sourcePath = Path.Combine(resultDirectory, "nor-check-reference-fake.hex");
        await using (var source = new MemoryStream(reference))
        await using (var destination = new FileStream(sourcePath, FileMode.CreateNew, FileAccess.Write))
            await IntelHexFile.ExportAsync(source, destination, hexBase);
        byte[] sourceHash = SHA256.HashData(await File.ReadAllBytesAsync(sourcePath));
        DocumentTab? previous = Current;
        int documentCount = Documents.Count;
        Attach(await BufferDocument.OpenAsync(sourcePath));
        DocumentTab tab = Current!;
        string originalCapacityText = ChipCapacityInput.Text;
        ChipCapacityInput.Text = length.ToString(System.Globalization.CultureInfo.InvariantCulture);

        byte Expected(uint at) => at == address + 7 ? (byte)0xA5 : (byte)at;
        void CheckReads(int count)
        {
            var expected = Enumerable.Range(0, count).Select(i => (NorReadCommand.Read03,
                (uint)(address + i * NorReadPlan.ChunkBytes), Math.Min(NorReadPlan.ChunkBytes, length - i * NorReadPlan.ChunkBytes)));
            Check(backend.MemoryReads.SequenceEqual(expected), "production check reads exact ordered bounded chunks");
        }
        Task<List<(string Caption, string Text, MessageBoxImage Image)>> RunAsync(bool verify, string? resultCaption)
        {
            backend.MemoryReads.Clear();
            var responses = new List<(string Caption, MessageBoxResult Response)>();
            if (resultCaption is not null) responses.Add((resultCaption, MessageBoxResult.OK));
            return DriveNorCheckAsync(verify, responses.ToArray());
        }
        async Task NoReadAsync(bool verify, params (string Caption, MessageBoxResult Response)[] responses)
        {
            int before = backend.MemoryReadCount;
            string? previousReport = _lastNorReport;
            await DriveNorCheckAsync(verify, responses);
            Check(backend.MemoryReadCount == before && _lastNorReport == previousReport,
                "declined, canceled or invalid production check performs zero transfers and retains the previous report");
        }
        void CheckReport(List<(string Caption, string Text, MessageBoxImage Image)> messages, string expected, MessageBoxImage image)
        {
            Check(messages.Count == (expected is "芯片为空" or "芯片不为空" ? 1 : 0) &&
                messages.All(message => message.Text == expected && message.Image == image) &&
                StatusText.Text == expected && _logs.Any(line => line.EndsWith(expected, StringComparison.Ordinal)),
                "production result dialog, status and log use the expected text");
        }

        void CheckSavedReport(params string[] values)
        {
            Check(_lastNorReport is { } report &&
                values.All(value => report.Contains(value, StringComparison.Ordinal)),
                "production report preserves outcome, compared scope and operation metadata");
        }

        try
        {
            await StopDiscoveryAsync();
            tab.Editor.ModifyByte(0x5A, offset + 7, 1);
            tab.MarkDirty();
            reference[offset + 7] = 0x5A;
            string frozenHash = Convert.ToHexString(SHA256.HashData(reference.AsSpan(offset, length)));
            backend.ReadByte = at => at == address + 7 ? (byte)0x5A : (byte)at;
            backend.BeforeMemoryReadAsync = async (at, _) =>
            {
                if (at != address) return;
                await Dispatcher.InvokeAsync(() =>
                {
                    using var committed = new FileStream(tab.Document.WorkPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    Check(Convert.ToHexString(SHA256.HashData(committed)) == frozenHash,
                        "verification commits editor-cache changes before bus access");
                    tab.Editor.ModifyByte(0xA5, offset + 7, 1);
                    tab.MarkDirty();
                });
            };
            var match = await RunAsync(true, null);
            backend.BeforeMemoryReadAsync = null;
            Check(match.Count == 0, "verification runs without range, confirmation or result dialogs");
            CheckReads(3);
            CheckReport(match, $"校验通过：{length:N0} 字节。", MessageBoxImage.Information);
            CheckSavedReport("Outcome: match", $"Checked: {length:N0}/{length:N0} bytes (complete)",
                "Differences observed: 0", frozenHash, $"Reference: offset 0x{offset:X}",
                "catalog SHA-256: " + _catalog!.Sha256, "session: " + _programmers.Current!.SessionId);
            SaveNorReport(Path.Combine(resultDirectory, "nor-verify-match-report-fake.txt"));
            Check(tab.Document.IsDirty && tab.Editor.GetByte(offset + 7, true).Item1 == 0xA5,
                "real verify handler uses its frozen reference and preserves later unsaved edits");
            await IdleAsync();
            Capture(Path.Combine(resultDirectory, "nor-verify-match-result-fake.png"));

            backend.ReadByte = at => (byte)(Expected(at) ^
                (at == address + 7 || at == address + NorReadPlan.ChunkBytes - 1 || at == address + 2 * NorReadPlan.ChunkBytes + 2 ? 1 : 0));
            var mismatch = await RunAsync(true, null);
            Check(mismatch.Count == 0, "mismatching verification reports its result without a dialog");
            CheckReads(3);
            CheckReport(mismatch, $"校验失败：差异字节总数 {3:N0}。首处芯片地址 0x{address + 7:X8}，文档偏移 0x{offset + 7:X}；期望 A5，实际 A4。", MessageBoxImage.Warning);
            CheckSavedReport("Outcome: mismatch", "Differences observed: 3",
                $"Difference 0x{address + 7:X8}: expected 0xA5, actual 0xA4",
                $"0x{address + 7:X8} -> 0x{offset + 7:X}");
            SaveNorReport(Path.Combine(resultDirectory, "nor-verify-mismatch-report-fake.txt"));
            await IdleAsync();
            Capture(Path.Combine(resultDirectory, "nor-verify-mismatch-result-fake.png"));

            ChipCapacityInput.Text = length.ToString(System.Globalization.CultureInfo.InvariantCulture);
            backend.ReadByte = _ => 0xFF;
            var erased = await RunAsync(false, "查空结果");
            CheckReads(3);
            CheckReport(erased, "芯片为空", MessageBoxImage.Information);
            CheckSavedReport("Outcome: blank", $"Checked: {length:N0}/{length:N0} bytes (complete)", "Differences observed: 0");

            backend.ReadByte = at => at == address + 7 || at == address + NorReadPlan.ChunkBytes ||
                at == address + 2 * NorReadPlan.ChunkBytes + 1 ? (byte)0 : (byte)0xFF;
            var nonblank = await RunAsync(false, "查空结果");
            CheckReads(3);
            CheckReport(nonblank, "芯片不为空", MessageBoxImage.Warning);
            await IdleAsync();
            Capture(Path.Combine(resultDirectory, "nor-blank-full-result-fake.png"));
            CheckSavedReport("Outcome: nonblank", $"Checked: {length:N0}/{length:N0} bytes (complete)", "Differences observed: 3");
            SaveNorReport(Path.Combine(resultDirectory, "nor-blank-full-report-fake.txt"));

            backend.ReadByte = _ => 0;
            var capped = await RunAsync(false, "查空结果");
            CheckReport(capped, "芯片不为空", MessageBoxImage.Warning);
            CheckReads(3);
            CheckSavedReport("Outcome: nonblank", $"Differences observed: {length:N0}",
                $"Omitted {length - NorRangeCheckResult.DetailLimit:N0}", "日志省略后续差异");
            Check(_lastNorReport!.Split("Difference 0x", StringSplitOptions.None).Length - 1 == NorRangeCheckResult.DetailLimit,
                "production full-scan report retains at most 256 details without losing the total");
            SaveNorReport(Path.Combine(resultDirectory, "nor-blank-capped-report-fake.txt"));

            string capacityText = ChipCapacityInput.Text;
            foreach (string invalidCapacity in new[] { "0", "invalid", (length - 1).ToString(System.Globalization.CultureInfo.InvariantCulture) })
            {
                ChipCapacityInput.Text = invalidCapacity;
                await NoReadAsync(true);
                Check(StatusText.Text.StartsWith("校验计划未执行：", StringComparison.Ordinal),
                    "invalid capacity or a file larger than the chip is rejected before transfers");
            }
            ChipCapacityInput.Text = length.ToString(System.Globalization.CultureInfo.InvariantCulture);
            backend.ReadByte = Expected;
            await RunAsync(true, null);
            CheckReads(3);
            CheckSavedReport("Outcome: match", $"Checked: {length:N0}/{length:N0} bytes (complete)");
            ChipCapacityInput.Text = capacityText;
            foreach (string invalidCapacity in new[] { "0", "invalid", "0x1000001" })
            {
                ChipCapacityInput.Text = invalidCapacity;
                await NoReadAsync(false, ("检查查空计划", MessageBoxResult.OK));
            }
            ChipCapacityInput.Text = capacityText;

            foreach (bool verify in new[] { true, false })
            {
                backend.ReadByte = verify ? Expected : _ => 0xFF;
                backend.FailReadAddress = address + NorReadPlan.ChunkBytes;
                var failure = await RunAsync(verify, "操作未完成");
                CheckReads(2);
                Check(failure[^1].Text.Contains($"prefix {NorReadPlan.ChunkBytes:N0} of {length:N0} bytes", StringComparison.Ordinal) &&
                    failure[^1].Text.Contains($"last successfully compared address: 0x{address + NorReadPlan.ChunkBytes - 1:X8}", StringComparison.Ordinal) &&
                    failure[^1].Text.Contains("Cause: Fake NOR transfer failed.", StringComparison.Ordinal) &&
                    failure[^1].Image == MessageBoxImage.Error && StatusText.Text == "失败：" + failure[^1].Text &&
                    failure.All(m => m.Caption is not ("NOR 校验结果" or "查空结果")),
                    "backend failure retains the successfully compared prefix, last address and original cause without a success result");
                CheckSavedReport("Outcome: failed", $"Checked: {NorReadPlan.ChunkBytes:N0}/{length:N0} bytes (incomplete)",
                    "Differences observed: 0", "Difference count applies only to the checked prefix.",
                    $"Last successfully compared address: 0x{address + NorReadPlan.ChunkBytes - 1:X8}", "Cause: Fake NOR transfer failed.");
                SaveNorReport(Path.Combine(resultDirectory, verify ? "nor-verify-failed-report-fake.txt" : "nor-blank-failed-report-fake.txt"));
                backend.FailReadAddress = null;

                bool cancelClicked = false;
                backend.BeforeMemoryReadAsync = async (at, token) =>
                {
                    if (at != address + NorReadPlan.ChunkBytes) return;
                    await Dispatcher.InvokeAsync(() =>
                    {
                        Check(CancelButton.IsEnabled, "real cancel control is enabled during a production check");
                        cancelClicked = true;
                        CancelButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    });
                    await Task.Delay(Timeout.Infinite, token).ConfigureAwait(false);
                };
                var canceled = await RunAsync(verify, null);
                CheckReads(2);
                Check(cancelClicked && StatusText.Text == "已取消。" &&
                    _lastNorReport is null &&
                    canceled.All(m => m.Caption is not ("NOR 校验结果" or "查空结果" or "操作未完成")),
                    "real cancel button stops the delayed second chunk without success or error dialogs");
                backend.BeforeMemoryReadAsync = null;
            }

            byte[] finalSourceHash = SHA256.HashData(await File.ReadAllBytesAsync(sourcePath));
            Check(Documents.Count == documentCount + 1 && Current == tab && tab.Document.IsDirty &&
                tab.Document.SavedPath == sourcePath && tab.Document.BaseAddress == hexBase &&
                tab.Editor.GetByte(offset + 7, true).Item1 == 0xA5 &&
                sourceHash.SequenceEqual(finalSourceHash),
                "all production checks preserve the dirty document, later edit, HEX base and original source file");
        }
        finally
        {
            ChipCapacityInput.Text = originalCapacityText;
            backend.ReadByte = null;
            backend.BeforeMemoryReadAsync = null;
            backend.FailReadAddress = null;
            Documents.Remove(tab);
            EditorTabs.SelectedItem = previous;
            tab.Document.Discard();
            tab.Dispose();
        }
    }

    // Real buttons must not open address prompts; native MessageBox responses are queued per test window.
    private async Task<List<(string Caption, string Text, MessageBoxImage Image)>> DriveNorCheckAsync(
        bool verify, (string Caption, MessageBoxResult Response)[] responses)
    {
        Check(_messageBoxOverride is null && !_busy, "NOR UI driver starts without an active operation or dialog override");
        Button button = verify ? VerifyNorButton : BlankCheckNorButton;
        Check(button.IsEnabled, "production NOR check button is enabled");
        string title = verify ? "校验 NOR" : "查空 NOR";
        var expectedMessages = new Queue<(string Caption, MessageBoxResult Response)>(responses);
        var messages = new List<(string Caption, string Text, MessageBoxImage Image)>();
        Exception? failure = null;
        var watch = Stopwatch.StartNew();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
        MessageBoxResult SafeResponse(MessageBoxButton buttons) => buttons switch
        {
            MessageBoxButton.YesNo => MessageBoxResult.No,
            MessageBoxButton.YesNoCancel => MessageBoxResult.Cancel,
            _ => MessageBoxResult.OK
        };
        _messageBoxOverride = (text, caption, buttons, image) =>
        {
            messages.Add((caption, text, image));
            if (failure is not null) return SafeResponse(buttons);
            try
            {
                Check(expectedMessages.TryDequeue(out var expected) && expected.Caption == caption,
                    $"expected queued NOR dialog, got {caption}: {text}");
                Check(buttons == MessageBoxButton.OK, "read-only check dialogs have only an OK button");
                return expected.Response;
            }
            catch (Exception ex)
            {
                failure = ex;
                _operation?.Cancel();
                return SafeResponse(buttons);
            }
        };
        timer.Tick += (_, _) =>
        {
            if (watch.Elapsed > TimeSpan.FromSeconds(10))
            {
                failure ??= new TimeoutException($"NOR {title} UI check timed out; dialogs remaining {expectedMessages.Count}.");
                _operation?.Cancel();
            }
            foreach (Window prompt in OwnedWindows.Cast<Window>().Where(w => w.IsVisible).ToArray())
            {
                failure ??= new InvalidOperationException("NOR operation unexpectedly requested input: " + prompt.Title);
                _operation?.Cancel();
                prompt.DialogResult = false;
            }
        };
        try
        {
            timer.Start();
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            while (_busy || OwnedWindows.Cast<Window>().Any(w => w.IsVisible) ||
                (failure is null && expectedMessages.Count != 0))
                await Task.Delay(20);
            await IdleAsync();
            if (failure is not null) throw new InvalidOperationException("NOR UI driver failed.", failure);
            Check(expectedMessages.Count == 0 && !_busy && _operation is null &&
                !BusyProgress.IsIndeterminate && BusyProgress.Value == 0 && BusyProgress.Visibility == Visibility.Visible &&
                !CancelButton.IsEnabled && MainMenu.IsEnabled && DeviceBar.IsEnabled && WorkArea.IsEnabled,
                "production NOR handler consumes all real prompts/dialogs and restores controls and progress");
            return messages;
        }
        finally
        {
            timer.Stop();
            _messageBoxOverride = null;
        }
    }
}
