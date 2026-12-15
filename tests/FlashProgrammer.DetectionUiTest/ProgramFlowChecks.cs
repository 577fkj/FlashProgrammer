using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using FlashProgrammer.App;
using FlashProgrammer.Chips;
using FlashProgrammer.Core.Programmers;
using FlashProgrammer.Devices;

internal static partial class Program
{
    private static void CheckProgramFlow(MainWindow main, ChipCatalog catalog, Backend backend, string directory)
    {
        var flow = (Button)main.FindName("ProgramFlowButton");
        var status = (Button)main.FindName("StatusRegisterButton");
        var areas = (ComboBox)main.FindName("NandAreaInput");
        var chipList = (ComboBox)main.FindName("ChipList");
        var readOnly = (CheckBox)main.FindName("ReadOnlyCheck");
        string[] names = ["NorFlowUnlockItem", "NorFlowEraseItem", "NorFlowBlankItem", "NorFlowWriteItem", "NorFlowVerifyItem", "NorFlowProtectItem"];
        MenuItem Item(string name) => (MenuItem)main.FindName(name);
        void Call(string name, params object[] values) => main.GetType().GetMethod(name, Private)!.Invoke(main, values);
        void Select(string bus) => Call("SelectChip", catalog.SelectableChips.First(chip => chip.TypeName == bus));
        void Refresh() => Call("RefreshNorButtons");
        void Options(params string[] selected)
        {
            foreach (string name in names) Item(name).IsChecked = selected.Contains(name);
            Refresh();
        }
        void Click(string name)
        {
            object control = main.FindName(name);
            if (control is MenuItem menu) menu.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            else ((Button)control).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            while ((bool)Field(main, "_busy").GetValue(main)!) { Pump(main); Thread.Sleep(1); }
            Pump(main);
        }
        void Visible(params string[] expected)
        {
            string[] actual = names.Where(name => Item(name).Visibility == Visibility.Visible).ToArray();
            Check(actual.SequenceEqual(expected),
                ((ChipEntry)chipList.SelectedItem).Model + " workflow: " + string.Join(", ", actual));
            Check(flow.Visibility == Visibility.Visible, "supported memory has the write dropdown while disconnected");
        }
        void CaptureMenu(string name, string file)
        {
            Click(name);
            var menu = name == "ProgramFlowButton" ? flow.ContextMenu! : status.ContextMenu!;
            var wait = System.Diagnostics.Stopwatch.StartNew();
            while (wait.ElapsedMilliseconds < 350) { Pump(main); Thread.Sleep(5); }
            Check(menu.IsOpen && menu.ActualWidth > 0, "production dropdown opens with visible menu items");
            main.GetType().GetMethod("CaptureElement", BindingFlags.Static | BindingFlags.NonPublic)!
                .Invoke(null, [menu, Path.Combine(directory, file)]);
            menu.IsOpen = false;
        }
        void Saved(params string[] expected)
        {
            string path = (string)Field(main, "_settingsPath").GetValue(main)!;
            var restored = new MainWindow(hardwareEnabled: false, backends: [], settingsPath: path);
            try
            {
                Check(names.Where(name => ((MenuItem)restored.FindName(name)).IsChecked).SequenceEqual(expected),
                    "saved workflow selection restores in a new window");
                Check(((CheckBox)restored.FindName("ReadOnlyCheck")).IsChecked != true,
                    "protection selection is independent of editor read-only mode");
            }
            finally { Field(restored, "_closeApproved").SetValue(restored, true); restored.Close(); }
        }

        Check(names.Select(name => Item(name).Header as string).SequenceEqual(
            new[] { "自动关-写保护", "清空", "查空", "编程", "校验", "自动开-写保护" }), "workflow labels and order");
        Check(names.Where(name => Item(name).IsChecked).SequenceEqual(new[] { "NorFlowWriteItem", "NorFlowVerifyItem" }),
            "missing settings preserve the default program and verify selections");
        Options("NorFlowWriteItem", "NorFlowVerifyItem");
        Select("SPI NOR");
        Visible(names);
        Select("I2C EEPROM");
        Visible("NorFlowEraseItem", "NorFlowBlankItem", "NorFlowWriteItem", "NorFlowVerifyItem");
        Check(status.Visibility == Visibility.Collapsed, "I2C EEPROM has no SREG entry");
        CaptureMenu("ProgramFlowButton", "i2c-program-flow.png");
        Select("SPI EEPROM");
        Visible(names);
        Select("Microwire");
        Visible("NorFlowEraseItem", "NorFlowBlankItem", "NorFlowWriteItem", "NorFlowVerifyItem");
        Check(status.Visibility == Visibility.Collapsed, "Microwire has no status-register menu");
        Select("SPI NAND");
        Visible(names);
        Click("NorFlowWriteItem");
        Saved("NorFlowWriteItem", "NorFlowVerifyItem");
        Check(names.Where(name => name is "NorFlowEraseItem" or "NorFlowBlankItem" or "NorFlowVerifyItem")
            .All(name => Item(name).IsChecked && !Item(name).IsEnabled), "NAND programming retains its required erase, blank and readback steps");
        areas.SelectedIndex = 1;
        Visible(names);
        CaptureMenu("ProgramFlowButton", "nand-program-flow.png");
        Item("NorFlowWriteItem").IsChecked = false;
        Click("NorFlowWriteItem");
        Visible("NorFlowUnlockItem", "NorFlowWriteItem", "NorFlowProtectItem");
        areas.SelectedIndex = 2;
        Visible("NorFlowUnlockItem", "NorFlowEraseItem", "NorFlowWriteItem", "NorFlowProtectItem");
        areas.SelectedIndex = 0;
        Visible(names);
        Select("SPI NOR");
        Check(!Item("NorFlowEraseItem").IsChecked && !Item("NorFlowBlankItem").IsChecked && Item("NorFlowVerifyItem").IsChecked,
            "leaving NAND restores independent selections");

        ChipEntry readOnlyNor = catalog.SelectableChips.First(chip => chip.TypeName == "SPI NOR" && chip.ReadOpcode is not null && !chip.WritesAllowed);
        Call("SelectChip", readOnlyNor);
        Visible("NorFlowBlankItem", "NorFlowVerifyItem");
        Call("SelectChip", catalog.SelectableChips.First(chip => chip.Model == "AT34C02"));
        Check(Item("NorFlowUnlockItem").Visibility != Visibility.Visible, "permanent SPD protection cannot be cleared");
        Call("SelectChip", catalog.SelectableChips.First(chip => chip.Model == "AT34C04"));
        Visible("NorFlowUnlockItem");
        Call("SelectChip", catalog.SelectableChips.First(chip => chip.Model == "ATmega328P" && chip.AvrOptions is not null));
        Visible("NorFlowEraseItem", "NorFlowBlankItem", "NorFlowWriteItem", "NorFlowVerifyItem");
        Call("SelectChip", catalog.SelectableChips.First(chip => chip.Model == "N76E003" && chip.McuOptions is not null));
        Visible("NorFlowEraseItem", "NorFlowBlankItem", "NorFlowWriteItem", "NorFlowVerifyItem");
        Call("SelectChip", catalog.SelectableChips.First(chip => chip.TypeName == "AVR" && chip.AvrOptions is null));
        Check(flow.Visibility == Visibility.Collapsed && status.Visibility == Visibility.Collapsed && !flow.ContextMenu!.IsOpen,
            "unsupported programming algorithms hide their menus");
        Select("SPI NOR");
        foreach (string name in names)
        {
            Options(name); Click(name); Saved(name);
        }
        Options(names);
        Click("NorFlowProtectItem");
        Saved(names);
        Select("I2C EEPROM");
        Call("SaveSettings");
        Saved(names);
        Select("SPI NOR");
        Options(); Click("NorFlowWriteItem"); Saved();

        var manager = (ProgrammerManager)Field(main, "_programmers").GetValue(main)!;
        Wait(manager.ConnectAsync(backend.Device), main);
        Field(main, "_hardwareEnabled").SetValue(main, true);
        Field(main, "_messageBoxOverride").SetValue(main,
            new Func<string, string, MessageBoxButton, MessageBoxImage, MessageBoxResult>((_, _, _, _) => MessageBoxResult.Yes));
        Select("SPI NOR"); backend.Kind = "SPI NOR";
        NorStatusProfile norStatus = NorStatusProfile.FromCatalog(catalog, (ChipEntry)chipList.SelectedItem);
        var definition = new ChipStatusDefinition("test", "test", "model", 2,
            norStatus.Registers.Select(register => new ChipStatusRegisterDefinition(register.Index, register.Name,
                register.ReadOpcode.ToString("X2"), 1, 0, Enumerable.Repeat("", 8).ToArray())).ToArray(), [new("01", [0, 1])]);
        var norSpi = new StatusSpi(definition) { Id = [0xEF, 0x40, 0x17], Values = [0x18, 0x42, 0x60] };
        backend.StatusSpiOverride = norSpi;
        backend.NorMemoryEnabled = false;
        Options("NorFlowProtectItem");
        Click("WriteButton");
        Check(norSpi.Values.SequenceEqual(new byte[] { 0x1C, 2, 0x60 }),
            "NOR protection-only flow does not require memory reading support");
        backend.NorMemoryEnabled = true;
        Options("NorFlowUnlockItem", "NorFlowBlankItem", "NorFlowProtectItem");
        Click("WriteButton");
        Check(norSpi.Values.SequenceEqual(new byte[] { 0x1C, 2, 0x60 }) &&
            ((TextBlock)main.FindName("StatusText")).Text.Contains("自动关-写保护 → 查空 → 自动开-写保护"),
            "NOR workflow toggles BP, clears CMP and preserves unrelated bits in selected order");
        Options("NorFlowUnlockItem", "NorFlowProtectItem");
        readOnly.IsChecked = true;
        int norCalls = norSpi.Calls;
        Click("WriteButton");
        Check(norSpi.Calls == norCalls, "read-only rejects both NOR protection stages before transactions");
        readOnly.IsChecked = false;
        Options("NorFlowUnlockItem", "NorFlowBlankItem", "NorFlowProtectItem");
        backend.FailNorRead = true;
        Click("WriteButton");
        Check(norSpi.Values[0] == 0 && norSpi.Values[1] == 2 &&
            ((TextBlock)main.FindName("StatusText")).Text.StartsWith("失败："),
            "failed NOR blank check stops before enabling write protection");
        backend.FailNorRead = false;
        backend.StatusSpiOverride = null;
        Select("SPI NAND"); backend.Kind = "SPI NAND";
        Refresh();
        Check(Item("NandReadProtectionButton").Visibility == Visibility.Visible && Item("NorReadStatusItem").Visibility == Visibility.Collapsed &&
            Item("SerialReadStatusButton").Visibility == Visibility.Collapsed && !Item("NandWriteStatusItem").IsEnabled,
            "NAND SREG shows its own read/write entries and requires reading before modifying protection");
        Click("StatusRegisterButton");
        Check(((TextBlock)main.FindName("NandProtectionOutput")).Text.Contains("A0=04") && Item("NandWriteStatusItem").IsEnabled,
            "NAND SREG button reads feature registers");
        CaptureMenu("StatusRegisterMenuButton", "nand-sreg.png");
        Click("NandProtectButton");
        Check(backend.NandProtection == 0x7C, "NAND protection submenu writes BP and preserves TB");
        Click("NandUnprotectButton");
        Check(backend.NandProtection == 4, "NAND protection submenu clears BP and preserves TB");
        Options("NorFlowUnlockItem", "NorFlowProtectItem");
        Click("WriteButton");
        Check(backend.NandProtection == 0x7C && ((TextBlock)main.FindName("StatusText")).Text.Contains("自动关-写保护 → 自动开-写保护"),
            "NAND workflow closes then opens write protection");
        Options("NorFlowUnlockItem", "NorFlowEraseItem");
        int nandTransfers = backend.Transfers;
        Click("WriteButton");
        Check(backend.Transfers == nandTransfers, "NAND modification without a bound bad-block map stops before unlocking");
        Check(!Children((DependencyObject)main.FindName("NandReadPanel")).OfType<Button>()
            .Any(button => button.Tag as string is "ProtectionRead" or "ProtectionAll" or "ProtectionNone"), "left NAND pane contains no duplicate protection controls");

        Select("SPI EEPROM"); backend.Kind = "SPI EEPROM";
        Click("SerialReadStatusButton");
        Click("SerialProtectButton");
        Check(backend.Status == 0x8C, "SPI EEPROM SREG protection preserves WPEN");
        Click("SerialUnprotectButton");
        Check(backend.Status == 0x80, "SPI EEPROM SREG unprotect preserves WPEN");
        CaptureMenu("StatusRegisterMenuButton", "spi-eeprom-sreg.png");
        readOnly.IsChecked = true;
        Check(Item("SerialReadStatusButton").IsEnabled && !Item("SerialWriteStatusItem").IsEnabled,
            "read-only permits status reads and disables protection changes");
        readOnly.IsChecked = false;

        Options("NorFlowProtectItem");
        Click("WriteButton");
        Check(backend.Status == 0x8C && readOnly.IsChecked != true,
            "automatic protection changes chip BP without enabling editor read-only mode");
        readOnly.IsChecked = true;
        int protectTransfers = backend.Transfers;
        Click("WriteButton");
        Check(backend.Transfers == protectTransfers, "read-only blocks automatic chip protection");
        readOnly.IsChecked = false;

        Options("NorFlowUnlockItem", "NorFlowBlankItem");
        backend.BlankMemory = true;
        Click("WriteButton");
        string log = LogText(main);
        Check(log.Contains("SPI EEPROM 流程完成：自动关-写保护 → 查空") && !log.Contains("SPI EEPROM 流程：编程"),
            "write button awaits exactly the selected non-NOR stages and reports completion");
        Options("NorFlowUnlockItem", "NorFlowEraseItem", "NorFlowBlankItem", "NorFlowProtectItem");
        backend.AllowFill = true;
        Click("WriteButton");
        Check(backend.Status == 0x8C && backend.ProgramCommands > 0 &&
            ((TextBlock)main.FindName("StatusText")).Text.Contains("自动关-写保护 → 清空 → 查空 → 自动开-写保护"),
            "SPI EEPROM clears FF and opens protection only after successful blank checking");
        backend.AllowFill = false;
        backend.BeforeMemoryRead = () => ((Button)main.FindName("CancelButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Options("NorFlowBlankItem");
        Click("WriteButton");
        Check(((TextBlock)main.FindName("StatusText")).Text.StartsWith("已取消"), "cancellation stops the workflow without a success report");
        backend.BeforeMemoryRead = null;
        Select("I2C EEPROM"); backend.Kind = "I2C EEPROM";
        ChipEntry i2cChip = (ChipEntry)chipList.SelectedItem;
        backend.I2cWordBytes = i2cChip.I2cEepromProtocol!.WordAddressBytes;
        backend.AllowFill = true;
        Options("NorFlowEraseItem", "NorFlowBlankItem");
        Click("WriteButton");
        Check(backend.I2cFillCommands > 0 && ((TextBlock)main.FindName("StatusText")).Text.Contains("流程完成：清空 → 查空"),
            "I2C EEPROM workflow awaits FF clearing and blank checking");
        backend.AllowFill = false;
        Options("NorFlowBlankItem");
        Click("WriteButton");
        Check(((TextBlock)main.FindName("StatusText")).Text.Contains("I2C EEPROM 流程完成：查空"), "I2C EEPROM executes its selected blank-check step");
        backend.BlankMemory = false;
        Click("WriteButton");
        Check(((TextBlock)main.FindName("StatusText")).Text.StartsWith("EEPROM 查空失败"), "I2C EEPROM mismatch does not report flow completion");
        Select("SPI EEPROM"); backend.Kind = "SPI EEPROM";
        Options("NorFlowBlankItem", "NorFlowWriteItem", "NorFlowProtectItem");
        backend.BlankMemory = false;
        var documentTask = FlashProgrammer.Core.Documents.BufferDocument.CreateAsync(32768, 0xA5);
        Wait(documentTask, main);
        var tab = (DocumentTab)main.GetType().GetMethod("Attach", Private)!.Invoke(main, [documentTask.Result, false])!;
        try
        {
            backend.ProgramCommands = 0;
            Options("NorFlowUnlockItem"); Click("WriteButton");
            Options("NorFlowBlankItem", "NorFlowWriteItem", "NorFlowProtectItem");
            Click("WriteButton");
            Check(backend.ProgramCommands == 0 && backend.Status == 0x80 && ((TextBlock)main.FindName("StatusText")).Text.StartsWith("失败："),
                "failed blank check stops before programming and enabling protection");
            Options("NorFlowUnlockItem", "NorFlowWriteItem");
            var shortTask = FlashProgrammer.Core.Documents.BufferDocument.CreateAsync(1, 0xFF);
            Wait(shortTask, main);
            var shortTab = (DocumentTab)main.GetType().GetMethod("Attach", Private)!.Invoke(main, [shortTask.Result, false])!;
            int transfers = backend.Transfers;
            Click("WriteButton");
            Check(backend.Transfers == transfers, "invalid image length is rejected before unlocking the chip");
            main.Documents.Remove(shortTab); shortTab.Document.Discard(); shortTab.Dispose();
            ((TabControl)main.FindName("EditorTabs")).SelectedItem = tab;
            Options("NorFlowUnlockItem");
            readOnly.IsChecked = true;
            Click("WriteButton");
            Check(backend.Transfers == transfers, "read-only blocks a modifying workflow before bus I/O");
            readOnly.IsChecked = false;
            Options(); transfers = backend.Transfers;
            Click("WriteButton");
            Check(backend.Transfers == transfers, "an empty workflow performs no transactions");
        }
        finally { main.Documents.Remove(tab); tab.Document.Discard(); tab.Dispose(); }
        Call("SelectChip", catalog.SelectableChips.First(chip => chip.Model == "AT34C04"));
        backend.Kind = "I2C SPD";
        Options("NorFlowUnlockItem");
        Field(main, "_messageBoxOverride").SetValue(main,
            new Func<string, string, MessageBoxButton, MessageBoxImage, MessageBoxResult>((_, _, _, _) => MessageBoxResult.No));
        int spdTransfers = backend.Transfers;
        Click("WriteButton");
        Check(backend.Transfers == spdTransfers && backend.SpdClearCommands == 0,
            "SPD automatic protection release requires external voltage confirmation");
        Field(main, "_messageBoxOverride").SetValue(main,
            new Func<string, string, MessageBoxButton, MessageBoxImage, MessageBoxResult>((_, _, _, _) => MessageBoxResult.Yes));
        Click("WriteButton");
        Check(backend.SpdClearCommands == 1 && ((TextBlock)main.FindName("StatusText")).Text.Contains("流程完成：自动关-写保护"),
            "SPD workflow awaits the supported reversible protection release");
        Select("SPI NOR");
        Check(Item("NorReadStatusItem").Visibility == Visibility.Visible && Item("NandReadProtectionButton").Visibility == Visibility.Collapsed &&
            Item("SerialReadStatusButton").Visibility == Visibility.Collapsed, "returning to NOR restores its SREG entries");
        Field(main, "_busy").SetValue(main, true); Refresh();
        Check(!flow.IsEnabled && names.All(name => !Item(name).IsEnabled) && !status.IsEnabled, "busy state disables workflow and SREG actions");
        Field(main, "_busy").SetValue(main, false); Refresh();
        Wait(manager.DisconnectAsync(), main);
    }
}
