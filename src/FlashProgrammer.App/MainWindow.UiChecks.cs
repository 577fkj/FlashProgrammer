using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using FlashProgrammer.Core.Documents;

namespace FlashProgrammer.App;

public partial class MainWindow
{
    /// <summary>Opt-in integration check. Uses real controls and files, never loads a hardware DLL.</summary>
    public async Task RunSelfTestAsync(string resultDirectory)
    {
        resultDirectory = Path.GetFullPath(resultDirectory);
        Directory.CreateDirectory(resultDirectory);
        var report = new StringBuilder("FlashProgrammer WPF offline integration check\n");
        Check(!_hardwareEnabled, "UI self-test requires offline startup");
        int exitCode = 0;
        try
        {
            var startup = Stopwatch.StartNew();
            while ((_busy || _catalogLoading) && startup.Elapsed < TimeSpan.FromSeconds(20)) await Task.Delay(10);
            Check(!_busy && _catalog is not null, "catalog startup");
            await CheckCatalogReloadAsync();
            await CheckCancelActionAsync();
            foreach (int mib in new[] { 128, 512 })
            {
                string source = Path.Combine(resultDirectory, $"source-{mib}.bin");
                string saved = Path.Combine(resultDirectory, $"saved-{mib}.bin");
                long size = (long)mib << 20;
                byte[] marker = [0xDE, 0xAD, 0xBE, 0xEF];
                using (var file = new FileStream(source, FileMode.CreateNew, FileAccess.Write))
                {
                    file.SetLength(size);
                    file.Position = (1 << 20) - 2; file.Write(marker);
                }
                var watch = Stopwatch.StartNew();
                Attach(await BufferDocument.OpenAsync(source));
                await IdleAsync();
                var tab = Current!;
                Check(tab.Editor.Length == size, "editor stream length");
                report.AppendLine($"{mib} MiB: copied + opened in {watch.ElapsedMilliseconds} ms; managed {GC.GetTotalMemory(false) >> 20} MiB");
                AddressInput.Text = $"0x{size - 1:X}";
                Goto_Click(this, new RoutedEventArgs());
                await IdleAsync();
                Check(tab.Editor.SelectionStart == size - 1, "goto last byte");
                tab.Editor.ModifyByte(0x5A, size - 1, 1);
                Check(tab.Editor.IsModified, "editor edit cache");
                tab.Editor.Undo();
                Check(tab.Editor.GetByte(size - 1, true).Item1 == 0, "undo");
                tab.Editor.Redo();
                Check(tab.Editor.GetByte(size - 1, true).Item1 == 0x5A, "redo");
                tab.MarkDirty();
                tab.Commit();
                await tab.Document.SaveAsync(saved);
                tab.RefreshTitle();
                using (var original = File.OpenRead(source))
                {
                    original.Position = size - 1;
                    Check(original.ReadByte() == 0, "source retained");
                }
                using (var output = File.OpenRead(saved))
                {
                    output.Position = size - 1;
                    Check(output.ReadByte() == 0x5A && output.Length == size, "edited save");
                }
                Check(await FileSearch.FindAsync(tab.Document.WorkPath, marker) == (1 << 20) - 2, "cross-block find");
                report.AppendLine($"{mib} MiB: goto/edit/undo/redo/commit/atomic save/cross-block search PASS; total {watch.ElapsedMilliseconds} ms");
            }
            Check(Documents.Count == 2, "multiple documents");
            EditorTabs.SelectedIndex = 0; await IdleAsync();
            Check(Current!.Editor.GetByte(Current.Document.Length - 1, true).Item1 == 0x5A, "switch document retains stream");
            EditorTabs.SelectedIndex = 1;
            ReadOnlyCheck.IsChecked = true;
            Check(Documents.All(t => t.Editor.ReadOnlyMode), "read-only applies to documents");
            ReadOnlyCheck.IsChecked = false;
            AddressInput.Text = "0x0";
            Goto_Click(this, new RoutedEventArgs());
            PatternInput.Text = "DE AD BE EF";
            Check(_catalog!.SelectableChips.All(chip => MatchesChipQuery(chip, chip.Model)) &&
                !_catalog.SelectableChips.Any(chip => MatchesChipQuery(chip, "__no_match__")), "chip search filter matches every original and imported model and rejects absent terms");
            FindPanel_Click(this, new RoutedEventArgs());
            Check(EditOverlay.Visibility == Visibility.Visible && FindPanel.Visibility == Visibility.Visible, "Ctrl+F panel layout");
            ReplacePanel_Click(this, new RoutedEventArgs());
            Check(ReplacePanel.Visibility == Visibility.Visible && ReplacePatternInput.Text == PatternInput.Text, "Ctrl+H panel layout");
            GotoPanel_Click(this, new RoutedEventArgs());
            Check(GotoPanel.Visibility == Visibility.Visible, "Ctrl+G panel layout");
            DismissEditOverlay_Click(this, new RoutedEventArgs());
            Current!.Editor.SetPosition((1 << 20) - 2, 4);
            await IdleAsync();
            LightThemeItem.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.MenuItem.ClickEvent)); await IdleAsync();
            Capture(Path.Combine(resultDirectory, "editor-light.png"));
            DarkThemeItem.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.MenuItem.ClickEvent)); await IdleAsync();
            Check(_dark && Documents.All(t => t.Editor.Background is SolidColorBrush brush && brush.Color.R == 0x20),
                "dark theme reaches every editor");
            Capture(Path.Combine(resultDirectory, "editor-dark.png"));
            await CheckPresentationAsync(resultDirectory);
            report.AppendLine("PASS: multi-document switch, light/dark real WPF rendering, read-only mode.");
            report.AppendLine("PASS: draggable chip/editor and editor/log dividers preserve resized dimensions. Fixed application-directory chips.json automatically reloads on the background timer; unchanged catalogs are not reparsed and reload waits for active operations. Catalog tab and device refresh control are absent; device buttons are 38 points high. Icon fonts are scoped to glyphs; Chinese context-menu text uses the UI font. Manual stop is a cancelled result, restores controls and opens no error dialog.");

            string hexPath = Path.Combine(resultDirectory, "source.hex");
            byte[] hexBytes = Enumerable.Range(0, 64).Select(i => (byte)i).ToArray();
            await using (var source = new MemoryStream(hexBytes))
            await using (var destination = new FileStream(hexPath, FileMode.CreateNew, FileAccess.Write))
                await IntelHexFile.ExportAsync(source, destination, 0x0800FFF0);
            Attach(await Task.Run(() => BufferDocument.OpenAsync(hexPath)));
            await IdleAsync();
            var hexTab = Current!;
            Check(hexTab.Document.BaseAddress == 0x0800FFF0 && hexTab.Editor.Length == 64, "HEX input mapping / editor length");
            AddressInput.Text = "0x3F";
            Goto_Click(this, new RoutedEventArgs());
            Check(hexTab.Editor.SelectionStart == 63 && StatusText.Text.Contains("0801002F"), "HEX absolute address / relative goto");
            hexTab.Editor.ModifyByte(0xA5, 63, 1);
            hexTab.Editor.Undo();
            Check(hexTab.Editor.GetByte(63, true).Item1 == 63, "HEX undo");
            hexTab.Editor.Redo();
            Check(hexTab.Editor.GetByte(63, true).Item1 == 0xA5, "HEX redo");
            hexTab.MarkDirty();
            Goto_Click(this, new RoutedEventArgs());
            Check(hexTab.Editor.SelectionStart == 63, "HEX caret immediately before save");
            Check(await SaveDocumentAsync(hexTab, false), "normal HEX save action");
            Check(!hexTab.Document.IsDirty, "HEX save clears dirty flag");
            Check(hexTab.Editor.SelectionStart == 63 && StatusText.Text.Contains("0801002F"),
                "HEX save retains caret and absolute status");
            using (var reopened = await BufferDocument.OpenAsync(hexPath))
            {
                reopened.WorkingStream.Position = 63;
                Check(reopened.BaseAddress == 0x0800FFF0 && reopened.WorkingStream.ReadByte() == 0xA5,
                    "HEX save preserved base / committed cached byte / checksums");
            }
            Check(Documents.Count == 3 && hexTab.PathLabel.Contains("0800FFF0"), "HEX tab metadata");
            ShowPosition();
            await IdleAsync();
            Capture(Path.Combine(resultDirectory, "intel-hex-dark.png"));
            await CheckDocumentTabsAsync(hexPath, resultDirectory);
            report.AppendLine("PASS: file menu document actions, BIN/HEX tab close buttons in both themes, inactive-tab targeting, busy guard and unsaved-change cancellation/discard. Transparent dividers retain focus and mouse capture through layout; log and HEX editor heights follow every drag step in both directions, preserving the HEX selection.");
            report.AppendLine("PASS: log divider stays at both pane limits during continued dragging and after release. Editor, log, device controls and status remain inside the normal and minimum-height window.");
            await CheckNorReportAsync(resultDirectory);
            await RunCapabilityChecksAsync(resultDirectory);
            report.AppendLine("PASS: Programmer chip information, toolbar and file/edit menus are hidden in SPI/I2C/GPIO/JTAG and restored when returning. Device controls remain visible; programmer keyboard shortcuts are mode-guarded.");
            report.AppendLine("PASS: chip search displays 厂商、型号、ID、类型、电压 (V)、容量 (字节)、页 (字节); original and imported models select their type and parameters, and catalog reload retains the imported selection. Rendered 3.3/1.89 V values retain precision. Background device refresh removes/repopulates devices without chip access and preserves edited geometry. A single connection button changes action, icon and accessible name for connect/disconnect/cleanup-retry states; manual release is not undone by automatic discovery. Read cancellation retains the completed prefix without an error dialog.");
            report.AppendLine("PASS: bounded NOR diagnostics (256 retained details, exact total and omitted count), create-new test artifacts; production match/mismatch, whole-chip blank-check and failed-prefix reports preserve session/catalog/reference metadata.");
            report.AppendLine("PASS: completed NOR blank checks show one OK dialog: 芯片为空 or 芯片不为空. Failed and cancelled scans retain their distinct outcomes.");
            report.AppendLine("PASS: chip operation buttons use address zero without range prompts. All memory operations use the full selected capacity; write and verify require an exact-size image before transfers. Three-chunk match/mismatch, frozen editor-cache SHA-256, nonzero HEX base ignored as chip offset, later unsaved edits and source preserved. Blank checking scans the complete chip and counts all non-FF bytes; invalid capacities and declined confirmation perform zero transfers. Real cancel button and backend failure retain correct outcomes and restore controls/progress. Dedicated Read13 whole-chip verification and whole-chip blank checking cross 16 MiB.");
            report.AppendLine("PASS: offline hardware guards; fake ID API and bounded BIN-only NOR read action; valid partial output retained on failed read; low-clock rejection and 1.89 V display precision; dedicated Read13 file output above 16 MiB; NOR protocol/export gates; fake SPI/I2C/GPIO and EEPROM programming; ordinary programmer controls remain clickable and handlers enforce device/profile/input validation; JTAG-only, unknown and disconnected capability UI; pending-cleanup release/retry; minimum-size rendering.");
            report.AppendLine("PASS: NAND main-area fresh-ID/ECC/cancel read paths; bound 1024-block factory-map capture/save/load, target mismatch rejection, whole-chip request sizing and declined-plan no-WREN checks.");
            report.AppendLine("PASS: EEPROM full-range reads without an input document; manual pins, exact cross-page/256-byte chunks, standalone verification/blank checking and FF clear. Failures restore the preceding document; cancellation retains received bytes in a read-only partial document; document reads do not scan/probe/write.");
            report.AppendLine("PASS: NOR/EEPROM/NAND read-only live HEX previews contain only completed bytes before the next transfer. Success retains the new document; failure removes the preview and restores the preceding document; cancellation retains the received prefix as the current read-only document.");
            report.AppendLine("PASS: NOR whole-chip auto erase/program/verify, profile-defined protection/readback preserving unrelated bits; exact W25/GD bit names, independent 0/1 radio pairs, disabled RO/OTP and read-before-write, declined-plan zero transactions, whole-chip programming/erase and ID candidate selection. Short and oversized images are rejected before transfers.");
            report.AppendLine("PASS: six checkable write-flow options; default write/verify, full unlock/erase/blank/write/verify order, optional stages, one confirmation before erase/write, zero bus calls on decline, blank failure/cancel stops later stages, read-only gating and direct read/blank/unlock without confirmation. Log is selectable plain text.");
            report.AppendLine("PASS: JTAG clock0..5, TAP/reset/chain IDCODE+BYPASS, exact non-byte IR/DR and end state; SPI fill/polarity/microsecond delays/stats; I2C width/endian/STOP-START/ACK-NACK; GPIO pin metadata/raw eight-byte interrupt events/drop counts and cancellation/page-leave disposal.");
            report.AppendLine("PASS: SPI EEPROM read checks, exact 4093-byte streaming preview, page-boundary programming, independent verify/FF clear/blank, persistent BP preserving WPEN and declined-confirmation zero transfers. Microwire wiring/pin/x16 alignment gates, per-word big-endian live preview, failed read restoration and canceled read-prefix retention.");
            report.AppendLine("PASS: NAND raw A0 display and BP-only protection preserving TB, all twenty LUT slots, unrelated-input isolation, 2112-byte page+OOB live preview and raw ECC restoration, complete bound logical-map sizing, B0 restoration, and missing-map/declined-plan no-WREN checks.");
            Check(!Process.GetCurrentProcess().Modules.Cast<ProcessModule>().Any(m =>
                m.ModuleName?.StartsWith("CH347DLL", StringComparison.OrdinalIgnoreCase) == true ||
                m.ModuleName?.StartsWith("CH341DLL", StringComparison.OrdinalIgnoreCase) == true ||
                StringComparer.OrdinalIgnoreCase.Equals(m.ModuleName, "CH341DLLA64.DLL")), "no vendor DLL loaded");
            report.AppendLine("PASS: Intel HEX nonzero base, 64 KiB boundary, relative goto / absolute status, real HEX control edit/undo/redo and normal save/reopen. No vendor DLL loaded; no hardware calls made.");
        }
        catch (Exception ex)
        {
            exitCode = 1;
            report.AppendLine("FAIL: " + ex);
        }
        finally
        {
            try
            {
                _catalogTimer.Stop();
                await StopDiscoveryAsync();
                await _programmers.DisposeAsync();
            }
            catch (Exception ex)
            {
                exitCode = 1;
                report.AppendLine("FAIL: cleanup: " + ex);
            }
            await File.WriteAllTextAsync(Path.Combine(resultDirectory, "ui-self-test.txt"), report.ToString());
            foreach (var tab in Documents) { tab.Document.Discard(); tab.Dispose(); }
            _closeApproved = true;
            Application.Current.Shutdown(exitCode);
        }
    }

    private Task IdleAsync() => Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle).Task;

    private void Capture(string path) => CaptureElement(this, path);

    private static void CaptureElement(FrameworkElement element, string path)
    {
        element.UpdateLayout();
        var bitmap = new RenderTargetBitmap((int)element.ActualWidth, (int)element.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        var visual = new DrawingVisual();
        using (DrawingContext drawing = visual.RenderOpen())
            drawing.DrawRectangle(new VisualBrush(element), null, new Rect(0, 0, element.ActualWidth, element.ActualHeight));
        bitmap.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }

    private static void Check(bool condition, string name)
    {
        if (!condition) throw new InvalidOperationException("UI check failed: " + name);
    }
}
