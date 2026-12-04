using System.Collections;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Xml.Linq;
using FlashProgrammer.App;
using FlashProgrammer.Chips;
using FlashProgrammer.Core.Programmers;
using FlashProgrammer.Devices;

internal static class ErrorLogChecks
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    internal static int Run(string root, string output, ChipCatalog catalog)
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        XElement dictionary = XDocument.Load(Path.Combine(root, "src/FlashProgrammer.App/App.xaml"))
            .Descendants(XName.Get("ResourceDictionary", "http://schemas.microsoft.com/winfx/2006/xaml/presentation")).First();
        dictionary.SetAttributeValue(XNamespace.Xmlns + "ui", "http://schemas.lepo.co/wpfui/2022/xaml");
        dictionary.SetAttributeValue(XNamespace.Xmlns + "x", "http://schemas.microsoft.com/winfx/2006/xaml");
        app.Resources = (ResourceDictionary)XamlReader.Parse(dictionary.ToString());
        var backend = (IProgrammerBackend)Activator.CreateInstance(typeof(MainWindow).GetNestedType("UiCheckBackend", BindingFlags.NonPublic)!)!;
        var main = new MainWindow(hardwareEnabled: false, backends: [backend], settingsPath: Path.Combine(output, "log-settings.json"))
            { ShowActivated = false };
        Set(main, "_catalog", catalog);
        Set(main, "_catalogWriteTimeUtc", File.GetLastWriteTimeUtc(Path.Combine(AppContext.BaseDirectory, "chips.json")));
        var dialogs = new List<string>();
        Set(main, "_messageBoxOverride", (Func<string, string, MessageBoxButton, MessageBoxImage, MessageBoxResult>)
            ((text, _, _, _) => { dialogs.Add(text); return MessageBoxResult.OK; }));
        int checks = 0, exit = 1;
        void Check(bool condition, string label)
        {
            if (!condition) throw new InvalidOperationException(label);
            checks++;
        }
        main.Loaded += async (_, _) =>
        {
            try
            {
                ((DispatcherTimer)Get(main, "_catalogTimer")!).Stop();
                var log = (RichTextBox)main.FindName("LogTextBox");
                async Task<bool> Fail(Exception error, bool synchronous = false)
                {
                    Func<CancellationToken, Task> action = synchronous ? _ => throw error : _ => Task.FromException(error);
                    return await (Task<bool>)Call(main, "ExecuteAsync", "I2C 传输中…", action, false)!;
                }
                foreach (string operation in new[] { "write", "read", "transaction", "scan 0x50", "probe 0x50" })
                {
                    Check(!await Fail(new IOException($"CH347StreamI2C_RetACK({operation})(0) failed (auxiliary LastError=0)."), operation == "write"),
                        operation + " failure returns false");
                    Check(dialogs.Count == 0 && IsNoResponse(log), operation + " failure writes red no-response text without a dialog");
                    Check(!(bool)Get(main, "_busy")! && ((Button)main.FindName("CancelButton")).IsEnabled == false,
                        operation + " failure restores UI state");
                }
                Check(!await Fail(new I2cEepromReadException("EEPROM read stopped", 0, 0,
                    new IOException("CH347StreamI2C_RetACK(read) acknowledged 0 of 3 transmitted bytes."))) &&
                    dialogs.Count == 0 && IsNoResponse(log), "wrapped EEPROM errors use the same display");
                await Fail(new IOException("CH347I2C_Set(0) failed (auxiliary LastError=5)."));
                Check(dialogs.Count == 1 && dialogs[0].StartsWith("CH347I2C_Set", StringComparison.Ordinal), "setup failures retain the error dialog");

                var manager = (ProgrammerManager)Get(main, "_programmers")!;
                var device = new ProgrammerDevice(backend.Id, 0, "fake-i2c", "Fake I2C", ProgrammerFunctions.I2c, true, "");
                ProgrammerConnection session = await manager.ConnectAsync(device);
                backend.GetType().GetProperty("NackI2cTransaction")!.SetValue(backend, true);
                byte[] data = await (Task<byte[]>)Call(main, "ExecuteI2cDebugAsync", session.SessionId, (byte)0x50,
                    new byte[] { 0 }, 2, CancellationToken.None)!;
                Check(data.Length == 0 && IsNoResponse(log) && dialogs.Count == 1 &&
                    ((TextBlock)main.FindName("I2cAckOutput")).Text.StartsWith("NACK", StringComparison.Ordinal),
                    "transaction NACK preserves ACK counts and logs no response");
                await manager.DisconnectAsync();

                Paragraph red = (Paragraph)log.Document.Blocks.LastBlock;
                Call(main, "Log", "传输完成", true, false);
                Check(red.Foreground is SolidColorBrush { Color: var redColor } && redColor == Colors.Red &&
                    log.Document.Blocks.LastBlock.ReadLocalValue(TextElement.ForegroundProperty) == DependencyProperty.UnsetValue,
                    "subsequent normal logs do not change error color or inherit red");
                foreach (string theme in new[] { "LightThemeItem", "DarkThemeItem" })
                {
                    ((MenuItem)main.FindName(theme)).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                    await main.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                    Check(red.Foreground is SolidColorBrush brush && brush.Color == Colors.Red, theme + " preserves error red");
                    Capture((FrameworkElement)main.FindName("LogPane"), Path.Combine(output, theme + "-log.png"));
                }
                for (int i = 0; i < 305; i++) Call(main, "Log", "日志 " + i, false, i == 304);
                string[] entries = ((IEnumerable)Get(main, "_logs")!).Cast<string>().ToArray();
                string text = new TextRange(log.Document.ContentStart, log.Document.ContentEnd).Text;
                Check(entries.Length == 300 && log.Document.Blocks.Count == 300 &&
                    text.TrimEnd('\r', '\n') == string.Join(Environment.NewLine, entries), "selectable log preserves the 300-entry limit and plain text");
                log.SelectAll();
                Check(log.IsReadOnly && log.Selection.Text == text, "read-only log supports selecting all text for copying");
                File.WriteAllText(Path.Combine(output, "error-log-test.txt"), $"PASS: {checks} checks\n");
                exit = 0;
            }
            catch (Exception error)
            {
                File.WriteAllText(Path.Combine(output, "error-log-test.txt"), error.ToString());
                Console.Error.WriteLine(error);
            }
            finally
            {
                await ((ProgrammerManager)Get(main, "_programmers")!).DisposeAsync();
                ((DispatcherTimer)Get(main, "_catalogTimer")!).Stop();
                Set(main, "_closeApproved", true);
                app.Shutdown(exit);
            }
        };
        return app.Run(main);
    }

    private static bool IsNoResponse(RichTextBox log) => log.Document.Blocks.LastBlock is Paragraph paragraph &&
        new TextRange(paragraph.ContentStart, paragraph.ContentEnd).Text.EndsWith("  芯片无响应", StringComparison.Ordinal) &&
        paragraph.Foreground is SolidColorBrush brush && brush.Color == Colors.Red;
    private static object? Get(object target, string name) => target.GetType().GetField(name, Private)!.GetValue(target);
    private static void Set(object target, string name, object? value) => target.GetType().GetField(name, Private)!.SetValue(target, value);
    private static object? Call(object target, string name, params object?[] values) => target.GetType().GetMethod(name, Private)!.Invoke(target, values);
    private static void Capture(FrameworkElement element, string path)
    {
        element.UpdateLayout();
        var image = new RenderTargetBitmap((int)element.ActualWidth, (int)element.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        var visual = new DrawingVisual();
        using (DrawingContext drawing = visual.RenderOpen())
            drawing.DrawRectangle(new VisualBrush(element), null, new Rect(element.RenderSize));
        image.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var file = File.Create(path);
        encoder.Save(file);
    }
}
