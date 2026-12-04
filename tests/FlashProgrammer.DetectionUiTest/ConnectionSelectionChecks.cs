using System.Diagnostics;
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
    private static void CheckConnectionSelection(MainWindow main, ChipCatalog catalog, Backend backend)
    {
        var manager = (ProgrammerManager)Field(main, "_programmers").GetValue(main)!;
        Field(main, "_hardwareEnabled").SetValue(main, true);
        Field(main, "_messageBoxOverride").SetValue(main,
            new Func<string, string, MessageBoxButton, MessageBoxImage, MessageBoxResult>((_, _, _, _) => MessageBoxResult.OK));
        ((CheckBox)main.FindName("AutoConnectCheck")).IsChecked = true;
        Discover();
        ProgrammerConnection original = manager.Current!;
        Check(original is not null && backend.Opens == 1, "automatic discovery opens one adapter");
        int scans = backend.Scans, checks = backend.ConnectionChecks;
        Discover();
        Check(manager.Current == original && backend.Scans == scans && backend.Opens == 1 &&
            backend.ConnectionChecks == checks + 1, "healthy discovery checks presence without reopening or bus I/O");

        backend.Present = false;
        Discover();
        Check(manager.Current is null && !manager.HasOwnedAdapter && backend.Closes == 1 &&
            manager.LastScan.Devices.Count == 0, "unplug releases the stale session");
        backend.Present = true;
        backend.DeviceIndex = 3;
        Discover();
        Check(manager.Current is { Device.Index: 3 } && manager.Current.SessionId != original!.SessionId && backend.Opens == 2,
            "replug automatically opens a new session at the new index");
        ProgrammerConnection reconnected = manager.Current!;
        backend.ConnectionAlive = false;
        backend.DeviceIndex = 4;
        Discover();
        Check(manager.Current is { Device.Index: 4 } && manager.Current.SessionId != reconnected.SessionId &&
            backend.Opens == 3 && backend.Closes == 2 && backend.Transfers == 0,
            "a replug between discovery ticks replaces the stale session without target-chip transfers");
        Expect<InvalidOperationException>(() => manager.ReadNorJedecIdAsync(expectedSessionId: original!.SessionId));
        Check(backend.Transfers == 0, "old operations cannot use the reconnected adapter");

        backend.ConnectionAlive = false;
        backend.FailClose = true;
        Expect<IOException>(() => manager.AutoConnectAsync());
        int opens = backend.Opens;
        Check(manager.RequiresCleanup && manager.HasOwnedAdapter, "failed cleanup retains adapter ownership");
        Expect<InvalidOperationException>(() => manager.AutoConnectAsync());
        Check(backend.Opens == opens, "automatic discovery never opens an adapter while cleanup is pending");
        backend.FailClose = false;
        Wait(manager.DisconnectAsync(), main);
        Discover();
        Check(manager.Current is not null && !manager.RequiresCleanup, "successful cleanup permits reconnection");
        using (var cancelled = new CancellationTokenSource())
        {
            cancelled.Cancel();
            checks = backend.ConnectionChecks;
            Expect<OperationCanceledException>(() => manager.AutoConnectAsync(cancelled.Token));
            Check(manager.Current is not null && backend.ConnectionChecks == checks, "cancellation leaves the connected session intact");
        }
        Console.WriteLine("PASS: unplug, replug, changed index, stale session, cleanup failure and cancellation.");

        ConstructorInfo imported = typeof(ChipEntry).GetConstructors(Private).Single(constructor => constructor.GetParameters().Length == 9);
        ChipEntry Make(string key, string model, string bus, long capacity)
            => (ChipEntry)imported.Invoke([key, "MACRONIX", model, bus, "C22016", capacity, 256L, 3300, null]);
        ChipEntry selected = Make("reconnect-mx25l3205", "MX25L3205", "SPI_NOR", 4_194_304);
        ChipEntry limit = Make("read-limit", "NOR 16 MiB", "SPI_NOR", 16_777_216);
        ChipEntry large = Make("read-large", "NOR 32 MiB", "SPI_NOR", 33_554_432);
        ChipEntry empty = Make("read-empty", "NOR unknown capacity", "SPI_NOR", 0);
        ChipEntry dataFlash = Make("read-dataflash", "DataFlash", "SPI_DATAFLASH", 4_194_304);
        ChipEntry[] additions = [selected, limit, large, empty, dataFlash];
        var currentChips = catalog.SelectableChips.Concat(additions).ToArray();
        typeof(ChipCatalog).GetField("<SelectableChips>k__BackingField", Private)!.SetValue(catalog, Array.AsReadOnly(currentChips));
        Call("RefreshChipTypes");
        Call("RefreshChipSelection");
        var chipList = (ComboBox)main.FindName("ChipList");
        var busList = (ComboBox)main.FindName("BusList");
        var createPlan = main.GetType().GetMethods(Private).Concat(main.GetType().GetMethods(BindingFlags.Static | BindingFlags.NonPublic))
            .Single(method => method.Name == "CreateNorReadPlan" && method.GetParameters().Length == 6);
        foreach (ChipEntry chip in new[] { selected, limit })
        {
            Call("SelectChip", chip);
            Check(ReferenceEquals(chipList.SelectedItem, chip), chip.Model + " is selected from the current catalog");
            Check(CanStart(), chip.Model + " can start a read after manual selection: " + LogText(main));
            var plan = (NorReadPlan)createPlan.Invoke(null, [catalog, chip, 0L, chip.CapacityBytes, chip.CapacityBytes, 60_000_000])!;
            Check(plan.Command == NorReadCommand.Read03 && plan.ClockIndex == 7 && plan.Length == chip.CapacityBytes && !chip.WritesAllowed,
                chip.Model + " has bounded three-byte read metadata without a programming profile");
            try { NorProgramProfile.FromCatalog(catalog, chip); throw new InvalidOperationException("Imported programming was accepted."); }
            catch (ArgumentException) { }
        }
        foreach (ChipEntry chip in new[] { large, empty, dataFlash })
            Check(chip.ReadOpcode is null && chip.AddressStrategy is null, "unsupported addressing and capacity do not acquire a read profile");

        Call("SelectChip", selected);
        ChipEntry stale = Make(selected.Key, selected.Model, selected.Bus, selected.CapacityBytes);
        Call("SelectChip", stale);
        Check(ReferenceEquals(chipList.SelectedItem, selected) && CanStart(), "selection resolves an older catalog entry to the current entry");
        Field(main, "_chipSelectionOverride").SetValue(main,
            new Func<IReadOnlyList<ChipEntry>, ChipEntry?>(choices => choices.Contains(selected) ? selected : null));
        Call("ApplyDetection", "SPI NOR", new byte[] { 0xC2, 0x20, 0x16 }, null);
        Check(ReferenceEquals(chipList.SelectedItem, selected) && CanStart(), "C22016 identification retains a readable MX25L3205 selection");
        backend.NorReads.Clear();
        ((Button)main.FindName("BlankCheckNorButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Pump(main);
        Check(!(bool)Field(main, "_busy").GetValue(main)! && backend.NorReads.Count == 64 &&
            backend.NorReads.Sum(read => read.Length) == selected.CapacityBytes &&
            backend.NorReads.All(read => read.Command == NorReadCommand.Read03 && read.Length <= NorReadPlan.ChunkBytes && read.Clock == 7),
            "the shared toolbar reads all 4 MiB with the selected imported NOR profile");
        Check(backend.NorReads[^1].Address + backend.NorReads[^1].Length == selected.CapacityBytes,
            "the final read ends at the selected capacity");
        backend.NorReads.Clear();
        int documents = main.Documents.Count;
        ((Button)main.FindName("ReadNorButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var timeout = Stopwatch.StartNew();
        do { Pump(main); Thread.Sleep(1); }
        while ((bool)Field(main, "_busy").GetValue(main)! && timeout.Elapsed < TimeSpan.FromSeconds(30));
        Check(!(bool)Field(main, "_busy").GetValue(main)! && main.Documents.Count == documents + 1,
            "the read button completes and creates a new document after selecting MX25L3205");
        DocumentTab read = main.Documents.Last();
        Check(read.Document.Length == selected.CapacityBytes && !read.IsReading && !read.IsPartialRead &&
            ByteAt(read.Document, 0) == 0xFF && ByteAt(read.Document, read.Document.Length - 1) == 0xFF &&
            backend.NorReads.Count == 64 && backend.NorReads.Sum(chunk => chunk.Length) == selected.CapacityBytes,
            "the completed document contains every byte from the 4 MiB read");
        main.Documents.Remove(read);
        read.Document.Discard();
        read.Dispose();
        busList.SelectedItem = "SPI NOR";
        Check(!LogText(main).Contains("请选择有效芯片配置。", StringComparison.Ordinal),
            "valid imported selection does not produce a chip-configuration rejection");
        Console.WriteLine("PASS: manual and detected MX25L3205, current-catalog selection, capacity bounds and complete NOR reads.");
        Wait(manager.DisconnectAsync(), main);

        object? Call(string name, params object?[] values) => main.GetType().GetMethod(name, Private)!.Invoke(main, values);
        bool CanStart() => (bool)Call("CanStartProgrammerOperation", "SPI NOR", true, false, null, true)!;
        void Discover() => Wait((Task)Call("DiscoverAsync", true)!, main);
        void Expect<T>(Func<Task> action) where T : Exception
        {
            try { Wait(action(), main); }
            catch (T) { return; }
            throw new InvalidOperationException("Expected " + typeof(T).Name);
        }
    }
}
