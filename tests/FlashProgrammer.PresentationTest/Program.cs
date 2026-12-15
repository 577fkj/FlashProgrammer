using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Xml.Linq;
using FlashProgrammer.App;
using FlashProgrammer.Chips;
using FlashProgrammer.Core.Documents;
using FlashProgrammer.Core.Programmers;

internal static class Program
{
    private static int _checks;
    private const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance;

    [STAThread]
    private static int Main(string[] args)
    {
        string root = Path.GetFullPath(args[0]), output = Path.GetFullPath(args[1]);
        Directory.CreateDirectory(output);
        string catalogPath = Path.Combine(root, "chips.json");
        using JsonDocument json = JsonDocument.Parse(File.ReadAllBytes(catalogPath));
        Type validator = typeof(ChipCatalog).Assembly.GetType("FlashProgrammer.Chips.CatalogValidator")!;
        MethodInfo validate = validator.GetMethod("Validate", BindingFlags.Static | BindingFlags.NonPublic)!;
        var lengths = (Dictionary<string, int>)validate.Invoke(null, [json.RootElement])!;
        var catalog = (ChipCatalog)typeof(ChipCatalog).GetConstructors(Private).Single()
            .Invoke([catalogPath, "presentation-test", json.RootElement, lengths]);
        if (args is [_, _, "--hex-editor"]) return HexEditorChecks.Run(root, output, catalog);
        if (args is [_, _, "--sreg-editor"]) return SregEditorChecks.Run(root, output, catalog);
        if (args is [_, _, "--log-errors"]) return ErrorLogChecks.Run(root, output, catalog);
        Check(catalog.SelectableChips.Count(c => c.StatusRegisters is not null) == 1983, "catalog register definitions");
        ControllerFeatureChecks.RunAsync(catalog, Check).GetAwaiter().GetResult();
        Check(catalog.SelectableChips.First(c => c.Model == "W25N01GVZEIG").StatusRegisters!.Registers[2].ReadCommand == "0FC0", "NAND C0 metadata");
        ChipEntry reviewed = catalog.Chips.First(c => c.Model == "W25Q64JVSSIQ");
        Check(NorStatusProfile.FromCatalog(catalog, reviewed).Registers.Count == 3,
            "exact-model programming layout contains all three registers");
        JsonNode invalid = JsonNode.Parse(json.RootElement.GetRawText())!;
        invalid["chips"]![0]!["statusRegisters"]!["registers"]![0]!["bits"] = new JsonArray("BUSY");
        using (JsonDocument bad = JsonDocument.Parse(invalid.ToJsonString()))
        {
            bool rejected = false;
            try { validate.Invoke(null, [bad.RootElement]); }
            catch (TargetInvocationException error) when (error.InnerException is InvalidDataException) { rejected = true; }
            Check(rejected, "invalid bit count rejected");
        }
        foreach (string scenario in new[] { "wrong-bus", "reserved-bit", "lock-write", "unknown-option" })
        {
            JsonNode modified = JsonNode.Parse(json.RootElement.GetRawText())!;
            var chips = modified["chips"]!.AsArray();
            if (scenario == "wrong-bus") chips.First(c => c!["model"]!.GetValue<string>() == "N76E003")!["bus"] = "AVR";
            if (scenario == "reserved-bit") chips.First(c => c!["model"]!.GetValue<string>() == "N76E003")!["features"]!["mcu"]!["registers"]![3]!["bits"]![0] = "reserved";
            if (scenario == "lock-write") chips.First(c => c!["model"]!.GetValue<string>() == "ATmega328P")!["features"]!["avr"]!["registers"]![3]!["writable"] = true;
            if (scenario == "unknown-option") chips.First(c => c!["features"] is not null)!["features"]!["unsupported"] = true;
            using JsonDocument bad = JsonDocument.Parse(modified.ToJsonString());
            bool rejected = false;
            try { validate.Invoke(null, [bad.RootElement]); }
            catch (TargetInvocationException error) when (error.InnerException is InvalidDataException) { rejected = true; }
            Check(rejected, "feature validation " + scenario);
        }

        JsonNode addressDisabled = JsonNode.Parse(json.RootElement.GetRawText())!;
        JsonNode disabledEntry = addressDisabled["chips"]!.AsArray().First(c => c!["features"]?["i2c"]?["address"]?.GetValue<bool>() == true)!;
        disabledEntry["features"]!["i2c"]!["address"] = false;
        using (JsonDocument disabled = JsonDocument.Parse(addressDisabled.ToJsonString()))
        {
            var disabledLengths = (Dictionary<string, int>)validate.Invoke(null, [disabled.RootElement])!;
            var disabledCatalog = (ChipCatalog)typeof(ChipCatalog).GetConstructors(Private).Single().Invoke([catalogPath, "presentation-test", disabled.RootElement, disabledLengths]);
            ChipEntry chip = disabledCatalog.SelectableChips.First(c => c.Model == disabledEntry["model"]!.GetValue<string>());
            foreach (bool program in new[] { false, true })
            {
                bool rejected = false;
                try
                {
                    if (program) I2cEepromProgramProfile.FromCatalog(disabledCatalog, chip, deviceAddress7Bit: 0x60);
                    else I2cEepromReadProfile.FromCatalog(disabledCatalog, chip, deviceAddress7Bit: 0x60);
                }
                catch (NotSupportedException) { rejected = true; }
                Check(rejected, "address override requires chip metadata permission");
            }
        }

        var application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        XNamespace ns = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XElement dictionary = XDocument.Load(Path.Combine(root, "src/FlashProgrammer.App/App.xaml")).Descendants(ns + "ResourceDictionary").First();
        dictionary.SetAttributeValue(XNamespace.Xmlns + "ui", "http://schemas.lepo.co/wpfui/2022/xaml");
        dictionary.SetAttributeValue(XNamespace.Xmlns + "x", "http://schemas.microsoft.com/winfx/2006/xaml");
        application.Resources = (ResourceDictionary)XamlReader.Parse(dictionary.ToString());
        var controllerBackend = new ControllerFeatureChecks.Backend();
        string settingsPath = Path.Combine(output, "settings.json");
        File.WriteAllText(settingsPath, "{\"Theme\":\"Auto\"}");
        var window = new MainWindow(hardwareEnabled: false, backends: [controllerBackend], settingsPath: settingsPath) { ShowActivated = false };
        Set(window, "_catalog", catalog);
        Set(window, "_catalogWriteTimeUtc", File.GetLastWriteTimeUtc(Path.Combine(AppContext.BaseDirectory, "chips.json")));
        window.Loaded += async (_, _) =>
        {
            int exit = 0;
            try
            {
                await Idle(window);
                Call(window, "SelectChip", catalog.SelectableChips.First(c => c.Model == "W25Q64JVSSIQ"));
                DocumentTab tab = (DocumentTab)Call(window, "Attach", await BufferDocument.CreateAsync(4096, 0xFF), false)!;
                tab.Editor.SetPosition(0x123);
                await Idle(window);
                Call(window, "ShowPosition");
                Check(Find<TextBlock>(window, "BufferSizeText").Text == "缓冲区大小：4,096 B", "buffer length display");
                Check(Find<TextBlock>(window, "CaretPositionText").Text.EndsWith("0x00000123"), "hexadecimal caret display");
                Check(Find<Button>(window, "WriteButton").Content is Image { Source: not null }, "Neo toolbar image");
                Check(Find<RadioButton>(window, "ColorIconsOption").IsChecked == true, "existing settings default to color icons");
                Border sidebar = Find<Border>(window, "ProgrammerSelector"), log = Find<Border>(window, "LogPane");
                Check(Grid.GetRowSpan(sidebar) == 3 && sidebar.ActualHeight > log.TranslatePoint(new Point(), sidebar).Y, "sidebar extends beside log");
                Check(!Descendants<TextBlock>(Find<Border>(window, "ChipConnectionGuide")).Any(), "connection guide contains only images");
                Check(!Find<TextBlock>(window, "StatusText").IsVisible && Find<Grid>(window, "WorkArea").RowDefinitions.Count == 3,
                    "work area ends with the log pane");
                CheckDevicePlacement(window);
                Check(Find<MenuItem>(window, "OptionsMenu").Items.OfType<MenuItem>().Select(item => item.Header as string)
                    .SequenceEqual(new[] { "I2C 频率", "SPI 频率", "检测选项", "设备诊断" }) &&
                    !Find<MenuItem>(window, "DiagnosticsMenuItem").IsEnabled && window.FindName("DiagnosticsButton") is null,
                    "device diagnostics is available only in options and disabled offline");
                double normalWidth = window.Width;
                foreach (double width in new[] { window.MinWidth, 1800, normalWidth })
                {
                    window.Width = width;
                    await Idle(window);
                    CheckDevicePlacement(window);
                }
                Check(Find<Grid>(window, "NeoSocketGuide").IsVisible, "Neo socket image");
                Check(Descendants<Image>(Find<Grid>(window, "NeoSocketGuide")).Count(i =>
                    i.Source is BitmapSource { PixelWidth: 200, PixelHeight: 80 } && i.Stretch == Stretch.None) == 2,
                    "complete embedded Neo socket and chip images decode");
                object programmers = Get(window, "_programmers")!;
                try
                {
                    Set(programmers, "current", new ProgrammerConnection(Guid.NewGuid(),
                        new ProgrammerDevice("ch347", 0, "presentation-test", "CH347", ProgrammerFunctions.Spi, true, "")));
                    Call(window, "RefreshDebugViews");
                    await Idle(window);
                    Check(Descendants<Image>(Find<Border>(window, "ChipConnectionGuide")).Any(i => i.IsVisible && i.Source is not null),
                        "connected CH347 displays a chip connection image");
                    Check(Find<Grid>(window, "NeoSocketGuide").IsVisible, "CH347 retains the Neo connection reference");
                    Capture(window, Path.Combine(output, "ch347-connection.png"));
                    Call(window, "SelectChip", catalog.SelectableChips.First(c => c.Bus == "I2C_EEPROM"));
                    await Idle(window);
                    Check(Descendants<Image>(Find<Grid>(window, "NeoSocketGuide")).Count(i => i.IsVisible && i.Source is not null) == 2,
                        "connected CH347 displays I2C connection images");
                    Capture(window, Path.Combine(output, "i2c-connection.png"));
                    Set(programmers, "current", new ProgrammerConnection(Guid.NewGuid(),
                        new ProgrammerDevice("ch341", 0, "presentation-test", "CH341A", ProgrammerFunctions.Spi, true, "")));
                    Call(window, "RefreshDebugViews");
                    await Idle(window);
                    Check(Find<Grid>(window, "NeoSocketGuide").IsVisible &&
                        Descendants<Image>(Find<Grid>(window, "NeoSocketGuide")).All(i => i.Source is BitmapSource { PixelWidth: 200, PixelHeight: 80 }),
                        "CH341A displays I2C connection images");
                }
                finally
                {
                    Set(programmers, "current", null);
                    Call(window, "RefreshDebugViews");
                    Call(window, "SelectChip", catalog.SelectableChips.First(c => c.Model == "W25Q64JVSSIQ"));
                }
                Check(Find<MenuItem>(window, "StatusDefinitionItem").IsEnabled && Find<Button>(window, "StatusRegisterMenuButton").IsEnabled, "offline register definitions available");

                foreach (string theme in new[] { "LightThemeItem", "DarkThemeItem" })
                {
                    Find<MenuItem>(window, theme).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                    await Idle(window);
                    bool dark = theme.StartsWith("Dark");
                    Check(tab.Editor.Background is SolidColorBrush brush && brush.Color.R == (dark ? 0x20 : 0xFF), "theme reaches HEX editor");
                    Capture(window, Path.Combine(output, dark ? "main-dark.png" : "main-light.png"));
                }
                Find<MenuItem>(window, "AutoThemeItem").RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                Check(Find<RadioButton>(window, "AutoThemeOption").IsChecked == true, "automatic theme selection");
                Find<MenuItem>(window, "DarkThemeItem").RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                await Idle(window);
                Check(Find<MenuItem>(window, "IconThemeMenu").Header as string == "主题" &&
                    Find<MenuItem>(window, "ThemeMenu").Header as string == "配色", "icon theme and colors have separate menus");
                ImageSource? connectionImage = Find<Image>(window, "SocketChipImage").Source;
                Brush editorBackground = tab.Editor.Background;
                foreach (string iconTheme in new[] { "Default", "Color" })
                {
                    Find<MenuItem>(window, "DarkThemeItem").RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                    await Idle(window);
                    Find<MenuItem>(window, iconTheme + "IconsItem").RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                    await Idle(window);
                    foreach (string name in new[] { "NewButton", "OpenButton", "SaveButton", "ReadNorButton", "WriteButton", "EraseButton", "BlankCheckNorButton", "VerifyNorButton", "IdentifyButton", "StatusRegisterButton", "CancelButton" })
                    {
                        object content = Find<Button>(window, name).Content;
                        Check(iconTheme == "Color" ? content is Image { Source: BitmapSource { PixelWidth: > 0 } }
                            : content is TextBlock { FontFamily.Source: "Segoe MDL2 Assets", Text.Length: 1 }, iconTheme + " toolbar icon " + name);
                    }
                    Check(((SolidColorBrush)editorBackground).Color == ((SolidColorBrush)tab.Editor.Background).Color && Find<RadioButton>(window, "DarkThemeOption").IsChecked == true,
                        "icon selection preserves HEX colors and application color selection");
                    Check(ReferenceEquals(connectionImage, Find<Image>(window, "SocketChipImage").Source), "icon selection preserves connection image");
                    Call(window, "SaveSettings");
                    using (JsonDocument saved = JsonDocument.Parse(File.ReadAllText(settingsPath)))
                        Check(saved.RootElement.GetProperty("IconTheme").GetString() == iconTheme && saved.RootElement.GetProperty("Theme").GetString() == "Dark", "icon and color selections saved separately");
                    var restored = new MainWindow(hardwareEnabled: false, backends: [], settingsPath: settingsPath);
                    Check(Find<RadioButton>(restored, iconTheme + "IconsOption").IsChecked == true && Find<RadioButton>(restored, "DarkThemeOption").IsChecked == true &&
                        (iconTheme == "Color" ? Find<Button>(restored, "WriteButton").Content is Image : Find<Button>(restored, "WriteButton").Content is TextBlock), "icon selection restored on startup");
                    Set(restored, "_closeApproved", true);
                    restored.Close();
                    Capture(window, Path.Combine(output, iconTheme.ToLowerInvariant() + "-icons.png"));
                }
                ChipEntry nand = catalog.SelectableChips.First(c => c.Model == "W25N01GVZEIG");
                Call(window, "SelectChip", nand);
                var definition = (Window)Call(window, "CreateStatusDefinitionWindow", nand)!;
                definition.ShowActivated = false;
                definition.Show();
                await Idle(window);
                Check(Descendants<TextBlock>(definition).Count(t => t.Text.StartsWith("SR") && t.Text.Contains("读")) == 3, "three SREG regions");
                Check(Descendants<TextBlock>(definition).Any(t => t.Text == "ECC-E"), "SREG bit names");
                Capture(definition, Path.Combine(output, "nand-registers.png"));
                definition.Close();

                Call(window, "SelectChip", catalog.SelectableChips.First(c => c.Bus == "I2C_EEPROM"));
                await Idle(window);
                Check(Find<Grid>(window, "NeoSocketGuide").IsVisible, "offline I2C connection images");
                CheckBox advancedOptions = Find<CheckBox>(window, "AdvancedOptionsCheck");
                CheckBox byteReadWrite = Find<CheckBox>(window, "I2cByteReadWrite");
                Check(advancedOptions.IsVisible && advancedOptions.IsChecked == false && !Find<Border>(window, "I2cAddressPanel").IsVisible && !byteReadWrite.IsVisible,
                    "I2C address and Byte R/W settings are hidden until advanced options are selected");
                Capture(window, Path.Combine(output, "i2c-default.png"));
                advancedOptions.IsChecked = true;
                await Idle(window);
                Check(Find<CheckBox>(window, "I2cByteReadWrite").IsVisible && Find<Border>(window, "I2cAddressPanel").IsVisible && !Find<Button>(window, "I2cProtectionButton").IsVisible,
                    "EEPROM features follow per-chip metadata");
                Check(Find<Image>(window, "SocketChipImage").Source is BitmapImage i2cImage && i2cImage.UriSource.ToString().EndsWith("Dip8I2c.png"), "I2C uses Neo image list index two");
                TextBox deviceAddress = Find<TextBox>(window, "I2cDeviceAddress");
                ToggleButton[] addressBits = Find<UniformGrid>(window, "I2cAddressBits").Children.Cast<ToggleButton>().ToArray();
                Check(deviceAddress.Text == "A0" && addressBits.Select(b => b.Content as string).SequenceEqual(new[] { "1", "0", "1", "0", "0", "0", "0" }), "Neo address initial value and seven binary buttons");
                Check(!Find<StackPanel>(window, "ChipFeaturePanel").IsAncestorOf(Find<Border>(window, "I2cAddressPanel")), "I2C address has an independent section");
                addressBits[6].IsChecked = true;
                addressBits[6].RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Check(deviceAddress.Text == "A2" && (byte)Call(window, "SelectedI2cAddress")! == 0x51, "binary button updates displayed address and seven-bit bus address");
                byteReadWrite.IsChecked = true;
                advancedOptions.IsChecked = false;
                await Idle(window);
                Call(window, "RefreshChipFeatures");
                Check(!Find<Border>(window, "I2cAddressPanel").IsVisible && !byteReadWrite.IsVisible && byteReadWrite.IsChecked == true && deviceAddress.Text == "A2" && (byte)Call(window, "SelectedI2cAddress")! == 0x51,
                    "unchecking advanced options hides I2C settings and preserves their values");
                advancedOptions.IsChecked = true;
                await Idle(window);
                Check(Find<Border>(window, "I2cAddressPanel").IsVisible && byteReadWrite.IsVisible && byteReadWrite.IsChecked == true && deviceAddress.Text == "A2",
                    "advanced options reopen the I2C address and Byte R/W settings");
                addressBits[6].IsChecked = false;
                addressBits[6].RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Check(deviceAddress.Text == "A0", "binary button clears an address bit");
                deviceAddress.Text = "b4";
                Check(addressBits.Select(b => b.IsChecked).SequenceEqual(new bool?[] { true, false, true, true, false, true, false }) &&
                    (byte)Call(window, "SelectedI2cAddress")! == 0x5A, "manual hexadecimal entry synchronizes binary buttons");
                foreach (string input in new[] { "", "GG", "A1", "00", "FE", "100" })
                {
                    deviceAddress.Text = input;
                    bool rejected = false;
                    try { Call(window, "SelectedI2cAddress"); }
                    catch (FormatException) { rejected = true; }
                    Check(rejected, "invalid I2C write address rejected: " + input);
                }
                deviceAddress.Text = "A2";
                Capture(window, Path.Combine(output, "i2c-address.png"));
                Find<CheckBox>(window, "I2cByteReadWrite").IsChecked = true;
                Call(window, "SelectChip", catalog.SelectableChips.First(c => c.Model == "AT34C02"));
                await Idle(window);
                Check(!Find<Button>(window, "I2cProtectionButton").IsVisible, "permanent SPD protection has no clear action");
                Call(window, "SelectChip", catalog.SelectableChips.First(c => c.Model == "AT34C04"));
                await Idle(window);
                Check(Find<Button>(window, "I2cProtectionButton").IsVisible && !Find<CheckBox>(window, "I2cByteReadWrite").IsVisible && deviceAddress.Text == "A0" && addressBits[6].IsChecked == false,
                    "SPD protection and address state switch with chip metadata");
                Call(window, "SelectChip", catalog.SelectableChips.First(c => c.I2cOptions?.Address == true && c.I2cEepromProtocol?.PinAddressBits == 3));
                controllerBackend.Connection = new(Guid.NewGuid(), new("controller-test", 0, "test", "I2C test", ProgrammerFunctions.I2c, true, ""));
                Set(programmers, "current", controllerBackend.Connection);
                try
                {
                    deviceAddress.Text = "B4";
                    var request = await (Task<(I2cEepromReadProfile Profile, byte Pins, long Address, long Length)>)Call(window, "CreateEepromReadRequestAsync", controllerBackend.Connection.SessionId, CancellationToken.None)!;
                    Check(controllerBackend.ProbedAddresses.Last() == 0x5A && request.Profile.GetDeviceAddress(0, request.Pins) == 0x5A, "configured address reaches ACK and read mapping");
                    foreach (string input in new[] { "A1", "GG", "00" })
                    {
                        int probes = controllerBackend.ProbedAddresses.Count;
                        deviceAddress.Text = input;
                        bool invalidInput = false;
                        try { await (Task<(I2cEepromReadProfile, byte, long, long)>)Call(window, "CreateEepromReadRequestAsync", controllerBackend.Connection.SessionId, CancellationToken.None)!; }
                        catch (FormatException) { invalidInput = true; }
                        Check(invalidInput && controllerBackend.ProbedAddresses.Count == probes, "invalid address prevents bus access: " + input);
                    }
                    deviceAddress.Text = "B4";
                    controllerBackend.Ack = false;
                    int count = controllerBackend.ProbedAddresses.Count;
                    bool rejected = false;
                    try { await (Task<(I2cEepromReadProfile, byte, long, long)>)Call(window, "CreateEepromReadRequestAsync", controllerBackend.Connection.SessionId, CancellationToken.None)!; }
                    catch (IOException) { rejected = true; }
                    Check(rejected && controllerBackend.ProbedAddresses.Count == count + 1 && controllerBackend.Scans == 0, "NACK does not substitute a different detected address");
                }
                finally { Set(programmers, "current", null); controllerBackend.Connection = null; controllerBackend.Ack = true; }
                Call(window, "SelectChip", catalog.SelectableChips.First(c => c.Model == "ATmega328P"));
                await Idle(window);
                Check(Find<ComboBox>(window, "ControllerRegion").Items.Cast<string>().SequenceEqual(new[] { "EEPROM" }) && Find<ComboBox>(window, "AvrClock").Items.Count == 3 &&
                    Find<Button>(window, "ControllerConfigButton").IsVisible && !Find<CheckBox>(window, "I2cByteReadWrite").IsVisible, "AVR memory clocks and registers follow metadata");
                Capture(window, Path.Combine(output, "avr-features.png"));
                foreach (string model in new[] { "ATmega328P", "N76E003" })
                {
                    ChipEntry controllerChip = catalog.SelectableChips.First(c => c.Model == model);
                    Type configType = typeof(MainWindow).Assembly.GetType("FlashProgrammer.App.ControllerConfigWindow")!;
                    int count = controllerChip.AvrOptions?.Registers.Count ?? 8;
                    var config = (Window)Activator.CreateInstance(configType, BindingFlags.Instance | BindingFlags.NonPublic, null,
                        [controllerChip, new Func<Task<byte[]>>(() => Task.FromResult(Enumerable.Repeat((byte)0xFF, count).ToArray())),
                            new Func<byte[], byte[], Task>((_, _) => Task.CompletedTask), false], null)!;
                    config.Owner = window; config.ShowActivated = false; config.Show(); await Idle(window);
                    Button configRead = (Button)Get(config, "read")!, configWrite = (Button)Get(config, "write")!;
                    Check(!configWrite.IsEnabled && Descendants<TextBox>(config).All(v => !v.IsEnabled), model + " config requires initial read");
                    configRead.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); await Idle(window);
                    Check(Descendants<TextBox>(config).Any(v => v.IsEnabled) && !configWrite.IsEnabled, model + " config read populates fields");
                    TextBox first = ((TextBox[])Get(config, "values")!)[0];
                    first.Text = model == "ATmega328P" ? "FE" : "DF";
                    Check(configWrite.IsEnabled, model + " editable bit enables write");
                    first.Text = model == "ATmega328P" ? "FF" : "FE";
                    Check(!configWrite.IsEnabled, model + " unchanged or reserved bits disable write");
                    Capture(config, Path.Combine(output, model + "-config.png"));
                    config.Close();
                }
                Call(window, "SelectChip", catalog.SelectableChips.First(c => c.Bus == "AVR" && c.AvrOptions is null));
                await Idle(window);
                Check(!Find<StackPanel>(window, "ChipFeaturePanel").IsVisible, "AVR without feature definitions shows no feature controls");
                Check(!advancedOptions.IsVisible && !Find<Border>(window, "I2cAddressPanel").IsVisible && Call(window, "SelectedI2cAddress") is null, "I2C advanced options and address are hidden and unused for other chip types");
                Call(window, "SelectChip", catalog.SelectableChips.First(c => c.Model == "N76E003"));
                await Idle(window);
                Check(Find<ComboBox>(window, "ControllerRegion").Items.Cast<string>().SequenceEqual(new[] { "APROM", "LDROM" }) && Find<Button>(window, "ControllerConfigButton").IsVisible &&
                    !Find<StackPanel>(window, "AvrClockPanel").IsVisible, "MCU regions and configuration follow metadata");
                Capture(window, Path.Combine(output, "mcu-features.png"));
                Set(window, "_hardwareEnabled", true);
                controllerBackend.Connection = new(Guid.NewGuid(), new("controller-test", 0, "test", "Controller test", ProgrammerFunctions.Spi | ProgrammerFunctions.Gpio, true, ""));
                Set(programmers, "current", controllerBackend.Connection);
                Set(programmers, "activeBackend", controllerBackend);
                Set(window, "_messageBoxOverride", (Func<string, string, MessageBoxButton, MessageBoxImage, MessageBoxResult>)((_, _, buttons, _) => buttons == MessageBoxButton.YesNo ? MessageBoxResult.Yes : throw new InvalidOperationException("unexpected operation error")));
                try
                {
                    foreach (string model in new[] { "ATtiny13", "N76E003" })
                    {
                        controllerBackend.Chip = catalog.SelectableChips.First(c => c.Model == model);
                        Call(window, "SelectChip", controllerBackend.Chip);
                        Call(window, "RefreshChipFeatures");
                        foreach (string region in model == "ATtiny13" ? new[] { "EEPROM" } : new[] { "APROM", "LDROM" })
                        {
                            Find<ComboBox>(window, "ControllerRegion").SelectedItem = region;
                            Check(await (Task<bool>)Call(window, "ControllerActionAsync", "Read")!, model + " " + region + " production UI read");
                            Check(await (Task<bool>)Call(window, "ControllerActionAsync", "Verify")!, model + " " + region + " production UI verify");
                            if (model == "ATtiny13")
                            {
                                Find<ComboBox>(window, "AvrClock").SelectedValue = 937500;
                                Check(await (Task<bool>)Call(window, "ControllerActionAsync", "Program")! && controllerBackend.LastClock == 6, "AVR production UI uses selected clock for programming");
                            }
                        }
                    }
                }
                finally
                {
                    Set(window, "_hardwareEnabled", false);
                    Set(window, "_messageBoxOverride", null);
                    Set(programmers, "current", null);
                    Set(programmers, "activeBackend", null);
                    controllerBackend.Connection = null;
                }
                Call(window, "SelectChip", catalog.SelectableChips.First(c => c.Bus == "MICROWIRE"));
                await Idle(window);
                Check(Find<Grid>(window, "NeoSocketGuide").IsVisible, "Microwire connection images");
                Call(window, "SelectChip", catalog.SelectableChips.First(c => c.Bus == "AVR"));
                Check(!Find<Border>(window, "ChipConnectionGuide").IsVisible, "unsupported package does not show an eight-pin reference");
                Call(window, "SelectChip", catalog.SelectableChips.First(c => c.Model == "W25Q64JVSSIQ"));

                foreach (string mode in new[] { "SpiModeItem", "I2cModeItem", "GpioModeItem", "JtagModeItem" })
                {
                    Call(window, "FunctionMode_Click", Find<MenuItem>(window, mode), new RoutedEventArgs());
                    await Idle(window);
                    Check(Find<Border>(window, "DeviceBar").IsVisible && !Find<StackPanel>(window, "OperationToolbar").IsVisible,
                        mode + " retains device controls");
                }
                Call(window, "FunctionMode_Click", Find<MenuItem>(window, "ProgrammerModeItem"), new RoutedEventArgs());
                Call(window, "SelectChip", catalog.SelectableChips.First(c => c.Model == "W25Q64JVSSIQ"));

                Func<CancellationToken, Task> operation = async token =>
                {
                    Check(!Find<Border>(window, "DeviceBar").IsEnabled && Find<Button>(window, "CancelButton").IsEnabled,
                        "active operation locks device selection and enables stop");
                    var progress = (IProgress<long>)Call(window, "CreateNorProgress", 4096L, "写入", token)!;
                    progress.Report(1024);
                    await Idle(window);
                    ProgressBar bar = Find<ProgressBar>(window, "BusyProgress");
                    Check(!bar.IsIndeterminate && bar.Maximum == 4096 && bar.Value == 1024 && bar.IsVisible, "write progress is determinate and current");
                    Capture(window, Path.Combine(output, "write-progress.png"));
                    progress.Report(4096);
                    await Idle(window);
                    Check(bar.Value == 4096, "write completion reaches maximum");
                };
                Check(await (Task<bool>)Call(window, "ExecuteAsync", "写入进度检查", operation, false)!, "progress operation completes");
                Check(Find<ProgressBar>(window, "BusyProgress") is { IsIndeterminate: false, Value: 0, IsVisible: true }, "idle progress remains visible and resets");

                window.Width = window.MinWidth;
                window.Height = window.MinHeight;
                await Task.Delay(200);
                await Idle(window);
                Border footer = Find<Border>(window, "EditorStatusBar");
                Check(footer.TranslatePoint(new Point(footer.ActualWidth, footer.ActualHeight), window).Y < window.ActualHeight, "HEX footer inside minimum window");
                Check(Math.Abs(sidebar.TranslatePoint(new Point(0, sidebar.ActualHeight), window).Y -
                    log.TranslatePoint(new Point(0, log.ActualHeight), window).Y) < 1, "sidebar and log reach the window bottom");
                CheckDevicePlacement(window);
                Call(window, "SelectChip", catalog.SelectableChips.First(c => c.I2cOptions?.Address == true));
                await Idle(window);
                Border addressPanel = Find<Border>(window, "I2cAddressPanel");
                deviceAddress.BringIntoView();
                await Task.Delay(200);
                await Idle(window);
                Check(addressBits.All(b => b.ActualWidth >= 17) && deviceAddress.ActualWidth >= 32 &&
                    deviceAddress.TranslatePoint(new Point(deviceAddress.ActualWidth, 0), addressPanel).X <= addressPanel.ActualWidth, "I2C binary buttons and address input fit minimum sidebar");
                Check(deviceAddress.TranslatePoint(new Point(0, deviceAddress.ActualHeight), sidebar).Y <= sidebar.ActualHeight, "I2C address remains accessible by scrolling at minimum height");
                Capture(window, Path.Combine(output, "i2c-minimum.png"));
                double paneWidth = Find<Grid>(window, "WorkArea").ColumnDefinitions[0].Width.Value;
                Find<Grid>(window, "WorkArea").ColumnDefinitions[0].Width = new GridLength(220);
                await Idle(window);
                Check(addressBits.All(b => b.ActualWidth >= 17) && deviceAddress.ActualWidth >= 32, "address controls fit minimum sidebar width");
                Capture(window, Path.Combine(output, "i2c-narrow.png"));
                Find<Grid>(window, "WorkArea").ColumnDefinitions[0].Width = new GridLength(paneWidth);
                Call(window, "SelectChip", catalog.SelectableChips.First(c => c.Model == "W25Q64JVSSIQ"));
                await Idle(window);
                Capture(window, Path.Combine(output, "main-minimum.png"));
                Check(window.Activate(), "presentation window is active for divider keyboard and mouse checks");
                await Task.Delay(200);
                await Idle(window);
                await (Task)Call(window, "CheckPaneResizingAsync", output)!;
                Check(true, "pane resizing at normal and minimum sizes");
                await File.WriteAllTextAsync(Path.Combine(output, "presentation-test.txt"), $"PASS: {_checks} checks\nCatalog validation; per-chip features; I2C addressing and Byte R/W; SPD protection; AVR EEPROM and fuses; N76E partitions and configuration; cancellation and GPIO cleanup; Neo images; HEX status; themes; progress; pane resizing.\n");
            }
            catch (Exception error)
            {
                exit = 1;
                await File.WriteAllTextAsync(Path.Combine(output, "presentation-test.txt"), error.ToString());
                Console.Error.WriteLine(error);
            }
            finally
            {
                ((DispatcherTimer)Get(window, "_catalogTimer")!).Stop();
                Set(window, "_closeApproved", true);
                foreach (DocumentTab document in window.Documents) { document.Document.Discard(); document.Dispose(); }
                window.Documents.Clear();
                application.Shutdown(exit);
            }
        };
        return application.Run(window);
    }

    private static object? Call(object target, string name, params object?[] values)
    {
        try { return target.GetType().GetMethod(name, Private)!.Invoke(target, values); }
        catch (TargetInvocationException error) { throw error.InnerException!; }
    }
    private static object? Get(object target, string name) => target.GetType().GetField(name, Private)!.GetValue(target);
    private static void Set(object target, string name, object? value) => target.GetType().GetField(name, Private)!.SetValue(target, value);
    private static T Find<T>(MainWindow window, string name) => (T)window.FindName(name);
    private static Task Idle(Window window) => window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle).Task;
    private static void CheckDevicePlacement(MainWindow window)
    {
        Border bar = Find<Border>(window, "OperationBar"), devices = Find<Border>(window, "DeviceBar");
        Button registers = Find<Button>(window, "StatusRegisterMenuButton"), stop = Find<Button>(window, "CancelButton");
        Check(bar.IsAncestorOf(devices) && devices.TranslatePoint(new Point(), bar).X >=
            registers.TranslatePoint(new Point(registers.ActualWidth, 0), bar).X &&
            devices.TranslatePoint(new Point(devices.ActualWidth, 0), bar).X <= stop.TranslatePoint(new Point(), bar).X,
            "device controls are between SREG and stop");
        ComboBox selector = Find<ComboBox>(window, "DeviceList");
        double left = registers.TranslatePoint(new Point(registers.ActualWidth, 0), bar).X;
        double right = stop.TranslatePoint(new Point(), bar).X;
        Check(selector.Width == 220 && selector.ActualWidth == 220 &&
            Math.Abs(selector.TranslatePoint(new Point(selector.ActualWidth / 2, 0), bar).X - (left + right) / 2) < 1,
            "device selector keeps its fixed width and is centered between SREG and stop");
        Check(
            stop.TranslatePoint(new Point(stop.ActualWidth, stop.ActualHeight), bar).X <= bar.ActualWidth &&
            stop.TranslatePoint(new Point(stop.ActualWidth, stop.ActualHeight), bar).Y <= bar.ActualHeight,
            "device selector and stop fit the toolbar");
    }
    private static void Check(bool value, string label)
    {
        if (!value) throw new InvalidOperationException(label);
        _checks++;
    }
    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        if (parent is T item) yield return item;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            foreach (T child in Descendants<T>(VisualTreeHelper.GetChild(parent, i))) yield return child;
    }
    private static void Capture(FrameworkElement element, string path)
    {
        element.UpdateLayout();
        var image = new RenderTargetBitmap((int)element.ActualWidth, (int)element.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        var visual = new DrawingVisual();
        using (DrawingContext drawing = visual.RenderOpen())
            drawing.DrawRectangle(new VisualBrush(element), null, new Rect(0, 0, element.ActualWidth, element.ActualHeight));
        image.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var file = File.Create(path);
        encoder.Save(file);
    }
}
