using System.Windows;
using FlashProgrammer.Chips;
using FlashProgrammer.Core.Programmers;

namespace FlashProgrammer.App;

public partial class MainWindow
{
    private (Guid Session, string ChipKey, string CatalogHash, byte Status)? _serialStatus;

    private bool HasDisplayedSerialStatus(Guid sessionId, SpiEepromProfile profile)
        => _serialStatus is { } shown && shown.Session == sessionId && shown.ChipKey == profile.ChipKey && shown.CatalogHash == profile.CatalogSha256;

    private void RefreshSerialStatusControls()
    {
        bool selected = BusList.SelectedItem as string == "SPI EEPROM";
        SerialReadStatusButton.IsEnabled = SerialProtectButton.IsEnabled = SerialUnprotectButton.IsEnabled = false;
        if (!selected || _busy || !_hardwareEnabled || _catalog is not { } catalog || ChipList.SelectedItem is not ChipEntry chip ||
            _programmers.Current is not { } session || GetActiveDebugger<IProgrammerSpiDebugger>() is not { CanDebugSpi: true } || SelectedChipCapacityDiffers(chip)) return;
        try
        {
            SpiEepromProfile profile = SpiEepromProfile.FromCatalog(catalog, chip, _spiFrequency.Hertz);
            SerialReadStatusButton.IsEnabled = true;
            if (!HasDisplayedSerialStatus(session.SessionId, profile)) { SerialStatusOutput.Text = ""; return; }
            SerialProtectButton.IsEnabled = SerialUnprotectButton.IsEnabled = profile.CanWrite && (_serialStatus!.Value.Status & 3) == 0;
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or NotSupportedException) { }
    }

    private async void SerialStatus_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || !_hardwareEnabled || BusList.SelectedItem as string != "SPI EEPROM" ||
            sender is not FrameworkElement { Tag: string action } control || !control.IsEnabled ||
            action != "Read" && ReadOnlyCheck.IsChecked == true ||
            _programmers.Current is not { } session || _catalog is not { } catalog || ChipList.SelectedItem is not ChipEntry chip) return;
        await ExecuteAsync("EEPROM 状态寄存器…", async token =>
        {
            SpiEepromProfile profile = SpiEepromProfile.FromCatalog(catalog, chip, _spiFrequency.Hertz);
            var spi = RequireActiveDebugger<IProgrammerSpiDebugger>(session.SessionId);
            byte status;
            if (action == "Read") status = await SpiEepromProgrammer.ReadStatusAsync(profile, spi, token);
            else
            {
                if (!HasDisplayedSerialStatus(session.SessionId, profile)) throw new InvalidOperationException("请先读取当前 SR。");
                byte before = _serialStatus!.Value.Status;
                _serialStatus = null;
                status = await SpiEepromProgrammer.SetProtectionAsync(profile, Enum.Parse<SpiEepromProtectionMode>(action), before, true, spi, token);
            }
            _ = RequireActiveDebugger<IProgrammerSpiDebugger>(session.SessionId);
            _serialStatus = (session.SessionId, profile.ChipKey, profile.CatalogSha256, status);
            SerialStatusOutput.Text = $"SR={status:X2} · BP={(status >> 2) & 3} · WPEN={(status >> 7) & 1}";
            Log("EEPROM SREG：" + SerialStatusOutput.Text);
        });
    }
}
