using System.Windows;
using FlashProgrammer.Chips;
using FlashProgrammer.Core.Programmers;

namespace FlashProgrammer.App;

public partial class MainWindow
{
    private (Guid Session, string ChipKey, string CatalogHash, SpiNandProtectionState State)? _nandProtection;

    private bool HasDisplayedNandProtection(Guid session, SpiNandReadProfile profile)
        => _nandProtection is { } shown && shown.Session == session && shown.ChipKey == profile.ChipKey &&
           shown.CatalogHash == profile.CatalogSha256;

    private SpiNandLogicalReadPlan CreateNandLogicalPlan()
    {
        if (_catalog is not { } catalog || ChipList.SelectedItem is not ChipEntry chip || _programmers.Current is not { } session || _nandMap is null)
            throw new InvalidOperationException("需要已连接目标及完整绑定坏块图。");
        SpiNandProgramProfile profile = SpiNandProgramProfile.FromCatalog(catalog, chip, _spiFrequency.Hertz);
        return SpiNandLogicalReadPlan.Create(profile, _nandMap,
            NandDeviceBinding(session), _nandMap.TargetLabel,
            0, _nandMap.Markers.Count(marker => !marker.IsBad) * profile.BlockBytes);
    }

    private void RefreshNandDiagnostics()
    {
        NandReadProtectionButton.IsEnabled = NandProtectButton.IsEnabled = NandUnprotectButton.IsEnabled =
            NandReadLutButton.IsEnabled = false;
        if (_busy || !_hardwareEnabled || BusList.SelectedItem as string != "SPI NAND" ||
            GetActiveDebugger<IProgrammerSpiDebugger>() is not { CanDebugSpi: true } ||
            _programmers.Current is not { Device.CapabilitiesKnown: true } session || !session.Device.Functions.HasFlag(ProgrammerFunctions.Spi) ||
            _catalog is not { } catalog || ChipList.SelectedItem is not ChipEntry chip || SelectedChipCapacityDiffers(chip)) return;
        SpiNandReadProfile profile;
        try { profile = SpiNandReadProfile.FromCatalog(catalog, chip, _spiFrequency.Hertz); }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or InvalidOperationException) { return; }
        NandReadProtectionButton.IsEnabled = NandReadLutButton.IsEnabled = true;
        if (!HasDisplayedNandProtection(session.SessionId, profile)) NandProtectionOutput.Text = "";
        try
        {
            _ = SpiNandProgramProfile.FromCatalog(catalog, chip, _spiFrequency.Hertz);
            NandProtectButton.IsEnabled = NandUnprotectButton.IsEnabled =
                HasDisplayedNandProtection(session.SessionId, profile) && _nandProtection!.Value.State.CanChange;

        }
        catch (Exception error) when (error is ArgumentException or FormatException or OverflowException or InvalidOperationException or NotSupportedException) { }
    }

    private async void NandDiagnostic_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string action } || !CanStartProgrammerOperation("SPI NAND")) return;
        if (action is "ProtectionAll" or "ProtectionNone" && ReadOnlyCheck.IsChecked == true) return;
        ProgrammerConnection session = _programmers.Current!;
        ChipCatalog catalog = _catalog!;
        ChipEntry chip = (ChipEntry)ChipList.SelectedItem;
        try
        {
            if (SelectedChipCapacityDiffers(chip)) throw new InvalidOperationException("芯片容量与当前配置不一致。");
            SpiNandReadProfile profile = SpiNandReadProfile.FromCatalog(catalog, chip, _spiFrequency.Hertz);
            int first = 0;
            int count = checked((int)(profile.CapacityBytes / profile.PageBytes));
            SpiNandReadOptions options = NandReadOptions();
            SpiNandLogicalReadPlan? logical = action == "Logical" ? CreateNandLogicalPlan() : null;
            if (logical is not null)
            {
                NandDiagnosticOutput.Text = $"良块容量 {logical.CapacityBytes:N0} B\n" + string.Join(Environment.NewLine,
                    logical.Segments.Select(segment => $"0x{segment.LogicalAddress:X} → 0x{segment.DeviceAddress:X} +0x{segment.Length:X}"));
            }
            await ExecuteAsync("NAND 操作中…", async token =>
            {
                var spi = RequireActiveDebugger<IProgrammerSpiDebugger>(session.SessionId);
                switch (action)
                {
                    case "ProtectionRead":
                        await ReadNandStatusAsync(session.SessionId, profile, spi, token);
                        Log("NAND SREG：" + NandProtectionOutput.Text);
                        break;
                    case "ProtectionAll":
                    case "ProtectionNone":
                        if (!HasDisplayedNandProtection(session.SessionId, profile)) throw new InvalidOperationException("请先读取当前 A0。");
                        byte expected = _nandProtection!.Value.State.Protection;
                        _nandProtection = null;
                        SpiNandProtectionState after = await SpiNandProtection.SetAsync(SpiNandProgramProfile.FromCatalog(catalog, chip, _spiFrequency.Hertz),
                            action == "ProtectionAll" ? SpiNandProtectionMode.All : SpiNandProtectionMode.None, expected, true, spi, token);
                        _ = RequireActiveDebugger<IProgrammerSpiDebugger>(session.SessionId);
                        _nandProtection = (session.SessionId, profile.ChipKey, profile.CatalogSha256, after);
                        NandProtectionOutput.Text = $"A0={after.Protection:X2} B0={after.Configuration:X2} C0={after.Status:X2}";
                        Log("NAND SREG：" + NandProtectionOutput.Text);
                        break;
                    case "Lut":
                        SpiNandLutEntry[] entries = await SpiNandDiagnostics.ReadLutAsync(profile, spi, token);
                        NandDiagnosticOutput.Text = string.Join(Environment.NewLine, entries.Select(entry =>
                            $"{entry.Slot}: {entry.RawLogical:X4} {entry.RawPhysical:X4} · {(entry.Enabled ? entry.Invalid ? "无效" : "有效" : "空")} · {entry.LogicalBlock} → {entry.PhysicalBlock}"));
                        break;
                    case "Pages":
                        long length = checked((long)count * 2112);
                        await ReadNandStatusAsync(session.SessionId, profile, spi, token);
                        await ReadIntoNewDocumentAsync(session.SessionId, length, async destination =>
                            (await SpiNandDiagnostics.ReadPagesAsync(profile, first, count, destination, options.DisableEcc, spi,
                                CreateNorProgress(length, "NAND 主区+OOB", token), token,
                                options.IgnoreEccErrors, options.StopOnBadBlock)).BytesWritten, token);
                        await ReadNandStatusAsync(session.SessionId, profile, spi, token);
                        Log($"NAND 设备可见主区+OOB：起始页 0x{first:X}，{count:N0} 页，每页 2112 字节；未保存。");
                        break;
                    case "Logical":
                        await ReadNandStatusAsync(session.SessionId, profile, spi, token);
                        await ReadIntoNewDocumentAsync(session.SessionId, logical!.Length, async destination =>
                            (await SpiNandDiagnostics.ReadLogicalMainAsync(logical, destination, spi,
                                CreateNorProgress(logical.Length, "NAND 固定逻辑读取", token), token, options)).BytesWritten, token);
                        await ReadNandStatusAsync(session.SessionId, profile, spi, token);
                        Log($"NAND 固定逻辑读取完成：0x{logical.Address:X} +0x{logical.Length:X}，{logical.Segments.Count} 段；未保存。");
                        break;
                }
                _ = RequireActiveDebugger<IProgrammerSpiDebugger>(session.SessionId);
            });
        }
        catch (Exception error) { Log("NAND 未执行：" + error.Message); ShowOperationMessage(error.Message, "NAND 未完成", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private async Task ReadNandStatusAsync(Guid session, SpiNandReadProfile profile, IProgrammerSpiDebugger spi, CancellationToken token)
    {
        SpiNandProtectionState state = await SpiNandProtection.ReadAsync(profile, spi, token);
        _ = RequireActiveDebugger<IProgrammerSpiDebugger>(session);
        _nandProtection = (session, profile.ChipKey, profile.CatalogSha256, state);
        NandProtectionOutput.Text = $"A0={state.Protection:X2} B0={state.Configuration:X2} C0={state.Status:X2}";
        RefreshNandDetails();
    }
}
