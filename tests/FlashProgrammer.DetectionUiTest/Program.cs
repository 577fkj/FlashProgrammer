using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Xml.Linq;
using FlashProgrammer.App;
using FlashProgrammer.Chips;
using FlashProgrammer.Core.Programmers;
using FlashProgrammer.Devices;
using Wpf.Ui.Appearance;

internal static partial class Program
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    [STAThread]
    public static int Main(string[] args)
    {
        bool catalogOnly = args is ["--catalog", _];
        bool statusReconnectOnly = args is ["--status-reconnect", _];
        bool connectionSelectionOnly = args is ["--connection-selection", _];
        bool programFlowOnly = args is ["--program-flow", _];
        bool nandControlsOnly = args is ["--nand-controls", _];
        string directory = Path.GetFullPath(statusReconnectOnly || nandControlsOnly || programFlowOnly || connectionSelectionOnly || catalogOnly ? args[1] : args.Single());
        Directory.CreateDirectory(directory);
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        XElement resources = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "App.resources.xaml"))
            .Descendants(XName.Get("ResourceDictionary", "http://schemas.microsoft.com/winfx/2006/xaml/presentation")).First();
        resources.SetAttributeValue(XNamespace.Xmlns + "ui", "http://schemas.lepo.co/wpfui/2022/xaml");
        app.Resources = (ResourceDictionary)System.Windows.Markup.XamlReader.Parse(resources.ToString());
        var backend = new Backend();
        var main = new MainWindow(hardwareEnabled: false, backends: [backend],
            settingsPath: programFlowOnly ? Path.Combine(directory, $"program-flow-{Guid.NewGuid():N}.json") : null);
        try
        {
            // Construct the catalog directly so this focused UI check only parses the supplied metadata.
            string catalogPath = Path.Combine(AppContext.BaseDirectory, "chips.json");
            JsonNode root = JsonNode.Parse(File.ReadAllBytes(catalogPath))!;
            using JsonDocument json = JsonDocument.Parse(root.ToJsonString());
            var lengths = (Dictionary<string, int>)typeof(ChipCatalog).Assembly.GetType("FlashProgrammer.Chips.CatalogValidator")!
                .GetMethod("Validate", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [json.RootElement])!;
            var catalog = (ChipCatalog)typeof(ChipCatalog).GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).Single()
                .Invoke([catalogPath, nandControlsOnly || programFlowOnly ? new string('0', 64) : string.Empty, json.RootElement, lengths]);
            IReadOnlyList<ChipEntry> catalogChips = catalog.SelectableChips;
            ConstructorInfo imported = typeof(ChipEntry).GetConstructors(Private).Single(constructor => constructor.GetParameters().Length == 9);
            var selectable = (programFlowOnly ? catalog.SelectableChips : catalog.Chips).ToList();
            foreach (var spec in new[] { ("24C01", "1", 128L), ("24C02", "1", 256L), ("24C04", "2", 512L),
                ("24C08", "3", 1024L), ("24C16", "4", 2048L), ("24C32", "5", 4096L), ("24C64", "5", 8192L),
                ("24C128", "5", 16384L), ("24C256", "5", 32768L), ("24C512", "5", 65536L) })
            {
                int banks = spec.Item3 is >= 512 and <= 2048 ? System.Numerics.BitOperations.Log2((ulong)spec.Item3) - 8 : 0;
                var protocol = new I2cEepromChipProtocol(0x50, spec.Item3 >= 4096 ? 2 : 1,
                    banks > 0 ? 8 : System.Numerics.BitOperations.Log2((ulong)spec.Item3), banks, 3 - banks, "ack-poll", 10, true);
                selectable.Add((ChipEntry)imported.Invoke(["ui-" + spec.Item1, "Generic", spec.Item1, "I2C_EEPROM", "", spec.Item3, 1L, 3300, protocol]));
            }
            foreach (var spec in new[] { ("AVR", "ATmega328P", "1E950F"), ("MCU", "N76E003", "DA5036"),
                ("SPI_EC", "KB9012", "9012"), ("SPI_NOR", "NOR alias", "EF4017") })
                selectable.Add((ChipEntry)imported.Invoke(["ui-" + spec.Item2, "Test", spec.Item2, spec.Item1, spec.Item3, 32768L, 1L, 3300, null]));
            typeof(ChipCatalog).GetField("<SelectableChips>k__BackingField", Private)!.SetValue(catalog, selectable.AsReadOnly());
            Field(main, "_catalog").SetValue(main, catalog);
            Field(main, "_catalogWriteTimeUtc").SetValue(main, File.GetLastWriteTimeUtc(catalogPath));
            main.ShowActivated = false;
            int testResult = 1;
            app.Startup += (_, _) => { main.Show(); BeginTest(); };
            app.Run();
            return testResult;

            void BeginTest()
            {
                try
                {
                    Pump(main);
                    foreach (string name in new[] { "_catalogTimer", "_discoveryTimer" })
                        ((DispatcherTimer)Field(main, name).GetValue(main)!).Stop();
                    if (statusReconnectOnly)
                    {
                        typeof(ChipCatalog).GetField("<SelectableChips>k__BackingField", Private)!.SetValue(catalog, catalogChips);
                        main.GetType().GetMethod("RefreshChipTypes", Private)!.Invoke(main, null);
                        main.GetType().GetMethod("RefreshChipSelection", Private)!.Invoke(main, null);
                        CheckStatusReconnect(main, catalog, backend);
                        Console.WriteLine("STATUS AND RECONNECTION CHECKS PASSED");
                        testResult = 0;
                        return;
                    }
                    if (nandControlsOnly)
                    {
                        CheckNandControls(main, catalog, backend, directory);
                        Console.WriteLine("NAND CONTROLS CHECKS PASSED");
                        testResult = 0;
                        return;
                    }
                    if (programFlowOnly)
                    {
                        CheckProgramFlow(main, catalog, backend, directory);
                        Console.WriteLine("PROGRAM FLOW AND SREG CHECKS PASSED");
                        testResult = 0;
                        return;
                    }
                    if (catalogOnly)
                    {
                        typeof(ChipCatalog).GetField("<SelectableChips>k__BackingField", Private)!.SetValue(catalog, catalogChips);
                        main.GetType().GetMethod("RefreshChipTypes", Private)!.Invoke(main, null);
                        main.GetType().GetMethod("RefreshChipSelection", Private)!.Invoke(main, null);
                        CheckCatalogSelection(main, catalog, directory);
                        Console.WriteLine("CATALOG UI CHECKS PASSED");
                        testResult = 0;
                        return;
                    }
                    if (connectionSelectionOnly)
                    {
                        CheckConnectionSelection(main, catalog, backend);
                        Console.WriteLine("CONNECTION AND CHIP SELECTION CHECKS PASSED");
                        testResult = 0;
                        return;
                    }
                    CheckThemes();
                    var menu = (Menu)main.FindName("MainMenu");
                    var options = (MenuItem)main.FindName("DetectionOptionsItem");
                    var optionsMenu = (MenuItem)main.FindName("OptionsMenu");
                    var i2cMenu = (MenuItem)main.FindName("I2cFrequencyMenu");
                    var spiMenu = (MenuItem)main.FindName("SpiFrequencyMenu");
                    var diagnostics = (MenuItem)main.FindName("DiagnosticsMenuItem");
                    Check(menu.Items.Contains(optionsMenu) && optionsMenu.Header as string == "选项(_O)" &&
                        optionsMenu.Items.Cast<MenuItem>().SequenceEqual(new[] { i2cMenu, spiMenu, options, diagnostics }) &&
                        options.Header as string == "检测选项" && options.Items.Count == 0 &&
                        diagnostics.Header as string == "设备诊断" && !diagnostics.IsEnabled,
                        "options menu contains frequency, detection and device diagnostic settings in order");
                    Check(!i2cMenu.IsEnabled && !spiMenu.IsEnabled && i2cMenu.Items.Count == 0 && spiMenu.Items.Count == 0,
                        "disconnected frequency menus contain no unsupported frequencies");
                    Check(main.FindName("MicrowireCsInput") is null && main.FindName("MicrowireClockInput") is null &&
                        main.FindName("MicrowireDiInput") is null && main.FindName("MicrowireDoInput") is null,
                        "Microwire has no editable GPIO configuration");

                    Dialog(false, checks =>
                    {
                        Check(checks.Count == 9, "all nine detection options are present");
                        Check(checks.Where(check => check.IsChecked == true).Select(check => check.Content as string)
                            .SequenceEqual(new[] { "I2C 被动检测", "Microwire 被动检测", "EEPROM 被动检测", "AVR 检测" }),
                            "passive detection and AVR detection are enabled by default");
                        Capture(main.OwnedWindows.Cast<Window>().Single(), Path.Combine(directory, "detection-options.png"));
                        foreach (CheckBox check in checks) check.IsChecked = true;
                    });
                    Check(Convert.ToInt32(Field(main, "_detectionOptions").GetValue(main)) == 149, "cancel retains prior options");
                    Dialog(true, checks => { foreach (CheckBox check in checks) check.IsChecked = false; });
                    Check(Convert.ToInt32(Field(main, "_detectionOptions").GetValue(main)) == 0, "confirm applies unchecked options");
                    Dialog(false, checks => Check(checks.All(check => check.IsChecked == false), "reopened dialog retains confirmed options"));
                    Check(backend.Probes == 0, "opening and editing options performs no bus transfers");

                    var manager = (ProgrammerManager)Field(main, "_programmers").GetValue(main)!;
                    Wait(manager.ConnectAsync(backend.Device), main);
                    Field(main, "_hardwareEnabled").SetValue(main, true);
                    RefreshFrequencies();
                    Check(i2cMenu.Items.Cast<MenuItem>().Select(item => item.Header as string)
                        .SequenceEqual(new[] { "750 kHz", "400 kHz", "100 kHz", "20 kHz" }), "I2C menu uses the device's actual supported rates");
                    Check(spiMenu.Items.Cast<MenuItem>().Select(item => item.Header as string)
                        .SequenceEqual(new[] { "60 MHz", "30 MHz", "15 MHz", "7.5 MHz", "3.75 MHz", "1.875 MHz", "937.5 kHz", "468.75 kHz" }),
                        "SPI menu displays all eight CH347 rates in descending order");
                    Check(i2cMenu.Items.Cast<MenuItem>().Single(item => item.IsChecked).Tag is ProgrammerFrequency { Hertz: 100_000 } &&
                        spiMenu.Items.Cast<MenuItem>().Single(item => item.IsChecked).Tag is ProgrammerFrequency { Hertz: 60_000_000 },
                        "initial device connection selects 100 kHz I2C and maximum SPI speed");
                    CheckEditorZoom();
                    int beforeFrequencyEditing = backend.Transfers;
                    SelectFrequency(i2cMenu, 20_000);
                    SelectFrequency(spiMenu, 937_500);
                    SelectFrequency(spiMenu, 937_500);
                    Check(i2cMenu.Items.Cast<MenuItem>().Count(item => item.IsChecked) == 1 &&
                        spiMenu.Items.Cast<MenuItem>().Count(item => item.IsChecked) == 1 && backend.Transfers == beforeFrequencyEditing,
                        "frequency selection is exclusive and changing settings performs no I/O");
                    Field(main, "_busy").SetValue(main, true); RefreshFrequencies();
                    Check(!i2cMenu.IsEnabled && !spiMenu.IsEnabled, "frequency changes are unavailable during operations");
                    Field(main, "_busy").SetValue(main, false);
                    backend.I2cFrequencies = [new(100_000, 1)]; backend.SpiFrequencies = [];
                    RefreshFrequencies();
                    Check(i2cMenu.Items.Count == 1 && ((MenuItem)i2cMenu.Items[0]).IsChecked &&
                        !spiMenu.IsEnabled && spiMenu.Items.Count == 0, "changing device capabilities removes unsupported rates and selects an available rate");
                    backend.SpiFrequencies = [new(15_000_000, 2), new(30_000_000, 1), new(7_500_000, 3)];
                    RefreshFrequencies();
                    Check(spiMenu.Items.Cast<MenuItem>().Single(item => item.IsChecked).Tag is ProgrammerFrequency { Hertz: 30_000_000 },
                        "unsupported SPI selection switches to the highest available frequency regardless of list order");
                    Wait(manager.DisconnectAsync(), main); RefreshFrequencies();
                    Check(i2cMenu.Items.Count == 0 && spiMenu.Items.Count == 0, "disconnect clears device frequency choices");
                    Wait(manager.ConnectAsync(backend.Device with { CapabilitiesKnown = false }), main); RefreshFrequencies();
                    Check(!i2cMenu.IsEnabled && !spiMenu.IsEnabled, "unknown capabilities expose no frequency choices");
                    Wait(manager.DisconnectAsync(), main);
                    backend.I2cFrequencies = Backend.I2cClocks; backend.SpiFrequencies = Backend.SpiClocks;
                    Wait(manager.ConnectAsync(backend.Device), main); RefreshFrequencies();
                    SelectFrequency(i2cMenu, 20_000); SelectFrequency(spiMenu, 937_500);
                    CheckFrequencyProfiles();
                    var i2cMode = (MenuItem)main.FindName("I2cModeItem");
                    i2cMode.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                    backend.Kind = "I2C EEPROM";
                    Click("I2cReadButton");
                    Check(backend.LastI2cSpeed == I2cSpeed.KHz20, "I2C debugging uses the menu selection");
                    ((MenuItem)main.FindName("SpiModeItem")).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                    ((ComboBox)main.FindName("SpiKindList")).SelectedIndex = 2;
                    ((TextBox)main.FindName("SpiOutputInput")).Text = "05";
                    Click("SpiExecuteButton");
                    Check(backend.LastSpiClock == 6, "SPI debugging uses the menu selection");
                    ((MenuItem)main.FindName("ProgrammerModeItem")).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                    backend.Probes = 0;
                    optionsMenu.IsSubmenuOpen = true; WaitForMenu();
                    Capture((FrameworkElement)PresentationSource.FromVisual(i2cMenu).RootVisual,
                        Path.Combine(directory, "options-menu.png"));
                    spiMenu.IsSubmenuOpen = true; WaitForMenu();
                    Capture((FrameworkElement)PresentationSource.FromVisual((MenuItem)spiMenu.Items[0]).RootVisual,
                        Path.Combine(directory, "spi-frequency-menu.png"));
                    spiMenu.IsSubmenuOpen = false;
                    i2cMenu.IsSubmenuOpen = true; WaitForMenu();
                    Capture((FrameworkElement)PresentationSource.FromVisual((MenuItem)i2cMenu.Items[0]).RootVisual,
                        Path.Combine(directory, "i2c-frequency-menu.png"));
                    optionsMenu.IsSubmenuOpen = false;
                    var buses = (ComboBox)main.FindName("BusList");
                    var chips = (ComboBox)main.FindName("ChipList");
                    var offered = new List<ChipEntry[]>();
                    int messages = 0;
                    Field(main, "_chipSelectionOverride").SetValue(main, new Func<IReadOnlyList<ChipEntry>, ChipEntry?>(matches =>
                    { offered.Add(matches.ToArray()); return matches.FirstOrDefault(chip => !chip.IsImported) ?? matches.FirstOrDefault(); }));
                    Field(main, "_messageBoxOverride").SetValue(main,
                        new Func<string, string, MessageBoxButton, MessageBoxImage, MessageBoxResult>((_, _, _, _) => { messages++; return MessageBoxResult.Yes; }));
                    buses.SelectedItem = "SPI NOR";
                    backend.Kind = "I2C EEPROM";
                    ClickDetect();
                    Check(backend.Probes == 0 && buses.SelectedItem as string == "SPI NOR", "disabled optional detection preserves the selection");
                    SetOptions(149);
                    ClickDetect();
                    Check(backend.Probes == 8 && buses.SelectedItem as string == "I2C EEPROM" && chips.SelectedItem is ChipEntry,
                        "I2C ACK offers readable models and retains the selected read profile");
                    Check(offered.Last().Any(chip => chip.Model == "24C02") && offered.Last().All(chip => chip.I2cEepromProtocol is not null),
                        "I2C candidate selection includes standard imported address profiles");
                    DetectWithSelectedChip();
                    int documentsBeforeRead = ((System.Collections.IList)main.GetType().GetProperty("Documents")!.GetValue(main)!).Count;
                    Click("ReadNorButton");
                    Check(backend.LastI2cSpeed == I2cSpeed.KHz20, "I2C EEPROM reading uses the menu selection");
                    Check(((System.Collections.IList)main.GetType().GetProperty("Documents")!.GetValue(main)!).Count == documentsBeforeRead + 1,
                        "detect then toolbar read completes without manually setting a model or address");
                    DiscardCurrent();
                    Check(LogText(main).Contains("I2C EEPROM 地址：", StringComparison.Ordinal),
                        "passive detection displays responding addresses");
                    backend.Kind = "SPI NOR";
                    ClickDetect();
                    Check(buses.SelectedItem as string == "SPI NOR" && chips.SelectedItem is ChipEntry nor && nor.HasExactIdMatch([0xEF, 0x40, 0x17]),
                        "NOR ID switches from I2C and selects a matching model");
                    Check(offered.Last().All(chip => chip.TypeName == "SPI NOR" && chip.HasExactIdMatch([0xEF, 0x40, 0x17])),
                        "ID candidates are restricted to the identified protocol");
                    backend.Kind = "SPI NAND";
                    ClickDetect();
                    Check(buses.SelectedItem as string == "SPI NAND" && chips.SelectedItem is ChipEntry nand && nand.HasExactIdMatch([0xEF, 0xAA, 0x21]),
                        "NAND dummy-byte ID switches independently of the current selection");
                    backend.Kind = "SPI EEPROM"; SetOptions(16);
                    ClickDetect();
                    Check(buses.SelectedItem as string == "SPI EEPROM" && backend.Status == 0x80,
                        "SPI EEPROM switches type and restores the original WEL state");
                    backend.Kind = "Microwire"; SetOptions(4);
                    ClickDetect();
                    Check(buses.SelectedItem as string == "Microwire" && backend.Direction == 0x80 && backend.Data == 0x80,
                        "Microwire switches type and restores GPIO state");
                    foreach (var controller in new[] { ("AVR", 149), ("MCU", 64), ("SPI EC", 256) })
                    {
                        backend.Kind = controller.Item1; SetOptions(controller.Item2);
                        ClickDetect();
                        Check(buses.SelectedItem as string == controller.Item1 && chips.SelectedItem is ChipEntry chip &&
                            chip.HasExactIdMatch(controller.Item1 == "AVR" ? [0x1E, 0x95, 0x0F] : controller.Item1 == "MCU" ? [0xDA, 0x50, 0x36] : [0x90, 0x12]),
                            controller.Item1 + " detection switches type and selects a matching catalog model");
                    }
                    object? previousChip = chips.SelectedItem;
                    backend.Kind = "Unknown"; SetOptions(1 | 16);
                    ClickDetect();
                    Check(buses.SelectedItem as string == "SPI EC" && ReferenceEquals(chips.SelectedItem, previousChip),
                        "unknown responses preserve both type and model");
                    backend.Kind = "Cancelled";
                    ClickDetect();
                    Check(buses.SelectedItem as string == "SPI EC" && ReferenceEquals(chips.SelectedItem, previousChip),
                        "cancelled ID acquisition preserves selection and stops further detection");
                    Check(messages == 0 && main.OwnedWindows.Count == 0, "controller detection uses fixed interfaces without setup or confirmation dialogs");

                    foreach (string removed in new[] { "NandReadAddressInput", "NandReadLengthInput", "EepromProgramAddressInput",
                        "EepromProgramLengthInput", "EepromAddressPinsInput", "EepromProgramPanel", "SerialAddressInput", "SerialLengthInput", "ReadNandButton", "EepromReadButton",
                        "SerialReadButton", "NandProgramButton", "NandLogicalAddressInput", "NandPageCountInput" })
                        Check(main.FindName(removed) is null, "the chip selector contains no memory-range or duplicate operation control: " + removed);
                    foreach (string bus in new[] { "I2C EEPROM", "SPI EEPROM", "Microwire" })
                    {
                        backend.ReadingMemory = true;
                        backend.Kind = bus; buses.SelectedItem = bus;
                        chips.SelectedItem = catalog.Chips.First(chip => chip.TypeName == bus);
                        Click("ReadNorButton");
                        var documents = (System.Collections.IList)main.GetType().GetProperty("Documents")!.GetValue(main)!;
                        object documentTab = ((TabControl)main.FindName("EditorTabs")).SelectedItem;
                        var document = (FlashProgrammer.Core.Documents.BufferDocument)documentTab.GetType().GetProperty("Document")!.GetValue(documentTab)!;
                        Check(document.Length == ((ChipEntry)chips.SelectedItem).CapacityBytes, bus + " toolbar reads the whole chip");
                        Check(ByteAt(document, 0) == 0 && ByteAt(document, document.Length - 1) == (byte)(document.Length - 1),
                            bus + " read contains the first and last chip bytes");
                        int transfers = backend.Transfers;
                        ((CheckBox)main.FindName("ReadOnlyCheck")).IsChecked = true;
                        Click("WriteButton"); Click("EraseButton");
                        Check(backend.Transfers == transfers, "read-only mode blocks modifications through the shared toolbar");
                        ((CheckBox)main.FindName("ReadOnlyCheck")).IsChecked = false;
                        documents.Remove(documentTab); document.Discard(); ((IDisposable)documentTab).Dispose();
                    }
                    foreach (ChipEntry chip in selectable.Where(chip => chip.IsImported && chip.Bus == "I2C_EEPROM"))
                    {
                        backend.Kind = "I2C EEPROM"; buses.SelectedItem = chip.TypeName; chips.SelectedItem = chip;
                        backend.I2cBankBits = chip.I2cEepromProtocol!.BankAddressBits;
                        backend.AckAddress = backend.I2cBankBits == 0 ? (byte)0x53 : (byte)0x50;
                        backend.I2cReads.Clear();
                        Click("ReadNorButton");
                        object tab = ((TabControl)main.FindName("EditorTabs")).SelectedItem;
                        var document = (FlashProgrammer.Core.Documents.BufferDocument)tab.GetType().GetProperty("Document")!.GetValue(tab)!;
                        Check(document.Length == chip.CapacityBytes && ByteAt(document, document.Length - 1) == (byte)(chip.CapacityBytes - 1),
                            chip.Model + " imported profile reads the complete capacity");
                        Check(backend.I2cReads.Sum(read => read.Length) == chip.CapacityBytes * 2 &&
                            backend.I2cReads.All(read => read.Length <= 256 && read.WordBytes == chip.I2cEepromProtocol.WordAddressBytes),
                            chip.Model + " uses its declared word-address width and complete bank range");
                        Check(backend.I2cBankBits != 0 || backend.I2cReads.All(read => read.Device == 0x53), "detected nonzero address pins are used automatically");
                        DiscardCurrent();
                    }
                    backend.AckAddress = 0x50; backend.I2cBankBits = 0;
                    backend.Kind = "SPI NAND"; buses.SelectedItem = "SPI NAND";
                    chips.SelectedItem = catalog.Chips.First(chip => chip.TypeName == "SPI NAND");
                    var request = main.GetType().GetMethod("CreateNandReadRequest", Private)!.Invoke(main, null)!;
                    Check((long)request.GetType().GetField("Item2")!.GetValue(request)! == 0 &&
                        (long)request.GetType().GetField("Item3")!.GetValue(request)! == ((ChipEntry)chips.SelectedItem).CapacityBytes &&
                        ((SpiNandReadProfile)request.GetType().GetField("Item1")!.GetValue(request)!).ClockIndex == 6,
                        "NAND request defaults to the complete main area");
                    foreach (int area in new[] { 0, 1, 2 })
                    {
                        ((ComboBox)main.FindName("NandAreaInput")).SelectedIndex = area;
                        int transfers = backend.Transfers;
                        Click("WriteButton"); Click("EraseButton");
                        Check(backend.Transfers == transfers, "NAND missing map and input are rejected before target I/O");
                    }
                    buses.SelectedItem = "I2C EEPROM";
                    chips.SelectedItem = catalog.Chips.First(chip => chip.TypeName == "I2C EEPROM");
                    Capture(main, Path.Combine(directory, "unified-toolbar.png"));
                    CheckSettings(catalog, directory);
                    Check(!Process.GetCurrentProcess().Modules.Cast<ProcessModule>().Any(module =>
                        module.ModuleName?.StartsWith("CH347DLL", StringComparison.OrdinalIgnoreCase) == true ||
                        module.ModuleName?.StartsWith("CH341DLL", StringComparison.OrdinalIgnoreCase) == true), "UI checks use only a fake backend");
                    File.WriteAllText(Path.Combine(directory, "detection-ui-test.txt"),
                        "PASS: automatic/light/dark radio themes, system-theme notifications, multi-document theme updates, catalog deduplication, default SPI/I2C frequencies, editor Ctrl+wheel zoom, selected-chip detection window, options menu, device-supported frequencies, exclusive selection, busy/disconnect/capability changes, clock-limited profiles, SPI/I2C debug transfers, detection dialog, cross-type identification and whole-chip toolbar reads.\n");
                    Console.WriteLine("DETECTION UI CHECKS PASSED");
                    testResult = 0;
                }
                catch (Exception error) { Console.Error.WriteLine(error); testResult = 1; }
                finally { Field(main, "_closeApproved").SetValue(main, true); main.Close(); app.Shutdown(); }
            }

            void DiscardCurrent()
            {
                var documents = (System.Collections.IList)main.GetType().GetProperty("Documents")!.GetValue(main)!;
                object tab = ((TabControl)main.FindName("EditorTabs")).SelectedItem;
                var document = (FlashProgrammer.Core.Documents.BufferDocument)tab.GetType().GetProperty("Document")!.GetValue(tab)!;
                documents.Remove(tab); document.Discard(); ((IDisposable)tab).Dispose();
            }

            void CheckThemes()
            {
                var menu = (MenuItem)main.FindName("ThemeMenu");
                var view = (MenuItem)((Menu)main.FindName("MainMenu")).Items.Cast<MenuItem>().Single(item => item.Header as string == "视图(_V)");
                MenuItem[] items = menu.Items.Cast<MenuItem>().ToArray();
                RadioButton[] options = items.Select(item => (RadioButton)item.Header).ToArray();
                Check(view.Items.Cast<MenuItem>().SequenceEqual(new[] { (MenuItem)main.FindName("IconThemeMenu"), menu }) &&
                    menu.Header as string == "配色" &&
                    options.Select(option => option.Content as string).SequenceEqual(new[] { "自动", "白色", "黑色" }),
                    "view contains icon themes and a color submenu with three radio options in order");
                Check(options[0].IsChecked == true && options.Count(option => option.IsChecked == true) == 1 &&
                    ApplicationThemeManager.IsAppMatchesSystem(), "automatic is selected initially and follows Windows");
                var tabs = new List<DocumentTab>();
                try
                {
                    AddDocument();
                    foreach (int selected in new[] { 1, 1, 2, 2, 0, 0 })
                    {
                        items[selected].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                        Pump(main);
                        Check(options[selected].IsChecked == true && options.Count(option => option.IsChecked == true) == 1,
                            "clicking a theme keeps exactly one radio selected, including repeated clicks");
                        ApplicationTheme expected = selected == 0 ? ApplicationThemeManager.GetAppTheme() :
                            selected == 2 ? ApplicationTheme.Dark : ApplicationTheme.Light;
                        Check(selected == 0 ? ApplicationThemeManager.IsAppMatchesSystem() : ApplicationThemeManager.GetAppTheme() == expected,
                            "the selected theme is applied immediately");
                        AddDocument();
                        CheckEditors(expected);
                        if (selected == 0)
                            ApplicationThemeManager.Apply(expected == ApplicationTheme.Dark ? ApplicationTheme.Light : ApplicationTheme.Dark,
                                Wpf.Ui.Controls.WindowBackdropType.None);
                        SendMessageW(new WindowInteropHelper(main).Handle, 0x001A, 0, "ImmersiveColorSet");
                        Pump(main);
                        Check(ApplicationThemeManager.GetAppTheme() == expected,
                            "system notifications update automatic mode and preserve explicit white or black mode");
                        CheckEditors(expected);
                    }
                    view.IsSubmenuOpen = true; menu.IsSubmenuOpen = true;
                    WaitForMenu();
                    Check(options.All(option => option.IsVisible && option.ActualWidth > 0 && !option.Focusable && !option.IsHitTestVisible),
                        "visible radio options leave pointer and keyboard handling to their menu items");
                    Capture((FrameworkElement)PresentationSource.FromVisual(items[0]).RootVisual, Path.Combine(directory, "theme-menu.png"));
                }
                finally
                {
                    menu.IsSubmenuOpen = false; view.IsSubmenuOpen = false;
                    foreach (DocumentTab tab in tabs) { main.Documents.Remove(tab); tab.Document.Discard(); tab.Dispose(); }
                }

                void AddDocument()
                {
                    var pending = FlashProgrammer.Core.Documents.BufferDocument.CreateAsync(32, 0xFF);
                    Wait(pending, main);
                    var tab = (DocumentTab)main.GetType().GetMethod("Attach", Private)!.Invoke(main, [pending.Result, false])!;
                    tabs.Add(tab);
                }
                void CheckEditors(ApplicationTheme expected)
                    => Check(tabs.All(tab => tab.Editor.Background is SolidColorBrush brush &&
                        brush.Color.R == (expected == ApplicationTheme.Dark ? 0x20 : 0xFF)),
                        "existing and newly opened HEX editors share the active theme");
            }

            void CheckEditorZoom()
            {
                var pending = FlashProgrammer.Core.Documents.BufferDocument.CreateAsync(1024, 0xFF);
                Wait(pending, main);
                var tab = (DocumentTab)main.GetType().GetMethod("Attach", Private)!.Invoke(main, [pending.Result, false])!;
                var savedKeys = new byte[256];
                Check(GetKeyboardState(savedKeys), "keyboard state can be read for the wheel test");
                try
                {
                    Pump(main);
                    Check(tab.Editor.AllowZoom && tab.Editor.ZoomScale == 1.25, "new editors display text at 125 percent");
                    tab.Editor.SetPosition(16, 4);
                    var control = new byte[256]; control[0x11] = control[0xA2] = 0x80;
                    Check(SetKeyboardState(control) && Keyboard.Modifiers == ModifierKeys.Control, "Ctrl is active for the wheel test");
                    Wheel(120);
                    Check(Math.Abs(tab.Editor.ZoomScale - 1.35) < 0.001, "Ctrl+wheel up increases the editor zoom");
                    Wheel(-120);
                    Check(Math.Abs(tab.Editor.ZoomScale - 1.25) < 0.001, "Ctrl+wheel down decreases the editor zoom");
                    tab.Editor.ZoomScale = 0.5; Wheel(-120);
                    Check(tab.Editor.ZoomScale == 0.5, "editor zoom retains its lower limit");
                    tab.Editor.ZoomScale = 2; Wheel(120);
                    Check(tab.Editor.ZoomScale == 2, "editor zoom retains its upper limit");
                    tab.Editor.ZoomScale = 1.25;
                    Check(SetKeyboardState(new byte[256]), "Ctrl is released for the scrolling test");
                    Wheel(-120);
                    Check(tab.Editor.ZoomScale == 1.25, "ordinary wheel scrolling does not change the font size");
                    Check(!tab.Editor.IsModified && tab.Editor.SelectionStart == 16 && tab.Editor.SelectionLength == 4,
                        "zoom preserves document contents and selection");
                    Capture(main, Path.Combine(directory, "editor-default-zoom.png"));
                }
                finally { SetKeyboardState(savedKeys); DiscardCurrent(); }

                void Wheel(int delta) => tab.Editor.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, delta)
                    { RoutedEvent = Mouse.MouseWheelEvent });
            }

            void DetectWithSelectedChip()
            {
                var chips = (ComboBox)main.FindName("ChipList");
                ChipEntry previous = (ChipEntry)chips.SelectedItem;
                FieldInfo selection = Field(main, "_chipSelectionOverride");
                object? savedSelection = selection.GetValue(main);
                selection.SetValue(main, null);
                Exception? failure = null;
                bool seen = false;
                var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
                timer.Tick += (_, _) =>
                {
                    Window? dialog = main.OwnedWindows.Cast<Window>().SingleOrDefault(window => window.Title == "查找芯片");
                    if (dialog is null) return;
                    timer.Stop();
                    try
                    {
                        var list = Children(dialog).OfType<DataGrid>().Single();
                        Check(dialog.Owner == main && System.Windows.Interop.ComponentDispatcher.IsThreadModal &&
                            list.Items.Count > 1 && list.Items.Cast<ChipEntry>().All(chip => chip.TypeName == "I2C EEPROM"),
                            "detection with a selected chip opens the modal model-selection window");
                        Capture(dialog, Path.Combine(directory, "selected-chip-detection.png"));
                        seen = true;
                    }
                    catch (Exception error) { failure = error; }
                    finally { dialog.DialogResult = false; }
                };
                try { timer.Start(); ClickDetect(); }
                finally { timer.Stop(); selection.SetValue(main, savedSelection); }
                if (failure is not null) throw new InvalidOperationException("Selected-chip detection check failed.", failure);
                Check(seen && ReferenceEquals(chips.SelectedItem, previous), "cancelling model selection retains the previously selected chip");
            }

            void RefreshFrequencies() => main.GetType().GetMethod("RefreshFrequencyMenus", Private)!.Invoke(main, null);
            void WaitForMenu()
            {
                var timer = Stopwatch.StartNew();
                while (timer.ElapsedMilliseconds < 250) { Pump(main); Thread.Sleep(5); }
            }
            void SelectFrequency(MenuItem parent, int hertz)
                => parent.Items.Cast<MenuItem>().Single(item => ((ProgrammerFrequency)item.Tag).Hertz == hertz)
                    .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));

            void CheckFrequencyProfiles()
            {
                ChipEntry nor = catalog.Chips.First(chip => chip.Bus == "SPI_NOR");
                ChipEntry nand = catalog.Chips.First(chip => chip.Bus == "SPI_NAND");
                ChipEntry eeprom = catalog.Chips.First(chip => chip.Bus == "I2C_EEPROM");
                ChipEntry spiEeprom = catalog.Chips.First(chip => chip.Bus == "SPI_EEPROM");
                Check(NorProgramProfile.FromCatalog(catalog, nor, 937_500).ClockIndex == 6 &&
                    NorStatusProfile.FromCatalog(catalog, nor, 937_500).ClockIndex == 6 &&
                    SpiNandReadProfile.FromCatalog(catalog, nand, 937_500).ClockIndex == 6 &&
                    SpiNandProgramProfile.FromCatalog(catalog, nand, 937_500).ReadProfile.ClockIndex == 6 &&
                    SpiEepromProfile.FromCatalog(catalog, spiEeprom, 937_500).ClockIndex == 6,
                    "SPI reading, writing and status profiles honor a lower selected frequency");
                Check(I2cEepromReadProfile.FromCatalog(catalog, eeprom, 20_000).Speed == I2cSpeed.KHz20 &&
                    I2cEepromProgramProfile.FromCatalog(catalog, eeprom, 20_000).Speed == I2cSpeed.KHz20,
                    "I2C read and programming profiles honor a lower selected frequency");
                Check(SpiEepromProfile.FromCatalog(catalog, spiEeprom, 60_000_000).ActualClockHz <= 5_000_000 &&
                    NorProgramProfile.FromCatalog(catalog, nor, 60_000_000).ActualClockHz <= nor.ClockHz &&
                    I2cEepromReadProfile.FromCatalog(catalog, eeprom, 750_000).Speed <= I2cEepromReadProfile.FromCatalog(catalog, eeprom).Speed,
                    "higher menu frequencies preserve chip protocol limits");
                var adapter = new Ch347Backend();
                Check(adapter.I2cFrequencies.Count == 0 && adapter.SpiFrequencies.Count == 0,
                    "disconnected CH347 reports no usable frequency choices");
                Wait(adapter.DisposeAsync().AsTask(), main);
                var clocks = (IReadOnlyList<ProgrammerFrequency>)typeof(Ch347Backend).GetField("I2cClocks", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
                Check(clocks.Select(clock => clock.Hertz).SequenceEqual(new[] { 750_000, 400_000, 100_000, 20_000 }) &&
                    clocks.Select(clock => clock.Selector).SequenceEqual(new byte[] { 3, 2, 1, 0 }), "CH347 frequency selectors match its native speed values");
            }

            void SetOptions(int flags)
            {
                FieldInfo field = Field(main, "_detectionOptions");
                field.SetValue(main, Enum.ToObject(field.FieldType, flags));
            }
            void ClickDetect() => Click("IdentifyButton");
            void Click(string name)
            {
                ((Button)main.FindName(name)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var timer = Stopwatch.StartNew();
                do { Pump(main); Thread.Sleep(1); } while ((bool)Field(main, "_busy").GetValue(main)! && timer.Elapsed < TimeSpan.FromSeconds(30));
                Check(!(bool)Field(main, "_busy").GetValue(main)!, "operation completes: " + name);
            }

            void Dialog(bool confirm, Action<List<CheckBox>> inspect)
            {
                Exception? failure = null;
                bool seen = false;
                var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
                timer.Tick += (_, _) =>
                {
                    Window? dialog = main.OwnedWindows.Cast<Window>().SingleOrDefault(window => window.Title == "检测选项");
                    if (dialog is null) return;
                    timer.Stop();
                    try
                    {
                        Check(dialog.Owner == main && System.Windows.Interop.ComponentDispatcher.IsThreadModal,
                            "settings are shown as an owned modal window");
                        inspect(Children(dialog).OfType<CheckBox>().ToList());
                        seen = true;
                        Button button = Children(dialog).OfType<Button>().Single(candidate => candidate.Content as string == (confirm ? "确定" : "取消"));
                        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        if (dialog.IsVisible) dialog.DialogResult = false;
                    }
                    catch (Exception error) { failure = error; dialog.DialogResult = false; }
                };
                try { timer.Start(); ((MenuItem)main.FindName("DetectionOptionsItem")).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent)); }
                finally { timer.Stop(); }
                if (failure is not null) throw new InvalidOperationException("Detection dialog check failed.", failure);
                Check(seen, "top-menu click shows the dialog");
            }
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
        finally
        {
            ((DispatcherTimer)Field(main, "_catalogTimer").GetValue(main)!).Stop();
            ((DispatcherTimer)Field(main, "_discoveryTimer").GetValue(main)!).Stop();
            Field(main, "_closeApproved").SetValue(main, true);
        }
    }

    private static byte ByteAt(FlashProgrammer.Core.Documents.BufferDocument document, long address)
    { document.WorkingStream.Position = address; return checked((byte)document.WorkingStream.ReadByte()); }

    [DllImport("user32.dll")]
    private static extern nint SendMessageW(nint window, uint message, nint wParam, [MarshalAs(UnmanagedType.LPWStr)] string lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetKeyboardState(byte[] keys);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetKeyboardState(byte[] keys);

    private static FieldInfo Field(object value, string name) => value.GetType().GetField(name, Private)!;
    private static void Pump(Window window) => window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
    private static void Wait(Task task, Window window)
    { while (!task.IsCompleted) { Pump(window); Thread.Sleep(1); } task.GetAwaiter().GetResult(); }
    private static IEnumerable<DependencyObject> Children(DependencyObject parent)
    {
        for (int index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(parent, index);
            yield return child;
            foreach (DependencyObject next in Children(child)) yield return next;
        }
    }
    private static void Capture(FrameworkElement window, string path)
    {
        window.UpdateLayout();
        var bitmap = new RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(window);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(path);
        encoder.Save(file);
    }
    private static void Check(bool condition, string message)
    { if (!condition) throw new InvalidOperationException("Detection UI check failed: " + message); }

    private sealed class Backend : IProgrammerBackend, IProgrammerConnectionMonitor, IProgrammerI2cAddressProbe,
        IProgrammerNorIdReader, IProgrammerNorMemoryReader, IProgrammerFrequencies,
        IProgrammerI2cDebugger, IProgrammerSpiDebugger, IProgrammerGpioTransaction, IProgrammerGpioDebugger, IProgrammerControllerDetector
    {
        public string Id => "detection-ui";
        public string DisplayName => "Detection UI test";
        public ProgrammerConnection? Connection { get; private set; }
        public ProgrammerDevice Device => new(Id, DeviceIndex, "detection-ui", DisplayName,
            ProgrammerFunctions.I2c | ProgrammerFunctions.Spi | ProgrammerFunctions.Gpio, true, "");
        public uint DeviceIndex { get; set; }
        public bool Present { get; set; } = true;
        public bool ConnectionAlive { get; set; } = true;
        public int ConnectionChecks { get; private set; }
        public int Scans { get; private set; }
        public int Opens { get; private set; }
        public int Closes { get; private set; }
        public bool FailClose { get; set; }
        public bool CanReadNorMemory => Connection is not null && NorMemoryEnabled;
        public bool NorMemoryEnabled { get; set; } = true;
        public bool FailNorRead { get; set; }
        public List<(NorReadCommand Command, uint Address, int Length, byte Clock)> NorReads { get; } = [];
        public string Kind { get; set; } = "Unknown";
        public bool ReadingMemory { get; set; }
        public bool CanProbeI2cAddress => Connection is not null;
        public bool CanDebugSpi => Connection is not null;
        public bool CanDebugI2c => Connection is not null;
        public bool CanDebugGpio => Connection is not null;
        public bool CanTransactGpio => Connection is not null;
        public static readonly IReadOnlyList<ProgrammerFrequency> I2cClocks = [new(750_000, 3), new(400_000, 2), new(100_000, 1), new(20_000, 0)];
        public static readonly IReadOnlyList<ProgrammerFrequency> SpiClocks = Enumerable.Range(0, 8)
            .Select(index => new ProgrammerFrequency(60_000_000 >> index, (byte)index)).ToArray();
        public IReadOnlyList<ProgrammerFrequency> I2cFrequencies { get; set; } = I2cClocks;
        public IReadOnlyList<ProgrammerFrequency> SpiFrequencies { get; set; } = SpiClocks;
        public I2cSpeed? LastI2cSpeed { get; private set; }
        public byte? LastSpiClock { get; private set; }
        public int Probes { get; set; }
        public byte AckAddress { get; set; } = 0x50;
        public int I2cBankBits { get; set; }
        public List<(byte Device, int WordBytes, int Length)> I2cReads { get; } = [];
        public Task<byte[]> DetectAvrAsync(CancellationToken token = default)
            => ControllerDetection.DetectGpioAsync(true, new(0, 1, 2, 3), this, token);
        public Task<byte[]> DetectMcuAsync(CancellationToken token = default)
            => ControllerDetection.DetectGpioAsync(false, new(0, 1, 2, 3), this, token);
        public int Transfers { get; private set; }
        public IProgrammerSpiDebugger? StatusSpiOverride { get; set; }
        public byte Status { get; private set; } = 0x80;
        public byte NandProtection { get; private set; } = 4;
        public byte NandConfiguration { get; private set; } = 0x18;
        public byte NandEccStatus { get; set; }
        public int NandPage { get; private set; }
        public int NandPageLoads { get; private set; }
        public int NandBadBlock { get; set; } = -1;
        public bool NandFailRead { get; set; }
        public bool NandFailRestore { get; set; }
        public bool NandDataRead { get; private set; }
        public List<(byte Register, byte Value)> NandFeatureWrites { get; } = [];
        public Action? BeforeNandMarkerRead { get; set; }
        public bool BlankMemory { get; set; }
        public int ProgramCommands { get; set; }
        public bool AllowFill { get; set; }
        public int I2cFillCommands { get; private set; }
        public int SpdClearCommands { get; private set; }
        public Action? BeforeMemoryRead { get; set; }
        public byte Direction { get; private set; } = 0x80;
        public byte Data { get; private set; } = 0x80;
        private bool clock, cs;
        private int bits, responseBit, sample;
        private byte response;
        private Queue<byte> responses = new();
        public Task<bool> IsConnectionAliveAsync(CancellationToken token = default)
        { token.ThrowIfCancellationRequested(); ConnectionChecks++; return Task.FromResult(Present && ConnectionAlive && Connection?.Device == Device); }
        public Task<ProgrammerScanResult> ScanAsync(CancellationToken token = default)
        { token.ThrowIfCancellationRequested(); Scans++; return Task.FromResult(new ProgrammerScanResult(Present ? [Device] : [], [])); }
        public Task<ProgrammerConnection> ConnectAsync(ProgrammerDevice device, CancellationToken token = default)
        { token.ThrowIfCancellationRequested(); Opens++; ConnectionAlive = true; Connection = new(Guid.NewGuid(), device); return Task.FromResult(Connection); }
        public Task DisconnectAsync(CancellationToken token = default)
        { Closes++; if (FailClose) throw new IOException("Test close failure."); Connection = null; return Task.CompletedTask; }
        public Task<string> DiagnoseAsync(CancellationToken token = default) => Task.FromResult("Detection UI test");
        public ValueTask DisposeAsync() { Connection = null; return ValueTask.CompletedTask; }
        public Task<byte[]> ReadJedecIdAsync(CancellationToken token = default)
        {
            Transfers++;
            if (Kind == "Cancelled") return Task.FromCanceled<byte[]>(new CancellationToken(true));
            return Task.FromResult<byte[]>(Kind == "SPI NOR" ? [0xEF, 0x40, 0x17] : [0xFF, 0xFF, 0xFF]);
        }
        public Task<byte[]> ReadNorMemoryAsync(NorReadCommand command, uint address, int length,
            CancellationToken token = default, byte clock = 7)
        {
            token.ThrowIfCancellationRequested(); Transfers++; NorReads.Add((command, address, length, clock));
            if (FailNorRead) throw new IOException("NOR read failure.");
            return Task.FromResult(Enumerable.Repeat((byte)0xFF, length).ToArray());
        }
        public Task<bool> ProbeI2cAddressAsync(byte address, I2cSpeed speed = I2cSpeed.KHz100, CancellationToken token = default)
        { token.ThrowIfCancellationRequested(); Transfers++; Probes++; return Task.FromResult(Kind == "I2C EEPROM" && address >= AckAddress && address < AckAddress + (1 << I2cBankBits)); }
        public Task<byte[]> ScanI2cAsync(I2cSpeed speed = I2cSpeed.KHz100, CancellationToken token = default) => throw new InvalidOperationException("Unexpected address scan.");
        public Task WriteI2cAsync(byte address, byte[] payload, I2cSpeed speed = I2cSpeed.KHz100, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            if (Kind == "I2C SPD" && address == 0x33 && payload.SequenceEqual(new byte[] { 0xFF, 0xFF }))
            {
                Transfers++; SpdClearCommands++;
                return Task.CompletedTask;
            }
            if (!AllowFill || !payload.Skip(I2cWordBytes).All(value => value == 0xFF))
                throw new InvalidOperationException("Unexpected EEPROM write.");
            Transfers++; I2cFillCommands++; BlankMemory = true;
            return Task.CompletedTask;
        }
        public int I2cWordBytes { get; set; } = 2;
        public Task<byte[]> ReadI2cAsync(byte address, byte[] registerAddress, int length, I2cSpeed speed = I2cSpeed.KHz100, CancellationToken token = default)
        {
            Transfers++; LastI2cSpeed = speed; I2cReads.Add((address, registerAddress.Length, length));
            int first = registerAddress.Aggregate(0, (value, next) => value * 256 + next) + ((address & ((1 << I2cBankBits) - 1)) << 8);
            return Task.FromResult(Enumerable.Range(first, length).Select(value => BlankMemory ? (byte)0xFF : (byte)value).ToArray());
        }
        public Task<byte[]> ExecuteSpiTransferAsync(SpiTransferKind kind, byte[] output, int inputLength, SpiDebugSettings? settings = null, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested(); Transfers++; LastSpiClock = settings?.Clock ?? 7;
            if (StatusSpiOverride is { } spi) return spi.ExecuteSpiTransferAsync(kind, output, inputLength, settings, token);
            byte[] result = Enumerable.Repeat((byte)0xFF, inputLength).ToArray();
            if (output.SequenceEqual(new byte[] { 0x9F, 0 }) && Kind == "SPI NAND") result = [0xEF, 0xAA, 0x21];
            else if (Kind == "SPI NAND")
            {
                if (output[0] == 0x0F) result = [output[1] == 0xA0 ? NandProtection : output[1] == 0xB0 ? NandConfiguration : NandEccStatus];
                else if (output[0] == 0x1F && output[1] == 0xA0)
                { NandFeatureWrites.Add((output[1], output[2])); NandProtection = output[2]; }
                else if (output[0] == 0x1F && output[1] == 0xB0)
                {
                    NandFeatureWrites.Add((output[1], output[2]));
                    if (NandFailRestore && output[2] == 0x18) throw new IOException("NAND restore failure.");
                    NandConfiguration = output[2];
                }
                else if (output[0] == 0xA5) result = new byte[inputLength];
                else if (output[0] == 0x13)
                { NandPage = output[1] << 16 | output[2] << 8 | output[3]; NandPageLoads++; }
                else if (output[0] == 0x03)
                {
                    int column = output[1] << 8 | output[2];
                    if (column == 2048 && inputLength == 2)
                    {
                        BeforeNandMarkerRead?.Invoke(); token.ThrowIfCancellationRequested();
                        result = [0xFF, NandPage / 64 == NandBadBlock ? (byte)0 : (byte)0xFF];
                    }
                    else
                    {
                        NandDataRead = true;
                        BeforeMemoryRead?.Invoke(); token.ThrowIfCancellationRequested();
                        if (NandFailRead) throw new IOException("NAND read failure.");
                        result = Enumerable.Range(0, inputLength).Select(i => (byte)(NandPage * 7 + column + i)).ToArray();
                    }
                }
                else throw new IOException("Unexpected NAND workflow command.");
            }
            else if (Kind == "SPI EEPROM")
            {
                if (output[0] == 5) result = [Status];
                else if (output[0] == 6) Status |= 2;
                else if (output[0] == 4) Status &= 0xFD;
                else if (output[0] == 1) Status = output[1];
                else if (output[0] == 2)
                {
                    ProgramCommands++;
                    if (!AllowFill || !output.Skip(3).All(value => value == 0xFF)) throw new IOException("Unexpected programming command.");
                    BlankMemory = true; Status &= 0xFD;
                }
                else if (output[0] == 3)
                {
                    BeforeMemoryRead?.Invoke(); token.ThrowIfCancellationRequested();
                    int first = output[1] * 256 + output[2];
                    result = Enumerable.Range(first, inputLength).Select(value => BlankMemory ? (byte)0xFF : (byte)value).ToArray();
                }
            }
            else if (Kind == "SPI EC" && output.Length > 4 && output[0] == 0x30)
            { result[4] = 0x50; result[5] = output[3] == 0x1E ? (byte)0x90 : (byte)0x12; }
            return Task.FromResult(result);
        }
        public async Task<T> ExecuteGpioTransactionAsync<T>(Func<IProgrammerGpioDebugger, CancellationToken, Task<T>> operation, CancellationToken token = default)
        {
            clock = cs = false; bits = responseBit = 0; sample = 0;
            responses = new(Kind == "AVR" ? new byte[] { 0, 0, 0x53, 0, 0, 0, 0, 0x1E, 0, 0, 0, 0x95, 0, 0, 0, 0x0F } : new byte[] { 0xDA, 0x50, 0x36 });
            return await operation(this, token);
        }
        public Task<GpioState> ReadGpioAsync(CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested(); Transfers++;
            if (Direction == 0x80) return Task.FromResult(new GpioState(Direction, Data));
            bool high;
            int pin = Kind == "MCU" ? 2 : 3;
            if (Kind == "Microwire")
            {
                if (!ReadingMemory) high = bits < 9;
                else
                {
                    int current = sample++;
                    high = current >= 0 && current % 17 != 0 &&
                        (((current / 17 * 2) << 8 | (current / 17 * 2 + 1)) & (1 << (16 - current % 17))) != 0;
                }
            }
            else { high = (response & (1 << (7 - responseBit++))) != 0; if (responseBit == 8) responseBit = 0; }
            return Task.FromResult(new GpioState(Direction, (byte)((Data & ~(1 << pin)) | (high ? 1 << pin : 0))));
        }
        public Task SetGpioAsync(byte enableMask, byte outputMask, byte dataMask, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested(); Transfers++;
            bool nextClock = (dataMask & 2) != 0, nextCs = (dataMask & 1) != 0;
            if (Kind == "Microwire" && !cs && nextCs) bits = 0;
            if (!clock && nextClock)
            {
                if (Kind == "Microwire") bits++;
                else if (Kind == "MCU") { if ((outputMask & 4) == 0 && responseBit == 0) response = responses.Count > 0 ? responses.Dequeue() : (byte)0; }
                else { if (bits++ % 8 == 0) response = responses.Count > 0 ? responses.Dequeue() : (byte)0; }
            }
            clock = nextClock; cs = nextCs;
            Direction = (byte)((Direction & ~enableMask) | (outputMask & enableMask));
            Data = (byte)((Data & ~enableMask) | (dataMask & enableMask));
            return Task.CompletedTask;
        }
    }
    private static string LogText(MainWindow main)
    {
        var log = (RichTextBox)main.FindName("LogTextBox");
        return new TextRange(log.Document.ContentStart, log.Document.ContentEnd).Text;
    }
}
