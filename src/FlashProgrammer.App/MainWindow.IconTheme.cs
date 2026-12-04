using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace FlashProgrammer.App;

public partial class MainWindow
{
    private void IconTheme_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Header: RadioButton option }) return;
        option.IsChecked = true;
        ApplyIconTheme();
    }

    private void ApplyIconTheme()
    {
        (Button Button, string Image, string Glyph)[] icons =
        [
            (NewButton, "New", "\uE710"), (OpenButton, "Open", "\uE8E5"), (SaveButton, "Save", "\uE74E"),
            (ReadNorButton, "Read", "\uE8F4"), (WriteButton, "Write", "\uE8A5"), (EraseButton, "Erase", "\uE74D"),
            (BlankCheckNorButton, "BlankCheck", "\uE8A7"), (VerifyNorButton, "Verify", "\uE73E"),
            (IdentifyButton, "Detect", "\uE8D4"), (StatusRegisterButton, "Unlock", "\uE72E"), (CancelButton, "Stop", "\uE71A")
        ];
        foreach (var icon in icons)
            icon.Button.Content = DefaultIconsOption.IsChecked == true
                ? new TextBlock { Text = icon.Glyph, FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 22 }
                : new Image { Source = new BitmapImage(new Uri($"pack://application:,,,/FlashProgrammer.App;component/Assets/Neo/{icon.Image}.png")), Width = 32, Height = 32 };
    }
}
