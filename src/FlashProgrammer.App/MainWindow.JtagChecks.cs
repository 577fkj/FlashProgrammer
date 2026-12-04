using System.Windows;
using System.Windows.Controls;
using FlashProgrammer.Core.Programmers;

namespace FlashProgrammer.App;

public partial class MainWindow
{
    private async Task RunJtagUiChecksAsync(UiCheckBackend backend)
    {
        FunctionMode_Click(JtagModeItem, new RoutedEventArgs());
        Check(JtagDebugPage.IsVisible && JtagClockList.Items.Count == 6 && JtagShiftButton.IsEnabled &&
            !ProgrammerSelector.IsVisible && !OperationToolbar.IsVisible, "JTAG page uses six verified clocks and hides programmer controls");
        JtagClockList.SelectedIndex = 5;
        JtagConfigureButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await WaitForUiActionAsync(this);
        Check(backend.JtagClock == 5 && JtagStateOutput.Text == nameof(JtagTapState.TestLogicReset), "JTAG configure displays readback clock and TAP state");
        JtagScanButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await WaitForUiActionAsync(this);
        Check(JtagResultOutput.Text == "0: 149511C3" + Environment.NewLine + "1: BYPASS", "JTAG chain shows TDO-ordered IDCODE and BYPASS");
        JtagLengthInput.Text = "9"; JtagOutputInput.Text = "5501"; JtagEndStateList.SelectedItem = JtagTapState.PauseDr;
        JtagShiftButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await WaitForUiActionAsync(this);
        Check(backend.LastJtagShift == (JtagRegister.Dr, "5501", 9, JtagTapState.PauseDr) && JtagResultOutput.Text == "5501",
            "JTAG non-byte DR shift preserves exact bit count and selected end state");
        JtagRegisterList.SelectedIndex = 0; JtagLengthUnitList.SelectedIndex = 1; JtagLengthInput.Text = "1"; JtagOutputInput.Clear();
        JtagShiftButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await WaitForUiActionAsync(this);
        Check(backend.LastJtagShift == (JtagRegister.Ir, "00", 8, JtagTapState.PauseDr), "JTAG byte read clocks zero TDI with exact byte-to-bit conversion");
        JtagTapList.SelectedItem = JtagTapState.PauseIr;
        JtagMoveButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); await WaitForUiActionAsync(this);
        Check(backend.JtagState == JtagTapState.PauseIr, "JTAG TAP move dispatches selected state");
        JtagIdleButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); await WaitForUiActionAsync(this);
        Check(backend.JtagState == JtagTapState.RunTestIdle, "JTAG idle clocks finish in Idle");
        JtagResetButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); await WaitForUiActionAsync(this);
        Check(backend.JtagState == JtagTapState.TestLogicReset, "JTAG reset finishes in TLR without unrequested TRST");
        backend.AllowJtag = false; RefreshDebugViews();
        Check(!JtagShiftButton.IsEnabled && !JtagScanButton.IsEnabled, "missing JTAG exports disable operations");
        backend.AllowJtag = true;
        FunctionMode_Click(ProgrammerModeItem, new RoutedEventArgs());
    }
}
