using System.Collections;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using FlashProgrammer.App;
using FlashProgrammer.Chips;
using FlashProgrammer.Core.Programmers;
using FlashProgrammer.Devices;

internal static partial class Program
{
    private static void CheckStatusReconnect(MainWindow main, ChipCatalog catalog, Backend backend)
    {
        Wait(CheckCatalogStatusAsync(catalog), main);
        Wait(CheckStatusProtocolsAsync(catalog), main);
        CheckLostCh347Session();
        var timer = (DispatcherTimer)Field(main, "_discoveryTimer").GetValue(main)!;
        Check(timer.Interval == TimeSpan.FromSeconds(1), "discovery checks every second");
        var manager = (ProgrammerManager)Field(main, "_programmers").GetValue(main)!;
        Field(main, "_hardwareEnabled").SetValue(main, true);
        ((CheckBox)main.FindName("AutoConnectCheck")).IsChecked = true;
        Wait((Task)main.GetType().GetMethod("DiscoverAsync", Private)!.Invoke(main, [true])!, main);
        ChipEntry chip = catalog.SelectableChips.First(chip => chip.Model == "MX25L3205");
        main.GetType().GetMethod("SelectChip", Private)!.Invoke(main, [chip]);
        MenuItem read = (MenuItem)main.FindName("NorReadStatusItem"), write = (MenuItem)main.FindName("NorWriteStatusItem");
        Check(read.IsEnabled && write.IsEnabled && ((Button)main.FindName("StatusRegisterButton")).IsEnabled,
            "MX25L3205 enables status reads, edits and protection release");
        ((CheckBox)main.FindName("ReadOnlyCheck")).IsChecked = true;
        Check(read.IsEnabled && !write.IsEnabled && !((Button)main.FindName("StatusRegisterButton")).IsEnabled,
            "read-only permits status reads and blocks status writes");
        ((CheckBox)main.FindName("ReadOnlyCheck")).IsChecked = false;

        ProgrammerConnection original = manager.Current!;
        backend.ConnectionAlive = false;
        backend.DeviceIndex = 3;
        timer.Start();
        Task<bool> operation = (Task<bool>)main.GetType().GetMethod("ExecuteAsync", Private)!.Invoke(main,
            ["Reconnect check", new Func<CancellationToken, Task>(_ => Task.CompletedTask), true])!;
        Wait(operation, main);
        timer.Stop();
        Check(operation.Result && manager.Current is { Device.Index: 3 } && manager.Current.SessionId != original.SessionId &&
            backend.Closes == 1 && backend.Opens == 2 && backend.Transfers == 0,
            "operation completion reconnects immediately without target transfers");
        Wait(manager.ScanAsync(), main);
        Check(manager.LastScan.Issues.Count == 0, "a monitored healthy session does not report cached-presence warnings");
        backend.ConnectionAlive = false;
        backend.FailClose = true;
        try { Wait(manager.AutoConnectAsync(), main); throw new Exception("Expected failed cleanup."); }
        catch (IOException) { }
        Check(manager.RequiresCleanup && backend.Opens == 2, "failed close retains ownership without opening another session");
        backend.FailClose = false;
        Wait(manager.DisconnectAsync(), main);
        Wait(manager.ConnectAsync(backend.Device), main);
        main.GetType().GetMethod("RefreshProgrammerView", Private)!.Invoke(main, null);
        var statusSpi = new StatusSpi(chip.StatusRegisters!);
        backend.StatusSpiOverride = statusSpi;
        Field(main, "_messageBoxOverride").SetValue(main,
            new Func<string, string, MessageBoxButton, MessageBoxImage, MessageBoxResult>((_, _, _, _) => MessageBoxResult.Yes));
        read.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Pump(main);
        Check(LogText(main).Contains("SR1=11011100 (DC)"), "SREG menu reads MX25L3205");
        ((Button)main.FindName("StatusRegisterButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Pump(main);
        Check(statusSpi.Values[0] == 0xC0, "protection release clears all four BP bits and retains CP/SRWD");

        Exception? editorError = null;
        bool edited = false;
        var inspect = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
        inspect.Tick += async (_, _) =>
        {
            Window? editor = main.OwnedWindows.Cast<Window>().SingleOrDefault(window => window.Title == "SREG · MX25L3205");
            if (editor is null) return;
            inspect.Stop();
            try
            {
                Check(!timer.IsEnabled, "device discovery pauses while the status editor is open");
                await (Task)editor.GetType().GetMethod("ReadForTestAsync", Private)!.Invoke(editor, null)!;
                Check((bool)editor.GetType().GetProperty("ReadOnlyFieldsDisabledForTest", Private)!.GetValue(editor)!,
                    "editor protects noneditable register fields");
                ((TextBox)editor.GetType().GetMethod("RegisterHexForTest", Private)!.Invoke(editor, [0])!).Text = "C4";
                await (Task)editor.GetType().GetMethod("WriteForTestAsync", Private)!.Invoke(editor, null)!;
                Check(statusSpi.Values[0] == 0xC4, "SREG editor writes and verifies the selected value");
                edited = true;
            }
            catch (Exception error) { editorError = error; }
            finally { editor.Close(); }
        };
        timer.Start(); inspect.Start();
        try { write.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent)); Pump(main); }
        finally { inspect.Stop(); timer.Stop(); }
        if (editorError is not null) throw editorError;
        Check(edited, "SREG write menu opens the production editor");
        backend.StatusSpiOverride = null;
        Wait(manager.DisconnectAsync(), main);
    }

