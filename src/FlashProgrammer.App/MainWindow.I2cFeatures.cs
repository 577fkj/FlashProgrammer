using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using FlashProgrammer.Chips;
using FlashProgrammer.Core.Programmers;

namespace FlashProgrammer.App;

public partial class MainWindow
{
    private void AdvancedOptions_Changed(object sender, RoutedEventArgs e) => RefreshChipFeatures();

    private void I2cAddressBit_Click(object sender, RoutedEventArgs e)
    {
        int address = 0;
        foreach (ToggleButton bit in I2cAddressBits.Children)
            if (bit.IsChecked == true) address |= 1 << int.Parse((string)bit.Tag, CultureInfo.InvariantCulture);
        I2cDeviceAddress.Text = address.ToString("X2", CultureInfo.InvariantCulture);
    }

    private void I2cDeviceAddress_Changed(object sender, TextChangedEventArgs e)
    {
        if (I2cAddressBits is null) return;
        bool valid = byte.TryParse(I2cDeviceAddress.Text, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte address) && (address & 1) == 0;
        foreach (ToggleButton bit in I2cAddressBits.Children)
            bit.IsChecked = valid ? (address & (1 << int.Parse((string)bit.Tag, CultureInfo.InvariantCulture))) != 0 : null;
    }

    private byte? SelectedI2cAddress()
    {
        if (ChipList.SelectedItem is not ChipEntry { I2cOptions.Address: true }) return null;
        // Neo displays the write-address byte; the bus API accepts the seven address bits.
        if (!byte.TryParse(I2cDeviceAddress.Text, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte address) || (address & 1) != 0 || address is < 0x10 or > 0xEE)
            throw new FormatException("I2C 地址应为 10–EE 范围内的偶数十六进制写地址。");
        return (byte)(address >> 1);
    }

    private async void I2cProtection_Click(object sender, RoutedEventArgs e)
        => await I2cProtectionAsync();

    private async Task<bool> I2cProtectionAsync()
    {
        if (ChipList.SelectedItem is not ChipEntry { CanClearSpdProtection: true } chip ||
            !I2cProtectionButton.IsEnabled || !CanStartProgrammerOperation(chip.TypeName, requiredFunction: ProgrammerFunctions.I2c)) return false;
        Guid session = _programmers.Current!.SessionId;
        string pins = chip.Model switch
        {
            "M34E02" => "E2 接地，E1 接 VCC，E0 接高压。接线错误可能导致永久写保护。",
            "M34E04" => "SA0 接高压。",
            _ => "A0 接高压。"
        };
        if (ShowOperationMessage($"{pins}\n外置 SPD 适配器须提供 8–10 V，且至少高于 VCC 4.8 V。\n确认接线、电压和 SW1 设置正确？",
            "解除可恢复写保护", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return false;
        return await ExecuteAsync("解除 SPD 写保护…", async token =>
        {
            await I2cSpdProtection.ClearAsync(chip, true, RequireActiveDebugger<IProgrammerI2cDebugger>(session), token);
            _ = RequireActiveDebugger<IProgrammerI2cDebugger>(session);
            Log("SPD 解除保护命令已应答。");
        });
    }
}
