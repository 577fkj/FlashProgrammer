using System.Windows;
using System.Windows.Controls;

namespace FlashProgrammer.App;

[Flags]
internal enum DetectionOptions
{
    None = 0,
    I2cPassive = 1,
    I2cActive = 2,
    MicrowirePassive = 4,
    MicrowireActive = 8,
    EepromPassive = 16,
    EepromActive = 32,
    Mcu = 64,
    Avr = 128,
    Kb90 = 256,
    Default = I2cPassive | MicrowirePassive | EepromPassive | Avr
}

internal sealed class DetectionOptionsWindow : Window
{
    public DetectionOptions Options { get; private set; }

    public DetectionOptionsWindow(DetectionOptions options)
    {
        Options = options;
        Title = "检测选项";
        Width = 460;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        SetResourceReference(BackgroundProperty, "ApplicationBackgroundBrush");
        SetResourceReference(ForegroundProperty, "TextFillColorPrimaryBrush");

        var root = new StackPanel { Margin = new Thickness(20) };
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        for (int row = 0; row < 5; row++) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        (DetectionOptions Option, string Label)[] choices =
        [
            (DetectionOptions.I2cPassive, "I2C 被动检测"), (DetectionOptions.I2cActive, "I2C 主动检测"),
            (DetectionOptions.MicrowirePassive, "Microwire 被动检测"), (DetectionOptions.MicrowireActive, "Microwire 主动检测"),
            (DetectionOptions.EepromPassive, "EEPROM 被动检测"), (DetectionOptions.EepromActive, "EEPROM 主动检测"),
            (DetectionOptions.Mcu, "MCU 检测"), (DetectionOptions.Avr, "AVR 检测"),
            (DetectionOptions.Kb90, "KB90xx 检测")
        ];
        for (int index = 0; index < choices.Length; index++)
        {
            var (option, label) = choices[index];
            var check = new CheckBox { Content = label, Tag = option, IsChecked = options.HasFlag(option), Margin = new Thickness(0, 6, 12, 6) };
            check.SetResourceReference(StyleProperty, "DefaultCheckBoxStyle");
            Grid.SetRow(check, index / 2);
            Grid.SetColumn(check, index % 2);
            grid.Children.Add(check);
        }
        root.Children.Add(grid);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0) };
        var ok = new Wpf.Ui.Controls.Button { Content = "确定", IsDefault = true, MinWidth = 80 };
        ok.Click += (_, _) =>
        {
            Options = grid.Children.OfType<CheckBox>().Where(check => check.IsChecked == true)
                .Aggregate(DetectionOptions.None, (selected, check) => selected | (DetectionOptions)check.Tag);
            DialogResult = true;
        };
        buttons.Children.Add(ok);
        buttons.Children.Add(new Wpf.Ui.Controls.Button { Content = "取消", IsCancel = true, MinWidth = 80 });
        root.Children.Add(buttons);
        Content = root;
    }
}
