using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Xml.Linq;
using FlashProgrammer.App;
using FlashProgrammer.Chips;
using FlashProgrammer.Core.Programmers;
using Wpf.Ui.Appearance;

internal static class SregEditorChecks
{
    private const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance;
    private static readonly Type EditorType = typeof(MainWindow).Assembly.GetType("FlashProgrammer.App.NorStatusEditorWindow")!;
    private static int checks;

    internal static int Run(string root, string output, ChipCatalog catalog)
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        XNamespace ns = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XElement dictionary = XDocument.Load(Path.Combine(root, "src/FlashProgrammer.App/App.xaml"))
            .Descendants(ns + "ResourceDictionary").First();
        dictionary.SetAttributeValue(XNamespace.Xmlns + "ui", "http://schemas.lepo.co/wpfui/2022/xaml");
        dictionary.SetAttributeValue(XNamespace.Xmlns + "x", "http://schemas.microsoft.com/winfx/2006/xaml");
        app.Resources = (ResourceDictionary)XamlReader.Parse(dictionary.ToString());
        var main = new MainWindow(hardwareEnabled: false, backends: [], settingsPath: Path.Combine(output, "sreg-settings.json"));
        int exit = 1;
        app.Startup += async (_, _) =>
        {
            try
            {
                typeof(MainWindow).GetField("_catalog", Private)!.SetValue(main, catalog);
                typeof(MainWindow).GetField("_catalogWriteTimeUtc", Private)!.SetValue(main, File.GetLastWriteTimeUtc(Path.Combine(AppContext.BaseDirectory, "chips.json")));
                main.ShowActivated = false; main.Show(); await Idle(main);
                foreach (string timer in new[] { "_catalogTimer", "_discoveryTimer" })
                    ((DispatcherTimer)typeof(MainWindow).GetField(timer, Private)!.GetValue(main)!).Stop();
                ChipEntry chip = catalog.SelectableChips.Single(chip => chip.Model == "W25Q64JVSSIQ");
                NorStatusProfile profile = NorStatusProfile.FromCatalog(catalog, chip);
                Check(chip.StatusRegisters!.Registers.Select(register => register.Name).SequenceEqual(new[] { "SR1", "SR2", "SR3" }),
                    "exact W25Q64JVSSIQ definition has three registers");
                foreach (ChipEntry typed in catalog.SelectableChips.Where(chip => chip.NorStatusEditorProtocol is not null))
                {
                    Check(typed.StatusRegisters!.Registers.Select(register => (register.Index, register.Name, register.ReadCommand,
                            register.ReadOnlyMask, register.EditableMask, register.OneTimeMask))
                        .SequenceEqual(typed.NorStatusEditorProtocol!.Registers.Select(register => (register.Index, register.Name,
                            register.ReadOpcode.ToString("X2"), (byte?)register.ReadOnlyMask, (byte?)register.EditableMask, (byte?)register.OneTimeMask))),
                        typed.Model + " definition and editor use matching register layouts");
                }
                CheckInvalidDefinition(root, chip.Key);
                NorStatusSnapshot snapshot = new(0x18, 0x42, 0x60);
                int writes = 0;
                var logs = new List<string>();
                string confirmation = "";
                Window Editor(Func<bool, CancellationToken, Task<NorStatusSnapshot>>? read = null,
                    Func<NorStatusSnapshot, NorStatusSnapshot, bool, CancellationToken, Task<NorStatusSnapshot>>? write = null)
                    => (Window)Activator.CreateInstance(EditorType, [profile, chip.Model,
                        read ?? ((_, _) => Task.FromResult(snapshot)),
                        write ?? ((expected, desired, _, _) =>
                        {
                            Check(expected == snapshot && desired == new NorStatusSnapshot(0, 2, 0x60),
                                "write changes BP/CMP while preserving SR3");
                            writes++; snapshot = desired; return Task.FromResult(desired);
                        }), new Action<string>(logs.Add), new Func<string, bool>(text => { confirmation = text; return true; }), null])!;

                var editor = Editor();
                editor.ShowActivated = false; editor.Show(); await Idle(editor);
                TextBox Hex(int index) => (TextBox)Call(editor, "RegisterHexForTest", index)!;
                Button WriteButton() => (Button)EditorType.GetProperty("WriteButtonForTest", Private)!.GetValue(editor)!;
                RadioButton One(int index, byte mask) => ((ValueTuple<RadioButton, RadioButton>)Call(editor, "BitOptionsForTest", index, mask)!).Item2;
                Check(!WriteButton().IsEnabled, "unread snapshot cannot be written");
                One(0, 4).IsChecked = true;
                Check(Hex(0).Text == "04" && !WriteButton().IsEnabled, "bit edits update HEX before reading without permitting writes");
                Hex(0).Text = "18";
                Check(One(0, 8).IsChecked == true && One(0, 16).IsChecked == true && One(0, 4).IsChecked == false,
                    "HEX edits update bit selections before reading");
                await (Task)Call(editor, "ReadForTestAsync")!;
                Check(Hex(2).Text == "60" && One(2, 0x40).IsChecked == true && !One(2, 0x40).IsEnabled && WriteButton().IsEnabled,
                    "read updates SR3 and preserves write permissions");
                Hex(0).Text = "98";
                Check(One(0, 0x80).IsChecked == true && !WriteButton().IsEnabled,
                    "HEX reflects immutable bit edits and rejects writing them");
                One(0, 4).IsChecked = true;
                Check(Hex(0).Text == "9C" && !WriteButton().IsEnabled && One(0, 0x80).IsChecked == true,
                    "bit edits keep HEX consistent with immutable displayed bits and retain write validation");
                Hex(0).Text = "G0";
                Check(!WriteButton().IsEnabled, "invalid HEX disables writing");
                Hex(0).Text = "00"; Hex(1).Text = "02";
                Check(!One(0, 8).IsChecked!.Value && !One(1, 0x40).IsChecked!.Value && WriteButton().IsEnabled,
                    "valid HEX edits synchronize BP/CMP and enable writing");
                await (Task)Call(editor, "WriteForTestAsync")!;
                Check(writes == 1 && Hex(0).Text == "00" && Hex(1).Text == "02" && Hex(2).Text == "60" &&
                    confirmation.Contains("SR3=01100000 (60)") && logs.Last().Contains("SR3=01100000 (60)"),
                    "confirmation and verified readback retain all three registers");

                double defaultWidth = editor.Width;
                foreach (ApplicationTheme theme in new[] { ApplicationTheme.Light, ApplicationTheme.Dark })
                {
                    ApplicationThemeManager.Apply(theme);
                    foreach (double width in new[] { defaultWidth, editor.MinWidth })
                    {
                        editor.Width = width; await Idle(editor);
                        CheckLayout(editor, 3);
                    }
                    Capture(editor, Path.Combine(output, $"sreg-editor-{theme}.png"));
                }
                foreach (string model in new[] { "MX25L3205", "GD25Q80C" })
                {
                    ChipEntry other = catalog.SelectableChips.First(chip => chip.Model == model);
                    NorStatusProfile otherProfile = NorStatusProfile.FromCatalog(catalog, other);
                    var otherEditor = (Window)Activator.CreateInstance(EditorType, [otherProfile, other.Model,
                        new Func<bool, CancellationToken, Task<NorStatusSnapshot>>((_, _) => Task.FromResult(snapshot)),
                        new Func<NorStatusSnapshot, NorStatusSnapshot, bool, CancellationToken, Task<NorStatusSnapshot>>((_, value, _, _) => Task.FromResult(value)),
                        new Action<string>(_ => { }), new Func<string, bool>(_ => true), null])!;
                    otherEditor.ShowActivated = false; otherEditor.Show(); await Idle(otherEditor);
                    CheckLayout(otherEditor, otherProfile.Registers.Count);
                    otherEditor.Close();
                }

                var definition = (Window)typeof(MainWindow).GetMethod("CreateStatusDefinitionWindow", Private)!.Invoke(main, [chip])!;
                definition.ShowActivated = false; definition.Show(); await Idle(definition);
                Check(Descendants<TextBlock>(definition).Count(text => text.Text.StartsWith("SR") && text.Text.Contains("读")) == 3 &&
                    Descendants<TextBlock>(definition).Any(text => text.Text == "SRP") && Descendants<TextBlock>(definition).Any(text => text.Text == "WPS"),
                    "definition window includes SR1/SR2/SR3 and exact-model fields");
                Capture(definition, Path.Combine(output, "sreg-definition.png")); definition.Close();

                bool closed = false; editor.Closed += (_, _) => closed = true;
                Click((Button)EditorType.GetProperty("CancelButtonForTest", Private)!.GetValue(editor)!); await Idle(editor);
                Check(closed, "idle cancel closes the editor through button automation");

                foreach (bool writing in new[] { false, true })
                {
                    var pending = new TaskCompletionSource<NorStatusSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
                    Task<NorStatusSnapshot> Pending(CancellationToken token) { token.Register(() => pending.TrySetCanceled(token)); return pending.Task; }
                    Window cancelEditor = writing ? Editor(write: (_, _, _, token) => Pending(token)) : Editor((_, token) => Pending(token));
                    cancelEditor.ShowActivated = false; cancelEditor.Show(); await Idle(cancelEditor);
                    if (writing)
                    {
                        await (Task)Call(cancelEditor, "ReadForTestAsync")!;
                        ((TextBox)Call(cancelEditor, "RegisterHexForTest", 0)!).Text = "04";
                    }
                    Task operation = (Task)Call(cancelEditor, writing ? "WriteForTestAsync" : "ReadForTestAsync")!;
                    Click((Button)EditorType.GetProperty("CancelButtonForTest", Private)!.GetValue(cancelEditor)!);
                    await operation.WaitAsync(TimeSpan.FromSeconds(5));
                    Check(cancelEditor.IsVisible && !((Button)EditorType.GetProperty("WriteButtonForTest", Private)!.GetValue(cancelEditor)!).IsEnabled,
                        "cancel stops " + (writing ? "writing" : "reading") + " and invalidates the snapshot");
                    cancelEditor.Close();
                }
                Console.WriteLine($"SREG EDITOR CHECKS PASSED: {checks}"); exit = 0;
            }
            catch (Exception error) { Console.Error.WriteLine(error); }
            finally { foreach (Window window in app.Windows.Cast<Window>().ToArray()) window.Close(); app.Shutdown(exit); }
        };
        app.Run(); return exit;
    }

    private static void CheckInvalidDefinition(string root, string key)
    {
        JsonNode data = JsonNode.Parse(File.ReadAllText(Path.Combine(root, "chips.json")))!;
        JsonNode chip = data["chips"]!.AsArray().Single(chip => chip!["key"]!.GetValue<string>() == key)!;
        chip["statusRegisters"]!["registers"]!.AsArray().RemoveAt(2);
        using JsonDocument document = JsonDocument.Parse(data.ToJsonString());
        try
        {
            typeof(ChipCatalog).Assembly.GetType("FlashProgrammer.Chips.CatalogValidator")!
                .GetMethod("Validate", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [document.RootElement]);
        }
        catch (TargetInvocationException error) when (error.InnerException is InvalidDataException)
        { Check(true, "mismatched definition and editor register counts are rejected"); return; }
        throw new Exception("Mismatched register definitions were accepted.");
    }

    private static object? Call(object target, string name, params object[] values) => EditorType.GetMethod(name, Private)!.Invoke(target, values);
    private static void CheckLayout(Window editor, int count)
    {
        var scroll = Descendants<ScrollViewer>(editor).First();
        var groups = ((System.Windows.Controls.Primitives.UniformGrid)scroll.Content).Children.OfType<Border>().ToArray();
        Check(groups.Length == count && groups.Zip(groups.Skip(1)).All(pair =>
            Math.Abs(pair.First.TranslatePoint(new Point(), editor).Y - pair.Second.TranslatePoint(new Point(), editor).Y) < 1 &&
            pair.First.TranslatePoint(new Point(), editor).X + pair.First.ActualWidth <= pair.Second.TranslatePoint(new Point(), editor).X),
            $"{count} register groups are displayed side by side");
        Check(scroll.ScrollableHeight == 0 && scroll.ScrollableWidth == 0, "all register groups fit without scrolling");
        foreach (Border group in groups)
        {
            var rows = ((StackPanel)group.Child).Children.OfType<DockPanel>().Skip(1).ToArray();
            Check(rows.Length == 8 && rows.Zip(rows.Skip(1)).All(pair =>
                pair.First.TranslatePoint(new Point(), group).Y + pair.First.ActualHeight <= pair.Second.TranslatePoint(new Point(), group).Y),
                "eight bit rows are vertically separated");
            Check(Descendants<RadioButton>(group).All(option => option.ActualWidth > 0 &&
                option.TranslatePoint(new Point(), group).X + option.ActualWidth <= group.ActualWidth), "bit options fit inside their register group");
        }
    }
    private static Task Idle(Window window) => window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle).Task;
    private static void Click(Button button) => ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)!).Invoke();
    private static void Check(bool condition, string label) { if (!condition) throw new Exception(label); checks++; Console.WriteLine("PASS: " + label); }
    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match) yield return match;
            foreach (T descendant in Descendants<T>(child)) yield return descendant;
        }
    }
    private static void Capture(Window window, string path)
    {
        var image = new RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        image.Render(window); var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(image));
        using var file = File.Create(path); encoder.Save(file);
    }
}
