using System.Windows;
using System.Windows.Controls;
using FlashProgrammer.Chips;

namespace FlashProgrammer.App;

public partial class MainWindow
{
    private void RefreshChipConnectionGuide()
    {
        if (!IsInitialized) return;
        SocketChipImage.Source = (System.Windows.Media.ImageSource)FindResource(
            (ChipList.SelectedItem as ChipEntry)?.Bus is "I2C_EEPROM" or "I2C_SPD" or "I2C_FRAM" ? "I2cSocketChip" : "SpiSocketChip");
        ChipConnectionGuide.Visibility = (ChipList.SelectedItem as ChipEntry)?.Bus is
            "SPI_NOR" or "SPI_NAND" or "SPI_EEPROM" or "I2C_EEPROM" or "I2C_SPD" or "I2C_FRAM" or "MICROWIRE"
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void StatusDefinition_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || ChipList.SelectedItem is not ChipEntry { StatusRegisters: not null } chip) return;
        CreateStatusDefinitionWindow(chip).ShowDialog();
    }

    private Window CreateStatusDefinitionWindow(ChipEntry chip)
    {
        ChipStatusDefinition definition = chip.StatusRegisters!;
        var window = new Window
        {
            Owner = this, Title = $"SREG · {chip.Model}", Width = 720, SizeToContent = SizeToContent.Height,
            MaxHeight = 650, ResizeMode = ResizeMode.CanResize, WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        window.SetResourceReference(BackgroundProperty, "ApplicationBackgroundBrush");
        window.SetResourceReference(ForegroundProperty, "TextFillColorPrimaryBrush");
        var content = new StackPanel { Margin = new Thickness(16) };
        foreach (ChipStatusRegisterDefinition register in definition.Registers)
        {
            string read = register.ReadLength == 1 ? register.ReadCommand
                : $"{register.ReadCommand} · {register.ReadLength} B [{register.ReadByteIndex}]";
            content.Children.Add(new TextBlock { Text = $"{register.Name} · 读 {read}", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 6) });
            var bits = new System.Windows.Controls.Primitives.UniformGrid { Columns = 8, Margin = new Thickness(0, 0, 0, 16) };
            for (int bit = 7; bit >= 0; bit--)
            {
                var cell = new StackPanel { Margin = new Thickness(3) };
                cell.Children.Add(new TextBlock { Text = $"bit {bit}", Opacity = 0.65 });
                cell.Children.Add(new TextBlock { Text = register.Bits[bit] is { Length: > 0 } name ? name : "—", TextWrapping = TextWrapping.Wrap });
                bits.Children.Add(cell);
            }
            content.Children.Add(bits);
        }
        foreach (ChipStatusWriteDefinition write in definition.WriteCommands)
            content.Children.Add(new TextBlock { Text = $"写 {write.Command} · {string.Join(" + ", write.Registers.Select(i => $"SR{i + 1}"))}", Margin = new Thickness(0, 0, 0, 4) });
        content.Children.Add(new TextBlock
        {
            Text = $"{definition.Source} · {definition.Model}" + (definition.Match.Contains("default") ? " · 通用定义" : ""),
            Margin = new Thickness(0, 12, 0, 0), Opacity = 0.7
        });
        window.Content = new ScrollViewer { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        return window;
    }
}
