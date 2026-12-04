using System.Windows;
using FlashProgrammer.Chips;
using FlashProgrammer.Core.Programmers;

namespace FlashProgrammer.App;

public partial class MainWindow
{
    private async void NandLogicalAction_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string action }) return;
        await NandLogicalActionAsync(action);
    }

    private async Task<bool> NandLogicalActionAsync(string action)
    {
        if (!CanStartProgrammerOperation("SPI NAND", requireDocument: action == "Program")) return false;
        bool succeeded = false;
        ProgrammerConnection session = _programmers.Current!;
        ChipEntry chip = (ChipEntry)ChipList.SelectedItem;
        bool completed = await ExecuteAsync("NAND 固定逻辑操作中…", async token =>
        {
            SpiNandLogicalReadPlan mapping = CreateNandLogicalPlan();
            if (action == "Program") RequireWholeChipDocument(mapping.Length);
            string binding = NandDeviceBinding(session), label = _nandMap!.TargetLabel;
            string ranges = string.Join(Environment.NewLine, mapping.Segments.Select(segment =>
                $"逻辑 0x{segment.LogicalAddress:X8} → 设备主区 0x{segment.DeviceAddress:X8}–0x{segment.DeviceAddress + segment.Length - 1:X8}"));
            NandDiagnosticOutput.Text = ranges;
            FrozenNorReference? frozen = null;
            try
            {
                if (action == "Program") frozen = await FreezeNorReferenceAsync(RequireWritableDocument(), 0, mapping.Length, token);
                if (ShowOperationMessage($"芯片：{chip.Model}\n编程器：{binding}\n" +
                        $"逻辑范围：0x{mapping.Address:X8}–0x{mapping.Address + mapping.Length - 1:X8}（{mapping.Length:N0} 字节）\n" +
                        $"镜像 SHA-256：{frozen?.Sha256 ?? "—"}\n固定目标范围：\n{ranges}\n\n确认{(action == "Program" ? "擦除、写入并校验" : "擦除并查空")}？",
                        "确认 NAND 固定逻辑计划", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
                var spi = RequireActiveDebugger<IProgrammerSpiDebugger>(session.SessionId);
                BusyProgress.IsIndeterminate = false; BusyProgress.Maximum = mapping.Length; BusyProgress.Value = 0;
                SpiNandOperationResult result = frozen is not null
                    ? await SpiNandLogicalProgrammer.ProgramAsync(SpiNandLogicalOperationPlan.CreateProgram(mapping.Profile, _nandMap!, binding,
                        label, mapping.Address, mapping.Length, frozen.Sha256, true), frozen.Stream, 0, binding, label, spi,
                        CreateNorProgress(mapping.Length, "NAND 固定逻辑擦写", token), token)
                    : await SpiNandLogicalProgrammer.EraseAsync(SpiNandLogicalOperationPlan.CreateErase(mapping.Profile, _nandMap!, binding,
                        label, mapping.Address, mapping.Length, true), binding, label, spi,
                        CreateNorProgress(mapping.Length, "NAND 固定逻辑擦除", token), token);
                _ = RequireActiveDebugger<IProgrammerSpiDebugger>(session.SessionId);
                Log($"NAND 固定逻辑完成：验证 {result.VerifiedBytes:N0} 字节，擦除 {result.ErasedBlocks} 块，编程 {result.ProgrammedPages} 页。");
                succeeded = true;
            }
            catch (SpiNandLogicalProgrammingException error) { LogNandLogicalChanges(error.State); throw; }
            catch (SpiNandLogicalProgrammingCanceledException error) { LogNandLogicalChanges(error.State); throw; }
            finally { frozen?.Dispose(); BusyProgress.IsIndeterminate = true; BusyProgress.Value = 0; }
        });
        return completed && succeeded;
    }

    private void LogNandLogicalChanges(SpiNandLogicalModificationState state)
    {
        Log($"NAND 已验证逻辑前缀 {state.VerifiedBytes:N0} 字节；停止于逻辑 0x{state.OperationLogicalAddress:X8}。");
        foreach (SpiNandPhysicalRange range in state.PossiblyChangedRanges)
            Log($"NAND 可能已改变的设备主区：0x{range.Address:X8}–0x{range.Address + range.Length - 1:X8}。");
    }
}