    private static async Task CheckCatalogStatusAsync(ChipCatalog catalog)
    {
        using var source = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(catalog.FilePath));
        var ids = source.RootElement.GetProperty("chips").EnumerateArray().ToDictionary(
            chip => chip.GetProperty("key").GetString()!, chip => chip.GetProperty("idMatch").EnumerateArray()
                .Where(match => match.GetProperty("value").GetString()!.Length == 6 && match.GetProperty("mask").GetString() == "FFFFFF")
                .Select(match => Convert.FromHexString(match.GetProperty("value").GetString()!)).FirstOrDefault());
        int count = 0;
        foreach (ChipEntry chip in catalog.SelectableChips.Where(chip => chip.Bus == "SPI_NOR" && chip.StatusRegisters is not null &&
                     chip.NorStatusProtocol is null && chip.NorStatusEditorProtocol is null))
        {
            NorStatusProfile profile = NorStatusProfile.FromCatalog(catalog, chip);
            Check(profile.Registers.Count == chip.StatusRegisters!.Registers.Count, chip.Model + " status layout");
            Check(profile.Registers.SelectMany(register => register.Fields).Where(field => field.Editable)
                .All(field => field.Key is "BP" or "CMP"), "imported status layouts edit protection fields only");
            count++;
        }
        Check(count > 1500, "catalog-defined status profiles are available across imported models");
        foreach (string model in new[] { "MX25L3205", "MX25L3205A", "MX25L3205D" })
        {
            ChipEntry chip = catalog.SelectableChips.First(chip => chip.Model == model);
            NorStatusProfile profile = NorStatusProfile.FromCatalog(catalog, chip);
            Check(profile.Registers[0].EditableMask == 0x3C && profile.CanWriteProtection && !chip.WritesAllowed,
                model + " protection fields are independent of memory programming support");
            var spi = new StatusSpi(chip.StatusRegisters!);
            NorStatusSnapshot before = await NorStatusRegisters.ReadAsync(profile, spi);
            Check(before == new NorStatusSnapshot(0xDC, 0, 0), model + " reads SR1");
            NorStatusSnapshot after = await NorStatusRegisters.WriteAsync(profile, before, new(0xC0, 0, 0), true, spi);
            Check(after.Sr1 == 0xC0 && spi.Writes.Single().SequenceEqual(new byte[] { 1, 0xC0 }),
                model + " writes one register and preserves CP and SRWD");
            int commands = spi.Calls;
            await RejectAsync<InvalidOperationException>(() => NorStatusRegisters.WriteAsync(profile, after, new(0x40, 0, 0), true, spi));
            Check(spi.Calls == commands, "immutable status bits fail before I/O");
            spi.Id = [0, 0, 0];
            await RejectAsync<IOException>(() => NorStatusRegisters.ReadAsync(profile, spi));
            spi.Id = [0xC2, 0x20, 0x16];
            spi.Values[0] = 0xC1;
            await RejectAsync<InvalidOperationException>(() => NorStatusRegisters.WriteAsync(profile, new(0xC1, 0, 0), new(0xC5, 0, 0), true, spi));
            spi.Values[0] = 0xC0;
            spi.IgnoreWriteEnable = true;
            await RejectAsync<NorStatusWriteException>(() => NorStatusRegisters.WriteAsync(profile, new(0xC0, 0, 0), new(0xC4, 0, 0), true, spi));
            Check(spi.Writes.Count == 1, "WREN failure sends no status write");
            spi.IgnoreWriteEnable = false;
            spi.IgnoreWrite = true;
            await RejectAsync<NorStatusWriteException>(() => NorStatusRegisters.WriteAsync(profile, new(0xC0, 0, 0), new(0xC4, 0, 0), true, spi));
            Check(spi.Writes.Count == 2, "readback failure does not retry writing");
        }
        foreach (ChipEntry chip in catalog.SelectableChips.Where(chip => chip.Bus == "SPI_NOR" && chip.StatusRegisters is not null &&
                     chip.NorStatusProtocol is null && chip.NorStatusEditorProtocol is null && ids[chip.Key] is not null)
                     .DistinctBy(chip => string.Join(";", chip.StatusRegisters!.Registers.Select(register =>
                         $"{register.ReadCommand}/{register.ReadLength}/{register.ReadByteIndex}")) + ":" +
                         string.Join(";", chip.StatusRegisters.WriteCommands.Select(write => write.Command + string.Join(",", write.Registers)))))
        {
            NorStatusProfile profile = NorStatusProfile.FromCatalog(catalog, chip);
            var spi = new StatusSpi(chip.StatusRegisters!) { Id = ids[chip.Key] ?? throw new Exception("No exact test ID.") };
            spi.Values[0] = 0; spi.Values[1] = 0; spi.Values[2] = 0;
            NorStatusSnapshot before = await NorStatusRegisters.ReadAsync(profile, spi);
            var desired = new NorStatusSnapshot(profile.Registers[0].EditableMask,
                profile.Registers.Count > 1 ? profile.Registers[1].EditableMask : (byte)0,
                profile.Registers.Count > 2 ? profile.Registers[2].EditableMask : (byte)0);
            if (profile.CanWriteProtection)
                Check(await NorStatusRegisters.WriteAsync(profile, before, desired, true, spi) == desired,
                    chip.Model + " catalog read offsets and grouped status writes");
        }
        Console.WriteLine($"PASS: {count} catalog status profiles; MX25L3205 read/write and failure checks.");
        foreach (string model in new[] { "W25Q64JVSSIQ", "GD25Q80C", "W25Q32BV" })
        {
            ChipEntry chip = catalog.Chips.Single(chip => chip.Model == model);
            NorStatusProfile profile = NorStatusProfile.FromCatalog(catalog, chip);
            var definition = new ChipStatusDefinition("test", model, "model", 2,
                profile.Registers.Select(register => new ChipStatusRegisterDefinition(register.Index, register.Name,
                    register.ReadOpcode.ToString("X2"), 1, 0, Enumerable.Repeat("", 8).ToArray())).ToArray(),
                [new("01", [0, 1])]);
            var spi = new StatusSpi(definition) { Id = ids[chip.Key]!, Values = [0, 2, 0] };
            if (profile.EditorProtocol.ManualTargetConfirmation)
            {
                await RejectAsync<InvalidOperationException>(() => NorStatusRegisters.ReadAsync(profile, spi));
                Check(spi.Calls == 0, "reviewed manual status targets retain their confirmation check");
            }
            NorStatusSnapshot before = await NorStatusRegisters.ReadAsync(profile, spi, manualTargetConfirmed: true);
            var desired = before with { Sr1 = 0x1C };
            Check(await NorStatusRegisters.WriteAsync(profile, before, desired, true, spi, manualTargetConfirmed: true) == desired &&
                spi.Writes.Single().SequenceEqual(new byte[] { 1, 0x1C, 2 }), model + " preserves its reviewed paired write protocol");
            if (profile.EditorProtocol.VolatileWrite)
                Check(spi.VolatileEnables == 1 && spi.WriteEnables == 0, "reviewed volatile writes use 50h only");
            else Check(spi.WriteEnables == 1 && spi.VolatileEnables == 0, "reviewed nonvolatile writes use WREN");
            NorStatusSnapshot immutable = desired with { Sr1 = (byte)(desired.Sr1 ^ 1) };
            int calls = spi.Calls;
            await RejectAsync<InvalidOperationException>(() => NorStatusRegisters.WriteAsync(profile, desired, immutable, true, spi,
                manualTargetConfirmed: true));
            Check(spi.Calls == calls, "reviewed read-only bits are rejected before transfers");
        }

