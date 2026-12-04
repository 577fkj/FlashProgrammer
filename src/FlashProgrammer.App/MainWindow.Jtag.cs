using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using FlashProgrammer.Core.Programmers;

namespace FlashProgrammer.App;

public partial class MainWindow
{
    private void InitializeJtagViews()
    {
        JtagTapList.ItemsSource = JtagEndStateList.ItemsSource = Enum.GetValues<JtagTapState>();
        JtagTapList.SelectedItem = JtagEndStateList.SelectedItem = JtagTapState.RunTestIdle;
    }

    private void RefreshJtagViews()
    {
        IProgrammerJtagDebugger? jtag = GetActiveDebugger<IProgrammerJtagDebugger>();
        bool enabled = !_busy && _hardwareEnabled && jtag?.CanDebugJtag == true &&
            _programmers.Current is { Device.CapabilitiesKnown: true } session &&
            session.Device.Functions.HasFlag(ProgrammerFunctions.Jtag);
        foreach (Button button in new[] { JtagConfigureButton, JtagResetButton, JtagScanButton, JtagMoveButton, JtagIdleButton, JtagShiftButton })
            button.IsEnabled = enabled;
        JtagStateOutput.Text = jtag?.JtagState?.ToString() ?? "";
    }

    private static int JtagCount(string value, int maximum)
        => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int count) && count > 0 && count <= maximum
            ? count : throw new FormatException($"长度必须是 1..{maximum} 的十进制值。");

    private async void JtagAction_Click(object sender, RoutedEventArgs e)
    {
        if (!_hardwareEnabled || _busy || sender is not FrameworkElement { Tag: string action } ||
            _programmers.Current is not { Device.CapabilitiesKnown: true } session ||
            !session.Device.Functions.HasFlag(ProgrammerFunctions.Jtag)) return;
        try
        {
            byte clock = checked((byte)JtagClockList.SelectedIndex);
            bool trst = JtagTrstCheck.IsChecked == true;
            int chainLimit = action == "Scan" ? JtagCount(JtagChainLimitInput.Text, JtagTapController.MaximumChainDevices) : 16;
            int cycles = action == "Idle" ? JtagCount(JtagIdleInput.Text, 32768) : 1;
            JtagTapState state = (JtagTapState)JtagTapList.SelectedItem;
            JtagTapState endState = (JtagTapState)JtagEndStateList.SelectedItem;
            JtagRegister register = JtagRegisterList.SelectedIndex == 0 ? JtagRegister.Ir : JtagRegister.Dr;
            int bits = 0;
            byte[] output = [];
            if (action == "Shift")
            {
                bool bytes = JtagLengthUnitList.SelectedIndex == 1;
                bits = checked(JtagCount(JtagLengthInput.Text, bytes ? 4096 : 32768) * (bytes ? 8 : 1));
                output = string.IsNullOrWhiteSpace(JtagOutputInput.Text) ? new byte[(bits + 7) / 8] : ParseHex(JtagOutputInput.Text);
                if (output.Length != (bits + 7) / 8 || bits % 8 != 0 && (output[^1] >> (bits % 8)) != 0)
                    throw new FormatException("TDI 字节数必须等于位数向上取整，最后字节未用高位必须为 0。");
            }
            if (action == "Reset" && trst && ShowOperationMessage("确认对当前目标产生 TRST 脉冲？", "确认 TRST", MessageBoxButton.YesNo,
                    MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
            await ExecuteAsync("JTAG 操作中…", async token =>
            {
                var jtag = RequireActiveDebugger<IProgrammerJtagDebugger>(session.SessionId);
                if (!jtag.CanDebugJtag) throw new NotSupportedException("当前设备未提供 JTAG 接口。");
                switch (action)
                {
                    case "Configure":
                        byte actual = await jtag.ConfigureJtagAsync(clock, token);
                        JtagResultOutput.Text = $"Clock {actual}";
                        break;
                    case "Reset": await jtag.ResetJtagAsync(trst, token); break;
                    case "Move": await jtag.MoveJtagStateAsync(state, token); break;
                    case "Idle": await jtag.RunJtagIdleAsync(cycles, token); break;
                    case "Scan":
                        JtagChainDevice[] chain = await jtag.ScanJtagChainAsync(chainLimit, token);
                        JtagResultOutput.Text = string.Join(Environment.NewLine, chain.Select(device =>
                            $"{device.Position}: {(device.IdCode is uint id ? id.ToString("X8", CultureInfo.InvariantCulture) : "BYPASS")}"));
                        break;
                    case "Shift":
                        byte[] received = await jtag.ShiftJtagAsync(register, output, bits, endState, token);
                        JtagResultOutput.Text = Convert.ToHexString(received);
                        break;
                }
                _ = RequireActiveDebugger<IProgrammerJtagDebugger>(session.SessionId);
                JtagStateOutput.Text = jtag.JtagState?.ToString() ?? "";
            });
        }
        catch (Exception error) when (error is ArgumentException or FormatException or OverflowException)
        {
            Log("JTAG 输入无效：" + error.Message);
            ShowOperationMessage(error.Message, "检查 JTAG 输入", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
