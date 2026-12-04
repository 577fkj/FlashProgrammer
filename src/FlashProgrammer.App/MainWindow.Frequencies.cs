using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using FlashProgrammer.Core.Programmers;

namespace FlashProgrammer.App;

public partial class MainWindow
{
    private ProgrammerFrequency _i2cFrequency = new(100_000, (byte)I2cSpeed.KHz100);
    private ProgrammerFrequency _spiFrequency = new(60_000_000, 0);

    private void RefreshFrequencyMenus()
    {
        var frequencies = _hardwareEnabled && _programmers.Current?.Device.CapabilitiesKnown == true
            ? GetActiveDebugger<IProgrammerFrequencies>() : null;
        _i2cFrequency = RefreshFrequencyMenu(I2cFrequencyMenu, frequencies?.I2cFrequencies ?? [], _i2cFrequency);
        _spiFrequency = RefreshFrequencyMenu(SpiFrequencyMenu, frequencies?.SpiFrequencies ?? [], _spiFrequency);
    }

    private ProgrammerFrequency RefreshFrequencyMenu(MenuItem menu, IReadOnlyList<ProgrammerFrequency> frequencies,
        ProgrammerFrequency selected)
    {
        selected = frequencies.FirstOrDefault(frequency => frequency.Hertz == selected.Hertz) ?? frequencies.MaxBy(frequency => frequency.Hertz) ?? selected;
        if (!menu.Items.Cast<MenuItem>().Select(item => item.Tag).SequenceEqual(frequencies))
        {
            menu.Items.Clear();
            foreach (ProgrammerFrequency frequency in frequencies)
            {
                string label = frequency.Hertz >= 1_000_000
                    ? (frequency.Hertz / 1_000_000m).ToString("0.#####", CultureInfo.InvariantCulture) + " MHz"
                    : (frequency.Hertz / 1_000m).ToString("0.#####", CultureInfo.InvariantCulture) + " kHz";
                var item = new MenuItem { Header = label, Tag = frequency, IsCheckable = true };
                item.Click += Frequency_Click;
                menu.Items.Add(item);
            }
        }
        foreach (MenuItem item in menu.Items) item.IsChecked = Equals(item.Tag, selected);
        menu.IsEnabled = !_busy && frequencies.Count > 0;
        return selected;
    }

    private void Frequency_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || sender is not MenuItem { IsEnabled: true, Tag: ProgrammerFrequency frequency } item) return;
        if (I2cFrequencyMenu.Items.Contains(item)) _i2cFrequency = frequency;
        else if (SpiFrequencyMenu.Items.Contains(item)) _spiFrequency = frequency;
        RefreshFrequencyMenus();
    }
}
