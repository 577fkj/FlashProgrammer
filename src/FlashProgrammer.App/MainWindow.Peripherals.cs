using System.Windows;
using FlashProgrammer.Core.Programmers;

namespace FlashProgrammer.App;

public partial class MainWindow
{
    private bool _gpioInterruptWatching;
    private void InitializePeripheralViews()
    {
        GpioInt0PinList.ItemsSource = GpioInt1PinList.ItemsSource = Enumerable.Range(0, 8).ToArray();
        GpioInt0PinList.SelectedIndex = 0; GpioInt1PinList.SelectedIndex = 1;
        GpioInt0EdgeList.ItemsSource = GpioInt1EdgeList.ItemsSource = Enum.GetValues<GpioInterruptEdge>();
        GpioInt0EdgeList.SelectedItem = GpioInt1EdgeList.SelectedItem = GpioInterruptEdge.Both;
    }

    private void RefreshPeripheralViews()
    {
        I2cBoundaryList.IsEnabled = GetActiveDebugger<IProgrammerI2cTransactionDebugger>()?.CanDebugI2cTransactions == true;
        GpioWatchButton.IsEnabled = !_busy && _hardwareEnabled && GetActiveDebugger<IProgrammerGpioInterruptDebugger>()?.CanWatchGpioInterrupts == true;
        IReadOnlyList<GpioPinDescription>? pins = GetActiveDebugger<IProgrammerGpioPinMap>()?.GpioPins;
        for (int i = 0; i < _gpioPins.Count; i++)
        {
            GpioPinDescription? pin = pins?.FirstOrDefault(pin => pin.Pin == i);
            _gpioPins[i].PinDescription = pin is null ? "" : $"Pin {pin.PackagePin} · {pin.Functions}";
        }
    }

    private byte[] I2cRegisterBytes()
    {
        if (string.IsNullOrWhiteSpace(I2cRegisterInput.Text)) return [];
        int width = I2cRegisterWidthList.SelectedIndex;
        if (width == 0) return ParseHex(I2cRegisterInput.Text);
        long value = ParseHexValue(I2cRegisterInput.Text, "寄存器地址");
        if (value >= 1L << (width * 8)) throw new FormatException("寄存器地址超出所选字节数。");
        byte[] bytes = new byte[width];
        for (int i = 0; i < width; i++) bytes[I2cRegisterOrderList.SelectedIndex == 1 ? i : width - 1 - i] = (byte)(value >> (i * 8));
        return bytes;
    }

    private async Task<byte[]> ExecuteI2cDebugAsync(Guid sessionId, byte address, byte[] output, int count, CancellationToken token)
    {
        if (GetActiveDebugger<IProgrammerI2cTransactionDebugger>() is { CanDebugI2cTransactions: true } transactions)
        {
            I2cTransactionResult result = await transactions.ExecuteI2cTransactionAsync(address, output, count,
                I2cBoundaryList.SelectedIndex == 1 ? I2cReadBoundary.StopStart : I2cReadBoundary.RepeatedStart, SelectedI2cSpeed(), token);
            _ = RequireActiveDebugger<IProgrammerI2cTransactionDebugger>(sessionId);
            I2cAckOutput.Text = $"{(result.Acknowledged ? "ACK" : "NACK")} {result.AckCount}/{result.ExpectedAckCount}";
            if (!result.Acknowledged) Log("芯片无响应", error: true);
            return result.Data;
        }
        if (I2cBoundaryList.SelectedIndex != 0) throw new NotSupportedException("当前设备不支持 STOP / START 事务。");
        IProgrammerI2cDebugger bus = RequireActiveDebugger<IProgrammerI2cDebugger>(sessionId);
        I2cAckOutput.Text = "";
        if (count > 0) return await bus.ReadI2cAsync(address, output, count, SelectedI2cSpeed(), token);
        await bus.WriteI2cAsync(address, output, SelectedI2cSpeed(), token);
        return [];
    }

    private async void GpioWatch_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || !GpioWatchButton.IsEnabled || _programmers.Current is not { } session) return;
        var settings = new GpioInterruptSettings(
            GpioInt0Check.IsChecked == true ? new((byte)GpioInt0PinList.SelectedIndex, (GpioInterruptEdge)GpioInt0EdgeList.SelectedItem) : null,
            GpioInt1Check.IsChecked == true ? new((byte)GpioInt1PinList.SelectedIndex, (GpioInterruptEdge)GpioInt1EdgeList.SelectedItem) : null);
        await ExecuteAsync("GPIO 中断监听中…", async token =>
        {
            _ = settings.PinMask;
            await using IGpioInterruptSubscription subscription = await RequireActiveDebugger<IProgrammerGpioInterruptDebugger>(session.SessionId)
                .StartGpioInterruptsAsync(settings, token);
            _gpioInterruptWatching = true;
            if (!GpioModeItem.IsChecked) _operation?.Cancel();
            var lines = new Queue<string>();
            var pending = new Queue<string>();
            long displayDropped = 0;
            void FlushEvents()
            {
                if (_programmers.Current?.SessionId != session.SessionId || !GpioModeItem.IsChecked) return;
                lock (pending)
                    while (pending.TryDequeue(out string? line)) { lines.Enqueue(line); if (lines.Count > 256) lines.Dequeue(); }
                GpioEventsOutput.Text = string.Join(Environment.NewLine, lines);
                GpioDroppedOutput.Text = $"队列丢弃 {subscription.DroppedEvents} · 显示丢弃 {displayDropped}";
            }
            var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
            timer.Tick += (_, _) => FlushEvents();
            GpioEventsOutput.Clear();
            timer.Start();
            try
            {
                await foreach (GpioInterruptEvent entry in subscription.ReadEventsAsync(token).ConfigureAwait(false))
                {
                    if (entry.SessionId != session.SessionId || entry.RawStatus.Length != 8) continue;
                    lock (pending)
                    {
                        if (pending.Count == 256) { pending.Dequeue(); displayDropped++; }
                        pending.Enqueue($"{entry.Timestamp:O} · {entry.SessionId} · {Convert.ToHexString(entry.RawStatus)}");
                    }
                }
            }
            finally
            {
                await Dispatcher.InvokeAsync(() => { timer.Stop(); FlushEvents(); _gpioInterruptWatching = false; });
            }
        });
    }
}
