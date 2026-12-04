using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using FlashProgrammer.Chips;
using FlashProgrammer.Core.Programmers;

namespace FlashProgrammer.App;

internal sealed class ControllerConfigWindow : Window
{
    private readonly ControllerRegister[] registers;
    private readonly TextBox[] values;
    private readonly CheckBox[][] bits;
    private readonly Button read = new() { Content = "读取", MinWidth = 80 };
    private readonly Button write = new() { Content = "写入", MinWidth = 80, Margin = new Thickness(8, 0, 0, 0), IsEnabled = false };
    private readonly TextBlock status = new() { Margin = new Thickness(0, 8, 0, 0), TextWrapping = TextWrapping.Wrap };
    private byte[]? expected;
    private bool updating, busy;

    internal ControllerConfigWindow(ChipEntry chip, Func<Task<byte[]>> readConfig,
        Func<byte[], byte[], Task> writeConfig, bool readOnly)
    {
        Title = $"配置位 · {chip.Model}";
        Width = 1000; MaxWidth = SystemParameters.WorkArea.Width; SizeToContent = SizeToContent.Height; MaxHeight = 650;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        SetResourceReference(BackgroundProperty, "ApplicationBackgroundBrush");
        SetResourceReference(ForegroundProperty, "TextFillColorPrimaryBrush");
        registers = (chip.AvrOptions?.Registers ?? chip.McuOptions!.Registers).ToArray();
        values = new TextBox[registers.Length]; bits = new CheckBox[registers.Length][];
        var panel = new StackPanel { Margin = new Thickness(16) };
        for (int index = 0; index < registers.Length; index++)
        {
            int rowIndex = index;
            var row = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
            var label = new TextBlock { Text = registers[index].Name, Width = 75, VerticalAlignment = VerticalAlignment.Center };
            row.Children.Add(label);
            var value = new TextBox { Width = 44, MaxLength = 2, Text = "--", IsEnabled = false, Margin = new Thickness(0, 0, 8, 0) };
            System.Windows.Automation.AutomationProperties.SetName(value, registers[index].Name + " HEX");
            values[index] = value;
            row.Children.Add(value);
            var grid = new System.Windows.Controls.Primitives.UniformGrid { Columns = 8 };
            bits[index] = new CheckBox[8];
            for (int bit = 7; bit >= 0; bit--)
            {
                int bitIndex = bit;
                string name = registers[index].Bits[bit];
                var check = new CheckBox { Content = string.IsNullOrWhiteSpace(name) ? $"bit {bit}" : name, IsEnabled = false, Margin = new Thickness(2), FontSize = 11 };
                bits[index][bit] = check;
                check.Click += (_, _) =>
                {
                    if (updating || !byte.TryParse(values[rowIndex].Text, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte current)) return;
                    values[rowIndex].Text = $"{(check.IsChecked == true ? current | (1 << bitIndex) : current & ~(1 << bitIndex)):X2}";
                };
                grid.Children.Add(check);
            }
            value.TextChanged += (_, _) =>
            {
                if (updating) return;
                if (byte.TryParse(value.Text, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte current))
                {
                    updating = true;
                    for (int bit = 0; bit < 8; bit++) bits[rowIndex][bit].IsChecked = (current & (1 << bit)) != 0;
                    updating = false;
                }
                Refresh();
            };
            row.Children.Add(grid); panel.Children.Add(row);
        }
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        buttons.Children.Add(read); buttons.Children.Add(write); panel.Children.Add(buttons); panel.Children.Add(status);
        Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        Closing += (_, e) => { if (busy) e.Cancel = true; };
        read.Click += async (_, _) =>
        {
            expected = null;
            await Run(async () =>
            {
                byte[] data = await readConfig();
                if (data.Length < registers.Length) throw new InvalidOperationException("配置位响应长度不足。");
                expected = data;
                updating = true;
                for (int i = 0; i < registers.Length; i++)
                {
                    values[i].Text = $"{data[i]:X2}";
                    for (int bit = 0; bit < 8; bit++) bits[i][bit].IsChecked = (data[i] & (1 << bit)) != 0;
                }
                updating = false;
            });
        };
        write.Click += async (_, _) =>
        {
            if (expected is null) return;
            byte[] before = expected;
            byte[] desired = values.Select(v => byte.Parse(v.Text, NumberStyles.HexNumber, CultureInfo.InvariantCulture)).ToArray();
            expected = null;
            await Run(async () => { await writeConfig(before, desired); status.Text = "写入并校验完成"; });
        };

        async Task Run(Func<Task> action)
        {
            busy = true; status.Text = ""; Refresh();
            try { await action(); }
            catch (OperationCanceledException) { }
            catch (Exception error) { expected = null; status.Text = error.Message; }
            finally { updating = false; busy = false; Refresh(); }
        }

        void Refresh()
        {
            read.IsEnabled = !busy;
            bool valid = !busy && expected is not null && !readOnly, changed = false;
            for (int i = 0; i < registers.Length; i++)
            {
                byte mask = AvrProgrammer.WritableMask(registers[i]);
                values[i].IsEnabled = !busy && expected is not null && !readOnly && mask != 0;
                for (int bit = 0; bit < 8; bit++) bits[i][bit].IsEnabled = values[i].IsEnabled && (mask & (1 << bit)) != 0;
                if (expected is null) continue;
                if (!byte.TryParse(values[i].Text, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte current) || ((current ^ expected[i]) & ~mask) != 0) valid = false;
                changed |= current != expected[i];
            }
            write.IsEnabled = valid && changed;
        }
    }
}
