using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using FlashProgrammer.App;
using FlashProgrammer.Chips;
using FlashProgrammer.Core.Documents;
using FlashProgrammer.Core.Programmers;
using FlashProgrammer.Devices;

internal static partial class Program
{
    private static void CheckSettings(ChipCatalog catalog, string directory)
    {
        string path = Path.Combine(directory, "preferences", "settings.json");
        Check(!File.Exists(path), "settings check starts with an isolated missing file");
        var firstBackend = new Backend();
        MainWindow first = Open(firstBackend, path);
        try
        {
            Check(first.Width == 1440 && first.Height == 940 && !File.Exists(path),
                "missing settings retain defaults without writing during startup");
            first.Width = 1200; first.Height = 800;
            ((Grid)first.FindName("WorkArea")).ColumnDefinitions[0].Width = new GridLength(310);
            ((RowDefinition)first.FindName("WorkAreaRow")).Height = new GridLength(3, GridUnitType.Star);
            ((RowDefinition)first.FindName("LogPaneRow")).Height = new GridLength(1, GridUnitType.Star);
            ((ComboBox)first.FindName("JtagClockList")).SelectedIndex = 3;
            ((MenuItem)first.FindName("DarkThemeItem")).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Field(first, "_detectionOptions").SetValue(first, Enum.ToObject(Field(first, "_detectionOptions").FieldType, 257));
            Connect(first, firstBackend);
            SelectRate(first, "I2cFrequencyMenu", 20_000);
            SelectRate(first, "SpiFrequencyMenu", 937_500);
            ((MenuItem)first.FindName("SpiModeItem")).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Pump(first);
            Check(firstBackend.Transfers == 0, "restoring and changing preferences performs no bus I/O");
        }
        finally { Close(first); }
        Check(File.Exists(path) && !File.Exists(path + ".tmp"), "confirmed close creates the settings directory and final JSON file");
        JsonObject saved = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        Check(saved["WindowWidth"]!.GetValue<double>() == 1200 && saved["WindowHeight"]!.GetValue<double>() == 800 &&
            saved["ChipPaneWidth"]!.GetValue<double>() == 310 && Math.Abs(saved["LogPaneFraction"]!.GetValue<double>() - .25) < .005,
            "closing in debug mode retains normal window dimensions and both resized panes");

        var secondBackend = new Backend();
        MainWindow second = Open(secondBackend, path);
        try
        {
            Check(second.Width == 1200 && second.Height == 800 && second.WindowState == WindowState.Normal,
                "window dimensions survive a new window instance");
            Check(Math.Abs(((Grid)second.FindName("WorkArea")).ColumnDefinitions[0].ActualWidth - 310) < 1 &&
                Math.Abs(LogFraction(second) - .25) < .005, "both pane sizes survive restart");
            Check(((ComboBox)second.FindName("JtagClockList")).SelectedIndex == 3 &&
                ((RadioButton)second.FindName("DarkThemeOption")).IsChecked == true &&
                Convert.ToInt32(Field(second, "_detectionOptions").GetValue(second)) == 257,
                "JTAG speed, theme and detection options survive restart");
            Connect(second, secondBackend);
            Check(SelectedRate(second, "I2cFrequencyMenu") == 20_000 && SelectedRate(second, "SpiFrequencyMenu") == 937_500,
                "persisted SPI and I2C speeds are selected after connection");
            secondBackend.I2cFrequencies = [new(20_000, 5)];
            Refresh(second);
            Check(((ProgrammerFrequency)Field(second, "_i2cFrequency").GetValue(second)!).Selector == 5,
                "restored rates use the connected backend's selector");
            secondBackend.SpiFrequencies = [new(15_000_000, 2), new(30_000_000, 1)];
            Refresh(second);
            Check(SelectedRate(second, "SpiFrequencyMenu") == 30_000_000,
                "an unsupported stored rate selects the highest supported device rate");
            Check(secondBackend.Transfers == 0, "loading preferences never issues target commands");
            var pending = BufferDocument.CreateAsync(32, 0xFF);
            Wait(pending, second);
            var tab = (DocumentTab)second.GetType().GetMethod("Attach", Private)!.Invoke(second, [pending.Result, false])!;
            tab.Editor.ModifyByte(0, 0, 1);
            tab.MarkDirty();
            Field(second, "_messageBoxOverride").SetValue(second,
                new Func<string, string, MessageBoxButton, MessageBoxImage, MessageBoxResult>((_, _, _, _) => MessageBoxResult.Cancel));
            second.Width = 1260;
            second.Close();
            Pump(second);
            Check(second.IsVisible && JsonNode.Parse(File.ReadAllText(path))!["WindowWidth"]!.GetValue<double>() == 1200,
                "canceling document confirmation leaves the window open and settings unchanged");
            second.Width = 1200;
            second.Documents.Remove(tab); tab.Document.Discard(); tab.Dispose();
            Field(second, "_messageBoxOverride").SetValue(second, null);
            second.WindowState = WindowState.Maximized;
            Pump(second);
            second.WindowState = WindowState.Minimized;
            Pump(second);
        }
        finally { Close(second); }

        MainWindow maximized = Open(new Backend(), path);
        try
        {
            Check(maximized.WindowState == WindowState.Maximized && maximized.RestoreBounds.Width == 1200 &&
                maximized.RestoreBounds.Height == 800, "maximized startup retains normal restore dimensions");
            maximized.WindowState = WindowState.Normal;
            Pump(maximized);
            Check(maximized.Width == 1200 && maximized.Height == 800, "restoring a maximized window returns to the saved size");
        }
        finally { Close(maximized); }

        saved["WindowWidth"] = -1;
        saved["WindowHeight"] = 1e9;
        saved["ChipPaneWidth"] = 1e9;
        saved["LogPaneFraction"] = 2;
        saved["JtagClock"] = 100;
        saved["I2cHertz"] = -1;
        saved["SpiHertz"] = 0;
        saved["Theme"] = "Unknown";
        saved["Detection"] = -1;
        saved["Maximized"] = false;
        File.WriteAllText(path, saved.ToJsonString());
        MainWindow invalid = Open(new Backend(), path);
        try
        {
            Check(invalid.Width == 1440 && invalid.Height <= Math.Max(invalid.MinHeight, SystemParameters.VirtualScreenHeight) &&
                ((Grid)invalid.FindName("WorkArea")).ColumnDefinitions[0].ActualWidth <= invalid.Width - 440,
                "invalid dimensions retain defaults or fit the available desktop");
            Check(LogFraction(invalid) is > 0 and < 1 && ((ComboBox)invalid.FindName("JtagClockList")).SelectedIndex == 0 &&
                ((RadioButton)invalid.FindName("AutoThemeOption")).IsChecked == true &&
                Convert.ToInt32(Field(invalid, "_detectionOptions").GetValue(invalid)) == 149 &&
                ((ProgrammerFrequency)Field(invalid, "_i2cFrequency").GetValue(invalid)!).Hertz == 100_000 &&
                ((ProgrammerFrequency)Field(invalid, "_spiFrequency").GetValue(invalid)!).Hertz == 60_000_000,
                "invalid individual preferences preserve valid defaults");
        }
        finally { Close(invalid); }

        foreach (string text in new[] { "{", "null", "{}", "{\"WindowWidth\":\"bad\"}" })
        {
            File.WriteAllText(path, text);
            MainWindow fallback = Open(new Backend(), path);
            try { Check(fallback.Width == 1440 && fallback.Height == 940, "empty or malformed settings allow normal startup"); }
            finally { Close(fallback); }
        }

        string blocked = Path.Combine(directory, "settings-is-directory");
        Directory.CreateDirectory(blocked);
        MainWindow inaccessible = Open(new Backend(), blocked);
        bool reported = false;
        Field(inaccessible, "_messageBoxOverride").SetValue(inaccessible,
            new Func<string, string, MessageBoxButton, MessageBoxImage, MessageBoxResult>((_, caption, _, _) =>
            { reported = caption == "保存配置"; return MessageBoxResult.OK; }));
        Close(inaccessible);
        Check(reported && Directory.Exists(blocked), "an unwritable settings target reports failure and still closes safely");
        File.WriteAllText(Path.Combine(directory, "settings-test.txt"), "PASS: restart, layout, rates, themes, detection, maximization, defaults and I/O failure.\n");
        Console.WriteLine("SETTINGS CHECKS PASSED");

        MainWindow Open(Backend backend, string settingsPath)
        {
            var window = new MainWindow(hardwareEnabled: false, backends: [backend], settingsPath: settingsPath);
            window.ShowActivated = window.WindowState == WindowState.Maximized;
            Field(window, "_catalog").SetValue(window, catalog);
            Field(window, "_catalogWriteTimeUtc").SetValue(window, File.GetLastWriteTimeUtc(catalog.FilePath));
            window.Show();
            Pump(window);
            foreach (string timer in new[] { "_catalogTimer", "_discoveryTimer" })
                ((DispatcherTimer)Field(window, timer).GetValue(window)!).Stop();
            return window;
        }
        static void Close(MainWindow window)
        {
            Field(window, "_hardwareEnabled").SetValue(window, false);
            window.Close();
            Pump(window);
            Check(!window.IsVisible && (bool)Field(window, "_closeApproved").GetValue(window)!, "normal shutdown completes");
        }
        static void Connect(MainWindow window, Backend backend)
        {
            Wait(((ProgrammerManager)Field(window, "_programmers").GetValue(window)!).ConnectAsync(backend.Device), window);
            Field(window, "_hardwareEnabled").SetValue(window, true);
            Refresh(window);
        }
        static void Refresh(MainWindow window) => window.GetType().GetMethod("RefreshFrequencyMenus", Private)!.Invoke(window, null);
        static void SelectRate(MainWindow window, string name, int hertz)
            => ((MenuItem)window.FindName(name)).Items.Cast<MenuItem>().Single(item => ((ProgrammerFrequency)item.Tag).Hertz == hertz)
                .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        static int SelectedRate(MainWindow window, string name)
            => ((ProgrammerFrequency)((MenuItem)window.FindName(name)).Items.Cast<MenuItem>().Single(item => item.IsChecked).Tag).Hertz;
        static double LogFraction(MainWindow window)
        {
            double work = ((RowDefinition)window.FindName("WorkAreaRow")).ActualHeight;
            double log = ((RowDefinition)window.FindName("LogPaneRow")).ActualHeight;
            return log / (work + log);
        }
    }
}
