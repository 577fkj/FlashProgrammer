using System.Windows;
using System.IO;
using FlashProgrammer.Devices;

namespace FlashProgrammer.App;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        bool uiSelfTest = e.Args is ["--ui-self-test", _] &&
            !string.IsNullOrWhiteSpace(e.Args[1]);
        bool offline = e.Args is ["--offline"];
        bool uiHardwareReadTest = e.Args is ["--ui-hardware-read-test", _] &&
            !string.IsNullOrWhiteSpace(e.Args[1]);
        if (e.Args.Length != 0 && !offline && !uiSelfTest && !uiHardwareReadTest)
        {
            Console.Error.WriteLine("Usage: FlashProgrammer [--offline | --ui-self-test <directory> | --ui-hardware-read-test <new-directory>]");
            Shutdown(2);
            return;
        }
        if (uiHardwareReadTest && (Directory.Exists(e.Args[1]) || File.Exists(e.Args[1])))
        {
            Console.Error.WriteLine("Hardware read check requires a new result directory.");
            Shutdown(2);
            return;
        }
        var window = new MainWindow(hardwareEnabled: !offline && !uiSelfTest,
            backends: uiHardwareReadTest ? [new Ch347Backend()] : null,
            settingsPath: uiSelfTest || uiHardwareReadTest ? null : AppSettings.DefaultPath);
        MainWindow = window;
        if (uiSelfTest)
        {
            window.ShowActivated = false;
            window.Loaded += async (_, _) => await window.RunSelfTestAsync(e.Args[1]);
        }
        else if (uiHardwareReadTest)
            window.Loaded += async (_, _) => await window.RunHardwareReadCheckAsync(e.Args[1]);
        window.Show();
    }
}
