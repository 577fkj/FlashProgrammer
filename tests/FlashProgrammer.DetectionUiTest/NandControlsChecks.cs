using System.IO;
using System.Reflection;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using FlashProgrammer.App;
using FlashProgrammer.Chips;
using FlashProgrammer.Core.Programmers;
using FlashProgrammer.Devices;

internal static partial class Program
{
    private static void CheckNandControls(MainWindow main, ChipCatalog catalog, Backend backend, string directory)
    {
        void Call(string name, params object[] values) => main.GetType().GetMethod(name, Private)!.Invoke(main, values);
        void Select(string bus) => Call("SelectChip", catalog.Chips.First(chip => chip.TypeName == bus));
        void Click(string name)
        {
            object control = main.FindName(name);
            if (control is MenuItem menu) menu.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            else ((Button)control).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            while ((bool)Field(main, "_busy").GetValue(main)!) { Pump(main); Thread.Sleep(1); }
            Pump(main);
        }
        T Run<T>(Task<T> task) { Wait(task, main); return task.GetAwaiter().GetResult(); }
        Exception Fails(Task task)
        {
            try { Wait(task, main); }
            catch (Exception error) { return error; }
            throw new InvalidOperationException("Expected NAND operation to fail.");
        }
        Backend Sim()
        {
            var fake = new Backend { Kind = "SPI NAND" };
            fake.ConnectAsync(fake.Device).GetAwaiter().GetResult();
            return fake;
        }
        SpiNandBadBlockMap? Map() => (SpiNandBadBlockMap?)Field(main, "_nandMap").GetValue(main);
        string Ecc() => ((TextBlock)main.FindName("NandEccStateText")).Text;

        Select("SPI NAND");
        var panel = (FrameworkElement)main.FindName("NandReadPanel");
        var areas = (ComboBox)main.FindName("NandAreaInput");
        var disableEcc = (CheckBox)main.FindName("NandRawCheck");
        var ignoreBad = (CheckBox)main.FindName("NandIgnoreBadBlocksCheck");
        var ignoreEcc = (CheckBox)main.FindName("NandIgnoreEccErrorsCheck");
        Check(main.FindName("NandTargetLabelInput") is null && main.FindName("NandFactoryMarkersCheck") is null,
            "NAND removes the target label and factory-marker assertion");
        Check(panel.IsVisible && ((TextBlock)main.FindName("NandOobSizeText")).Text == "64 B" && Ecc() == "未读取",
            "NAND shows catalog OOB size and an unread ECC state without bus access");
        Check(disableEcc.Content as string == "关闭 ECC" && ignoreBad.Content as string == "忽略坏块" &&
            ignoreEcc.Content as string == "忽略 ECC 错误" &&
            ((Button)main.FindName("NandCaptureMapButton")).Content as string == "扫描坏块" &&
            ((Button)main.FindName("NandReadLutButton")).Content as string == "读取坏块映射", "NAND control labels");
        Pump(main);
        double Y(FrameworkElement element) => element.TranslatePoint(new Point(), panel).Y;
        TextBlock title = Children(panel).OfType<TextBlock>().Single(text => text.Text == "读取区域");
        Check(Y((FrameworkElement)main.FindName("NandEccStateText")) < Y(title) && Y(title) < Y(areas) &&
            Y(areas) < Y(disableEcc) && Y(disableEcc) < Y(ignoreBad) && Y(ignoreBad) < Y(ignoreEcc),
            "NAND details precede the titled region selector and controls follow it");
        Check(backend.Transfers == 0, "NAND selection does not perform implicit SPI transfers");

        var manager = (ProgrammerManager)Field(main, "_programmers").GetValue(main)!;
        Wait(manager.ConnectAsync(backend.Device), main);
        Field(main, "_hardwareEnabled").SetValue(main, true);
        Field(main, "_messageBoxOverride").SetValue(main,
            new Func<string, string, MessageBoxButton, MessageBoxImage, MessageBoxResult>((_, _, _, _) => MessageBoxResult.OK));
        backend.Kind = "SPI NAND";
        Call("RefreshNorButtons");
        Click("StatusRegisterButton");
        Check(Ecc() == "开启 · 正常", "ECC display uses the hardware configuration and status");
        backend.NandEccStatus = 0x10; Click("StatusRegisterButton");
        Check(Ecc() == "开启 · 已纠正", "ECC display distinguishes corrected data");
        backend.NandEccStatus = 0x20; Click("StatusRegisterButton");
        Check(Ecc() == "开启 · 不可纠正", "ECC display distinguishes uncorrectable data");
        backend.NandEccStatus = 0;

        ChipEntry nand = (ChipEntry)((ComboBox)main.FindName("ChipList")).SelectedItem;
        SpiNandProgramProfile program = SpiNandProgramProfile.FromCatalog(catalog, nand);
        SpiNandReadProfile profile = program.ReadProfile;
        using var data = new MemoryStream();
        var sim = Sim(); sim.NandEccStatus = 0x20;
        Check(Fails(SpiNandReader.ReadMainAsync(profile, 0, 16, data, sim)) is SpiNandReadException { BytesWritten: 0, Status: 0x20 } &&
            !sim.NandDataRead, "uncorrectable ECC stops before cache data by default");
        SpiNandReadResult result = Run(SpiNandReader.ReadMainAsync(profile, 0, 16, data, sim, options: new(IgnoreEccErrors: true)));
        Check(result.BytesWritten == 16 && data.ToArray().SequenceEqual(Enumerable.Range(0, 16).Select(i => (byte)i)) &&
            sim.NandFeatureWrites.Count == 0, "ignoring ECC errors reads unchanged addresses without disabling ECC");

        data.SetLength(0); sim = Sim(); sim.NandEccStatus = 0x20;
        result = Run(SpiNandReader.ReadMainAsync(profile, 0, 16, data, sim, options: new(DisableEcc: true)));
        Check(result.CorrectedPages == 0 && sim.NandConfiguration == 0x18 &&
            sim.NandFeatureWrites.SequenceEqual(new[] { ((byte)0xB0, (byte)0x08), ((byte)0xB0, (byte)0x18) }),
            "disabling ECC temporarily changes B0 and restores it after reading");
        sim = Sim(); sim.NandFailRead = true;
        Check(Fails(SpiNandReader.ReadMainAsync(profile, 0, 16, data, sim, options: new(DisableEcc: true))) is SpiNandReadException &&
            sim.NandConfiguration == 0x18, "read failure restores ECC");
        using (var cancel = new CancellationTokenSource())
        {
            sim = Sim(); sim.BeforeMemoryRead = cancel.Cancel;
            Check(Fails(SpiNandReader.ReadMainAsync(profile, 0, 16, data, sim, token: cancel.Token, options: new(DisableEcc: true)))
                is OperationCanceledException && sim.NandConfiguration == 0x18, "cancellation restores ECC using a non-cancelled token");
        }
        sim = Sim(); sim.NandFailRestore = true;
        Check(Fails(SpiNandReader.ReadMainAsync(profile, 0, 16, data, sim, options: new(DisableEcc: true))) is IOException,
            "ECC restoration failure is reported");
        sim = Sim(); sim.NandFailRead = sim.NandFailRestore = true;
        Check(Fails(SpiNandReader.ReadMainAsync(profile, 0, 16, data, sim, options: new(DisableEcc: true))) is AggregateException { InnerExceptions.Count: 2 },
            "read and restoration failures are both retained");
        sim = Sim();
        Wait(sim.ExecuteSpiTransferAsync(SpiTransferKind.Write, [0x1F, 0xB0, 0x08], 0), main);
        sim.NandFeatureWrites.Clear();
        result = Run(SpiNandReader.ReadMainAsync(profile, 0, 16, data, sim, options: new(DisableEcc: true)));
        Check(result.BytesWritten == 16 && sim.NandConfiguration == 0x08 && sim.NandFeatureWrites.Count == 0,
            "explicit ECC-off reads preserve an already disabled ECC configuration");
        Check(Fails(SpiNandReader.ReadMainAsync(profile, 0, 16, data, sim)) is SpiNandReadException,
            "ordinary reads still require ECC-enabled mode");

        sim = Sim(); sim.NandBadBlock = 1; data.SetLength(0);
        Check(Fails(SpiNandReader.ReadMainAsync(profile, program.BlockBytes + 2048, 16, data, sim, options: new(StopOnBadBlock: true)))
            is SpiNandReadException && !sim.NandDataRead, "marked blocks stop before data even when starting inside a block");
        result = Run(SpiNandReader.ReadMainAsync(profile, program.BlockBytes + 2048, 16, data, sim));
        Check(result.BytesWritten == 16 && sim.NandPage == 65 && data.ToArray()[0] == (byte)(65 * 7 % 256),
            "ignoring a bad block retains its original page address");
        sim = Sim(); sim.NandEccStatus = 0x10; data.SetLength(0);
        result = Run(SpiNandReader.ReadMainAsync(profile, 2047, 3, data, sim));
        Check(result is { PagesRead: 2, CorrectedPages: 2 } && data.ToArray().SequenceEqual(new byte[] { 255, 7, 8 }),
            "unaligned main reads keep page boundaries and corrected-page counts");

        sim = Sim(); data.SetLength(0);
        result = Run(SpiNandDiagnostics.ReadPagesAsync(profile, 64, 2, data, true, sim));
        byte[] raw = data.ToArray();
        Check(result is { BytesWritten: 4224, PagesRead: 2 } && raw[0] == 192 && raw[2112] == 199 && sim.NandConfiguration == 0x18,
            "main plus OOB produces exactly 2112 bytes per page in device order");
        data.SetLength(0);
        result = Run(SpiNandDiagnostics.ReadPagesAsync(profile, 65535, 1, data, false, sim));
        Check(result.BytesWritten == 2112 && sim.NandPage == 65535, "the final main plus OOB page stays within capacity");
        int transfers = sim.Transfers;
        Check(Fails(SpiNandReader.ReadMainAsync(profile, 1, 2048, data, sim, includeOob: true)) is ArgumentException &&
            sim.Transfers == transfers, "unaligned OOB input is rejected before SPI access");

        backend.NandBadBlock = 1;
        Click("NandCaptureMapButton");
        SpiNandBadBlockMap map = Map()!;
        Check(map is { BadBlockCount: 1, Origin: SpiNandBadBlockMapOrigin.CurrentSpareMarkerScan, FactoryMarkersIntactConfirmed: false } &&
            map.TargetLabel == "" && map.Markers.Count == 1024 && map.Markers[1].IsBad && map.Markers[0].Main0 == 0xFF &&
            backend.NandConfiguration == 0x18, "UI scan reads every current OOB marker and restores ECC without factory confirmation");
        using var saved = new MemoryStream();
        map.Save(saved); saved.Position = 0;
        SpiNandBadBlockMap loaded = SpiNandBadBlockMap.Load(saved);
        Check(loaded.BadBlockCount == 1 && loaded.Origin == map.Origin && loaded.TargetLabel == "", "current-marker maps round trip");
        JsonNode legacy = JsonNode.Parse(saved.ToArray())!;
        legacy["Origin"] = 1; legacy["FactoryMarkersIntactConfirmed"] = true; legacy["TargetLabel"] = "legacy-target";
        using var legacyStream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(legacy.ToJsonString()));
        Check(SpiNandBadBlockMap.Load(legacyStream).TargetLabel == "legacy-target", "existing labeled factory maps remain readable");
        var plan = SpiNandLogicalReadPlan.Create(program, loaded, loaded.DeviceBinding, "", program.BlockBytes, 16);
        sim = Sim(); sim.NandEccStatus = 0x20; data.SetLength(0);
        result = Run(SpiNandDiagnostics.ReadLogicalMainAsync(plan, data, sim, options: new(DisableEcc: true)));
        Check(result.BytesWritten == 16 && sim.NandPage == 128 && sim.NandConfiguration == 0x18,
            "logical reading uses the fixed good-block map and selected ECC mode");
        sim = Sim(); sim.NandBadBlock = 2;
        Check(Fails(SpiNandDiagnostics.ReadLogicalMainAsync(plan, data, sim, options: new(IgnoreEccErrors: true))) is IOException &&
            !sim.NandDataRead, "changed mapped blocks stop without remapping");
        sim = Sim(); sim.BeforeNandMarkerRead = () => throw new IOException("Marker read failure.");
        Check(Fails(SpiNandDiagnostics.ScanBadBlocksAsync(program, "test", sim)) is IOException && sim.NandConfiguration == 0x18,
            "scan failure restores ECC");
        using (var cancel = new CancellationTokenSource())
        {
            sim = Sim(); sim.BeforeNandMarkerRead = cancel.Cancel;
            Check(Fails(SpiNandDiagnostics.ScanBadBlocksAsync(program, "test", sim, token: cancel.Token)) is OperationCanceledException &&
                sim.NandConfiguration == 0x18, "scan cancellation restores ECC");
        }
        Click("NandReadLutButton");
        Check(((TextBox)main.FindName("NandDiagnosticOutput")).Text.Split(Environment.NewLine).Length == 20,
            "read bad-block mapping displays all hardware LUT entries");

