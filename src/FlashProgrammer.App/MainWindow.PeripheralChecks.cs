using System.Windows;
using System.Windows.Controls;
using FlashProgrammer.Core.Programmers;

namespace FlashProgrammer.App;

public partial class MainWindow
{
    private async Task RunPeripheralUiChecksAsync(UiCheckBackend backend)
    {
        FunctionMode_Click(SpiModeItem, new RoutedEventArgs());
        SpiKindList.SelectedIndex = 1; SpiOutputInput.Clear(); SpiInputLengthInput.Text = "2";
        SpiFillInput.Text = "AA"; SpiActiveHighCheck.IsChecked = true;
        SpiActiveDelayInput.Text = "2"; SpiDeactivateDelayInput.Text = "3"; SpiIntervalInput.Text = "4";
        SpiExecuteButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); await WaitForUiActionAsync(this);
        Check(backend.LastSpiSettings is { ReadOutputDefault: 0xAA, ActiveHigh: true, ActiveDelayUs: 2, DeactivateDelayUs: 3, WriteReadIntervalUs: 4 } &&
            SpiTransferStats.Text.Contains("RX 2/2 B", StringComparison.Ordinal), "SPI polarity, delays, fill and transfer lengths reach the backend");
        SpiFillInput.Text = "FF"; SpiActiveHighCheck.IsChecked = false;
        SpiActiveDelayInput.Text = SpiDeactivateDelayInput.Text = SpiIntervalInput.Text = "0";
        FunctionMode_Click(I2cModeItem, new RoutedEventArgs());
        I2cRegisterWidthList.SelectedIndex = 2; I2cRegisterOrderList.SelectedIndex = 1; I2cRegisterInput.Text = "1234";
        I2cBoundaryList.SelectedIndex = 1; I2cReadLengthInput.Text = "2";
        I2cReadButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); await WaitForUiActionAsync(this);
        Check(backend.LastI2cTransaction == ("3412", I2cReadBoundary.StopStart) && I2cAckOutput.Text == "ACK 4/4",
            "I2C explicit width/endian and STOP-START template preserve requested framing and ACK counts");
        backend.NackI2cTransaction = true;
        I2cReadButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); await WaitForUiActionAsync(this);
        Check(I2cResultOutput.Text == "" && I2cAckOutput.Text == "NACK 0/4", "I2C NACK reports exact counts without exposing fabricated data");
        backend.NackI2cTransaction = false; I2cRegisterWidthList.SelectedIndex = 0; I2cRegisterOrderList.SelectedIndex = 0; I2cBoundaryList.SelectedIndex = 0;
        FunctionMode_Click(GpioModeItem, new RoutedEventArgs());
        GpioInt0Check.IsChecked = true;
        GpioWatchButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var wait = System.Diagnostics.Stopwatch.StartNew();
        while (GpioEventsOutput.Text.Length == 0 && wait.Elapsed < TimeSpan.FromSeconds(5)) await Task.Delay(20);
        Check(_busy && GpioEventsOutput.Text.Contains("0001020304050607", StringComparison.Ordinal) &&
            GpioDroppedOutput.Text.Contains("队列丢弃 3", StringComparison.Ordinal) && _gpioPins[0].PinDescription == "Pin 1 · GPIO0",
            "GPIO raw events show the original eight bytes, host timestamp/session and dropped count with physical pin metadata");
        CancelButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); await WaitForUiActionAsync(this);
        Check(backend.InterruptDisposed, "GPIO cancellation unregisters the event subscription");
        GpioWatchButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        FunctionMode_Click(ProgrammerModeItem, new RoutedEventArgs()); await WaitForUiActionAsync(this);
        Check(backend.InterruptDisposed && !_gpioInterruptWatching, "leaving GPIO mode disposes the active subscription");
        GpioInt0Check.IsChecked = false;
        FunctionMode_Click(ProgrammerModeItem, new RoutedEventArgs());
    }
}