        static async Task RejectAsync<T>(Func<Task> action) where T : Exception
        {
            try { await action(); }
            catch (T) { return; }
            throw new Exception("Expected " + typeof(T).Name);
        }
    }

    private static void CheckLostCh347Session()
    {
        const BindingFlags shared = BindingFlags.Static | BindingFlags.NonPublic;
        Type type = typeof(Ch347Device), leaseType = type.GetNestedType("OpenLease", BindingFlags.NonPublic)!;
        var leases = (IDictionary)type.GetField("Leases", shared)!.GetValue(null)!;
        var device = new Ch347Device();
        var descriptor = new DeviceDescriptor(31, "status-reconnect-test", "id", "test", "test", "SPI", 2, 0, 3, 2, 0, 3, 1,
            500, 500, null, Ch347Device.InferCapabilities(2, 0, 3), null);
        var session = new Ch347ConnectionSession(Guid.NewGuid(), descriptor);
        object lease = Activator.CreateInstance(leaseType, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            null, [device, null], null)!;
        leaseType.GetProperty("Session")!.SetValue(lease, session);
        leaseType.GetProperty("ConnectionLost")!.SetValue(lease, true);
        Check(!leases.Contains(31u), "synthetic session slot is unused");
        leases.Add(31u, lease);
        Field(device, "_connection").SetValue(device, session);
        try
        {
            Check(!device.IsConnectionAliveAsync().GetAwaiter().GetResult(), "lost session remains unavailable without calling the native DLL");
            try { type.GetMethod("RevalidateDevice", shared)!.Invoke(null, [descriptor, CancellationToken.None]); throw new Exception("Expected rejection."); }
            catch (TargetInvocationException error) when (error.InnerException is IOException) { }
        }
        finally { leases.Remove(31u); Field(device, "_connection").SetValue(device, null); }
    }

    private sealed class StatusSpi(ChipStatusDefinition definition) : IProgrammerSpiDebugger
    {
        public bool CanDebugSpi => true;
        public byte[] Id = [0xC2, 0x20, 0x16];
        public byte[] Values = [0xDC, 0, 0];
        public List<byte[]> Writes = [];
        public bool IgnoreWriteEnable, IgnoreWrite;
        public int Calls, WriteEnables, VolatileEnables;
        public Task<byte[]> ExecuteSpiTransferAsync(SpiTransferKind kind, byte[] output, int inputLength,
            SpiDebugSettings? settings = null, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested(); Calls++;
            if (kind == SpiTransferKind.FullDuplex)
            {
                byte[] response = new byte[output.Length];
                if (output[0] == 0x9F) Id.CopyTo(response, 1);
                else
                {
                    foreach (ChipStatusRegisterDefinition register in definition.Registers)
                    {
                        byte[] command = Convert.FromHexString(register.ReadCommand);
                        if (output.AsSpan(0, command.Length).SequenceEqual(command))
                            response[command.Length + register.ReadByteIndex] = Values[register.Index];
                    }
                    if (output[0] == 5 && output.Length == 2) response[1] = Values[0];
                }
                return Task.FromResult(response);
            }
            Check(kind == SpiTransferKind.Write, "status uses full-duplex reads and explicit writes");
            if (output.SequenceEqual(new byte[] { 6 })) { WriteEnables++; if (!IgnoreWriteEnable) Values[0] |= 2; }
            else if (output.SequenceEqual(new byte[] { 0x50 })) VolatileEnables++;
            else
            {
                Writes.Add(output.ToArray());
                ChipStatusWriteDefinition write = definition.WriteCommands.First(write =>
                    output.AsSpan(0, Convert.FromHexString(write.Command).Length).SequenceEqual(Convert.FromHexString(write.Command)));
                int offset = Convert.FromHexString(write.Command).Length;
                if (!IgnoreWrite)
                    foreach (int register in write.Registers) Values[register] = output[offset++];
                Values[0] &= 0xFD;
            }
            return Task.FromResult(Array.Empty<byte>());
        }
    }
}