        disableEcc.IsChecked = ignoreBad.IsChecked = ignoreEcc.IsChecked = true;
        var options = (SpiNandReadOptions)main.GetType().GetMethod("NandReadOptions", Private)!.Invoke(main, null)!;
        Check(options is { DisableEcc: true, IgnoreEccErrors: true, StopOnBadBlock: false }, "UI flags reach the shared read options");
        disableEcc.IsChecked = ignoreBad.IsChecked = ignoreEcc.IsChecked = false;
        backend.NandBadBlock = 0; int documents = main.Documents.Count;
        Click("ReadNorButton");
        Check(main.Documents.Count == documents && !backend.NandDataRead, "default UI reading stops at a marked block without committing a document");
        backend.NandBadBlock = -1; backend.BeforeMemoryRead = () => backend.NandEccStatus = 0x20;
        Click("ReadNorButton");
        Check(main.Documents.Count == documents && Ecc() == "开启 · 不可纠正", "UI read failure displays the failing ECC status");
        backend.NandEccStatus = 0; backend.BeforeMemoryRead = null;
        var themes = (MenuItem)main.FindName("ThemeMenu");
        foreach (int theme in new[] { 1, 2 })
        {
            ((MenuItem)themes.Items[theme]).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            var wait = System.Diagnostics.Stopwatch.StartNew();
            while (wait.ElapsedMilliseconds < 200) { Pump(main); Thread.Sleep(5); }
            main.GetType().GetMethod("CaptureElement", BindingFlags.Static | BindingFlags.NonPublic)!
                .Invoke(null, [main, Path.Combine(directory, theme == 1 ? "nand-controls-light.png" : "nand-controls-dark.png")]);
            var border = (Border)panel;
            var background = border.Background;
            try
            {
                border.Background = main.Background;
                main.GetType().GetMethod("CaptureElement", BindingFlags.Static | BindingFlags.NonPublic)!
                    .Invoke(null, [panel, Path.Combine(directory, theme == 1 ? "nand-panel-light.png" : "nand-panel-dark.png")]);
            }
            finally { border.Background = background; }
        }
        Select("SPI NOR");
        Check(Map() is null && panel.Visibility == Visibility.Collapsed, "chip changes clear the active NAND map and hide its controls");
        Select("SPI NAND"); Click("NandCaptureMapButton");
        Wait(manager.DisconnectAsync(), main); Call("RefreshNorButtons");
        Check(Map() is null && Ecc() == "未读取", "disconnect invalidates NAND map and displayed hardware state");
        Wait(manager.ConnectAsync(backend.Device), main); Call("RefreshNorButtons");
        Check(Map() is null && Ecc() == "未读取", "reconnection does not reuse the previous NAND session state");
        Wait(manager.DisconnectAsync(), main);
    }
}
