using System.IO;
using System.Security.Cryptography;
using System.Windows;
using FlashProgrammer.Chips;
using FlashProgrammer.Core.Programmers;
using Microsoft.Win32;

namespace FlashProgrammer.App;

public partial class MainWindow
{
    private string? _nandRawImagePath;

    private void SelectNandRawImage_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || BusList.SelectedItem as string != "SPI NAND") return;
        var dialog = new OpenFileDialog { Filter = "Raw NAND main+OOB|*.bin;*.raw|All files|*.*" };
        if (dialog.ShowDialog(this) != true) return;
        _nandRawImagePath = dialog.FileName;
        NandRawImagePathOutput.Text = Path.GetFileName(dialog.FileName);
        NandRawImagePathOutput.ToolTip = dialog.FileName;
        RefreshNandReadControls();
    }

    private async void NandRawProgram_Click(object sender, RoutedEventArgs e)
        => await NandRawProgramAsync();

    private async Task<bool> NandRawProgramAsync()
    {
        if (!CanStartProgrammerOperation("SPI NAND")) return false;
        if (_nandRawImagePath is not { } path) { Log("操作未执行：请选择 Raw 文件。"); return false; }
        if (_nandMap is not { } map) { Log("操作未执行：请先读取或打开绑定坏块图。"); return false; }
        bool succeeded = false;
        ProgrammerConnection session = _programmers.Current!;
        ChipCatalog catalog = _catalog!;
        ChipEntry chip = (ChipEntry)ChipList.SelectedItem;
        try
        {
            int firstPage = 0;
            int pageCount = checked((int)(chip.CapacityBytes / chip.PageBytes));
            string binding = NandDeviceBinding(session), targetLabel = map.TargetLabel;
            SpiNandProgramProfile profile = SpiNandProgramProfile.FromCatalog(catalog, chip, _spiFrequency.Hertz);
            bool completed = await ExecuteAsync("NAND Raw 擦写校验中…", async token =>
            {
                using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                    65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
                var sizingPlan = SpiNandRawProgramPlan.Create(profile, map, binding, targetLabel,
                    firstPage, pageCount, new string('0', 64), true);
                if (source.Length != sizingPlan.ImageByteLength)
                    throw new InvalidDataException($"Raw 文件长度必须恰为 {sizingPlan.ImageByteLength:N0} 字节。");
                string digest = Convert.ToHexString(await SHA256.HashDataAsync(source, token));
                SpiNandRawProgramPlan plan = SpiNandRawProgramPlan.Create(profile, map, binding, targetLabel,
                    firstPage, pageCount, digest, true);
                string targets = string.Join(Environment.NewLine, plan.DevicePageTargets.Select(target =>
                    $"设备块 {target.DeviceBlock} · 设备页 {target.FirstDevicePage}–{target.FirstDevicePage + target.PageCount - 1}"));
                string prompt = $"芯片：{chip.Model}\n编程器：{binding}\n" +
                    $"设备页：{plan.FirstDevicePage}–{plan.FirstDevicePage + plan.PageCount - 1}（{plan.PageCount:N0} 页）\n" +
                    $"输入：{plan.ImageByteLength:N0} 字节（每页 2048 main + 64 OOB）\nSHA-256：{plan.ImageSha256}\n" +
                    $"固定设备块目标：\n{targets}\n\n逐页 main+OOB，ECC 关闭；仅写良块。\n\n确认擦写并逐页校验？";
                if (ShowOperationMessage(prompt, "确认 NAND Raw 擦写", MessageBoxButton.YesNo,
                        MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
                BusyProgress.IsIndeterminate = false;
                BusyProgress.Maximum = plan.ImageByteLength;
                BusyProgress.Value = 0;
                try
                {
                    var result = await SpiNandRawProgrammer.ProgramAsync(plan, source, 0, binding, targetLabel,
                        RequireActiveDebugger<IProgrammerSpiDebugger>(session.SessionId),
                        CreateNorProgress(plan.ImageByteLength, "NAND Raw 校验", token), token);
                    _ = RequireActiveDebugger<IProgrammerSpiDebugger>(session.SessionId);
                    Log($"NAND Raw 完成：验证 {result.VerifiedBytes:N0} 字节，擦除 {result.ErasedBlocks} 块，编程 {result.ProgrammedPages} 页。");
                    succeeded = true;
                }
                catch (SpiNandRawProgrammingException error)
                {
                    Log($"NAND Raw 未完成：设备页 0x{error.State.OperationDevicePage:X}；已验证 {error.State.VerifiedBytes:N0} 字节，可能更改页数 {error.State.PossiblyChangedPages:N0}；C0={error.Status?.ToString("X2") ?? "—"}。");
                    throw;
                }
                catch (SpiNandRawProgrammingCanceledException error)
                {
                    Log($"NAND Raw 已取消：设备页 0x{error.State.OperationDevicePage:X}；已验证 {error.State.VerifiedBytes:N0} 字节，可能更改页数 {error.State.PossiblyChangedPages:N0}。");
                    throw;
                }
                finally { BusyProgress.IsIndeterminate = true; BusyProgress.Value = 0; }
            });
            return completed && succeeded;
        }
        catch (Exception error)
        {
            Log("NAND Raw 未执行：" + error.Message);
            ShowOperationMessage(error.Message, "NAND Raw 未完成", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        return false;
    }
}
