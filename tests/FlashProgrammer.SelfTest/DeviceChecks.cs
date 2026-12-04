using System.Buffers.Binary;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using FlashProgrammer.Core.Programmers;
using FlashProgrammer.Devices;

namespace FlashProgrammer.SelfTest;

internal static class DeviceChecks
{
    // Offline only: never call ScanAsync, ConnectAsync, or any native device entry point here.
    public static void Run()
    {
        Check(IntPtr.Size == 8, "the supported ABI requires an x64 process");
        Check(Marshal.SizeOf<uint>() == 4 && Marshal.SizeOf<bool>() == 4, "Windows UINT and BOOL widths");
        Layout<SpiConfig>(20,
            (nameof(SpiConfig.Mode), 0),
            (nameof(SpiConfig.Clock), 1),
            (nameof(SpiConfig.ByteOrder), 2),
            (nameof(SpiConfig.WriteReadIntervalUs), 3),
            (nameof(SpiConfig.ReadOutputDefault), 5),
            (nameof(SpiConfig.ChipSelect), 6),
            (nameof(SpiConfig.Cs1Polarity), 10),
            (nameof(SpiConfig.Cs2Polarity), 11),
            (nameof(SpiConfig.AutoDeactivateCs), 12),
            (nameof(SpiConfig.ActiveDelayUs), 14),
            (nameof(SpiConfig.DeactivateDelayUs), 16));
        Layout<Ch347NativeDeviceInfo>(545,
            (nameof(Ch347NativeDeviceInfo.Index), 0),
            (nameof(Ch347NativeDeviceInfo.DevicePath), 1),
            (nameof(Ch347NativeDeviceInfo.UsbClass), 261),
            (nameof(Ch347NativeDeviceInfo.FunctionType), 262),
            (nameof(Ch347NativeDeviceInfo.DeviceId), 263),
            (nameof(Ch347NativeDeviceInfo.ChipMode), 327),
            (nameof(Ch347NativeDeviceInfo.DevHandle), 328),
            (nameof(Ch347NativeDeviceInfo.BulkOutEndpointMaxSize), 336),
            (nameof(Ch347NativeDeviceInfo.BulkInEndpointMaxSize), 338),
            (nameof(Ch347NativeDeviceInfo.UsbSpeedType), 340),
            (nameof(Ch347NativeDeviceInfo.InterfaceNumber), 341),
            (nameof(Ch347NativeDeviceInfo.DataUpEndpoint), 342),
            (nameof(Ch347NativeDeviceInfo.DataDownEndpoint), 343),
            (nameof(Ch347NativeDeviceInfo.ProductString), 344),
            (nameof(Ch347NativeDeviceInfo.ManufacturerString), 408),
            (nameof(Ch347NativeDeviceInfo.WriteTimeout), 472),
            (nameof(Ch347NativeDeviceInfo.ReadTimeout), 476),
            (nameof(Ch347NativeDeviceInfo.FunctionDescription), 480),
            (nameof(Ch347NativeDeviceInfo.FirmwareVersion), 544));

        Type native = typeof(Ch347Device).Assembly.GetType("FlashProgrammer.Devices.Ch347Native", throwOnError: true)!;
        Type interruptCallback = native.GetNestedType("GpioInterruptCallback", BindingFlags.NonPublic)!;
        var signatures = new (string Name, string Export, Type Return, Type[] Parameters)[]
        {
            ("OpenDevice", "CH347OpenDevice", typeof(nint), [typeof(uint)]),
            ("CloseDevice", "CH347CloseDevice", typeof(bool), [typeof(uint)]),
            ("GetDeviceInfo", "CH347GetDeviceInfor", typeof(bool), [typeof(uint), typeof(Ch347NativeDeviceInfo).MakeByRefType()]),
            ("GetChipType", "CH347GetChipType", typeof(byte), [typeof(uint)]),
            ("GetVersion", "CH347GetVersion", typeof(bool), [typeof(uint), typeof(byte).MakeByRefType(), typeof(byte).MakeByRefType(), typeof(byte).MakeByRefType(), typeof(byte).MakeByRefType()]),
            ("SetTimeout", "CH347SetTimeout", typeof(bool), [typeof(uint), typeof(uint), typeof(uint)]),
            ("SpiInit", "CH347SPI_Init", typeof(bool), [typeof(uint), typeof(SpiConfig).MakeByRefType()]),
            ("SpiWrite", "CH347SPI_Write", typeof(bool), [typeof(uint), typeof(uint), typeof(uint), typeof(uint), typeof(byte[])]),
            ("SpiRead", "CH347SPI_Read", typeof(bool), [typeof(uint), typeof(uint), typeof(uint), typeof(uint).MakeByRefType(), typeof(byte[])]),
            ("SpiWriteRead", "CH347SPI_WriteRead", typeof(bool), [typeof(uint), typeof(uint), typeof(uint), typeof(byte[])]),
            ("StreamSpi4", "CH347StreamSPI4", typeof(bool), [typeof(uint), typeof(uint), typeof(uint), typeof(byte[])]),
            ("SpiSetDataBits", "CH347SPI_SetDataBits", typeof(bool), [typeof(uint), typeof(byte)]),
            ("SpiSetChipSelect", "CH347SPI_SetChipSelect", typeof(bool), [typeof(uint), typeof(ushort), typeof(ushort), typeof(uint), typeof(uint), typeof(uint)]),
            ("I2cSet", "CH347I2C_Set", typeof(bool), [typeof(uint), typeof(uint)]),
            ("StreamI2c", "CH347StreamI2C", typeof(bool), [typeof(uint), typeof(uint), typeof(byte[]), typeof(uint), typeof(byte[])]),
            ("StreamI2cRetAck", "CH347StreamI2C_RetACK", typeof(bool), [typeof(uint), typeof(uint), typeof(byte[]), typeof(uint), typeof(byte[]), typeof(uint).MakeByRefType()]),
            ("GpioGet", "CH347GPIO_Get", typeof(bool), [typeof(uint), typeof(byte).MakeByRefType(), typeof(byte).MakeByRefType()]),
            ("GpioSet", "CH347GPIO_Set", typeof(bool), [typeof(uint), typeof(byte), typeof(byte), typeof(byte)]),
            ("JtagInit", "CH347Jtag_INIT", typeof(bool), [typeof(uint), typeof(byte)]),
            ("JtagGetConfig", "CH347Jtag_GetCfg", typeof(bool), [typeof(uint), typeof(byte).MakeByRefType()]),
            ("JtagTmsChange", "CH347Jtag_TmsChange", typeof(bool), [typeof(uint), typeof(byte[]), typeof(uint), typeof(uint)]),
            ("JtagIoScan", "CH347Jtag_IoScanT", typeof(bool), [typeof(uint), typeof(byte[]), typeof(uint), typeof(bool), typeof(bool)]),
            ("JtagResetTrst", "CH347Jtag_ResetTrst", typeof(bool), [typeof(uint), typeof(bool)]),
            ("SetInterruptRoutine", "CH347SetIntRoutine", typeof(bool),
                [typeof(uint), typeof(byte), typeof(byte), typeof(byte), typeof(byte), interruptCallback])
        };
        Check(native.GetMethods(BindingFlags.Static | BindingFlags.NonPublic)
            .Count(method => method.GetCustomAttribute<DllImportAttribute>() is not null) == signatures.Length,
            "native imports cover lifecycle and explicitly exposed device functions");
        foreach (var signature in signatures)
        {
            MethodInfo method = native.GetMethod(signature.Name, BindingFlags.Static | BindingFlags.NonPublic)!;
            DllImportAttribute import = method.GetCustomAttribute<DllImportAttribute>()!;
            Check(import.Value == "CH347DLL" && import.EntryPoint == signature.Export &&
                import.CallingConvention == CallingConvention.StdCall && import.ExactSpelling && import.SetLastError,
                signature.Name + " import declaration");
            Check(method.ReturnType == signature.Return && method.GetParameters().Select(p => p.ParameterType).SequenceEqual(signature.Parameters),
                signature.Name + " native types");
            Check(method.GetParameters().Skip(1).Where(p => p.ParameterType.IsByRef).All(p => p.IsOut || p.IsIn),
                signature.Name + " native input/output parameters");
            if (signature.Return == typeof(bool))
                Check(method.ReturnParameter.GetCustomAttribute<MarshalAsAttribute>()?.Value == UnmanagedType.Bool,
                    signature.Name + " uses four-byte BOOL");
        }
        ParameterInfo[] ackTransfer = native.GetMethod("StreamI2cRetAck", BindingFlags.Static | BindingFlags.NonPublic)!
            .GetParameters();
        ParameterInfo ackCount = ackTransfer[5];
        Check(ackCount.ParameterType == typeof(uint).MakeByRefType() && ackCount.IsOut,
            "CH347StreamI2C_RetACK PULONG is an output UINT32 ACK count");
        Check(ackTransfer[2].IsIn && !ackTransfer[2].IsOut && ackTransfer[4].IsOut && !ackTransfer[4].IsIn,
            "CH347StreamI2C_RetACK marshals the prefix as input and read data as output");

        MethodInfo exportGate = typeof(Ch347Device).GetMethod("HasNorReadExports", BindingFlags.Static | BindingFlags.NonPublic)!;
        bool CanRead(Ch347LibraryDiagnostics? diagnostics, byte chipType)
            => (bool)exportGate.Invoke(null, [diagnostics, chipType])!;
        var spiExports = new Dictionary<string, bool>(StringComparer.Ordinal)
        {
            ["CH347SPI_Init"] = true,
            ["CH347SPI_WriteRead"] = true,
            ["CH347SPI_SetDataBits"] = false,
            ["CH347SPI_SetChipSelect"] = true
        };
        var loadedDiagnostics = new Ch347LibraryDiagnostics(true, "offline-only", null, [], spiExports, [], null);
        Check(!CanRead(null, 1), "null diagnostics reject NOR reads");
        Check(!CanRead(loadedDiagnostics with { IsLoaded = false }, 1), "unloaded diagnostics reject NOR reads");
        Check(!CanRead(loadedDiagnostics with { MissingRequiredExports = ["CH347OpenDevice"] }, 1),
            "missing required exports reject NOR reads");
        Check(CanRead(loadedDiagnostics, 1), "CH347T does not require the CH347F 8-bit export");
        Check(!CanRead(loadedDiagnostics, 2), "CH347F requires the 8-bit export");
        Check(CanRead(loadedDiagnostics with
        {
            OptionalExports = new Dictionary<string, bool>(spiExports, StringComparer.Ordinal)
            {
                ["CH347SPI_SetDataBits"] = true
            }
        }, 2), "CH347F accepts the 8-bit export");
        foreach (string export in new[] { "CH347SPI_Init", "CH347SPI_WriteRead", "CH347SPI_SetChipSelect" })
        {
            var missing = new Dictionary<string, bool>(spiExports, StringComparer.Ordinal) { [export] = false };
            Check(!CanRead(loadedDiagnostics with { OptionalExports = missing }, 1) &&
                !CanRead(loadedDiagnostics with { OptionalExports = missing }, 2),
                $"missing {export} rejects NOR reads on both chip types");
        }

        ReadLeaseChecks(loadedDiagnostics);
        DebugProtocolChecks(native);
        NorReadFrameChecks();

        DeviceFunctions spi = DeviceFunctions.Spi | DeviceFunctions.I2c | DeviceFunctions.Gpio;
        Capabilities(2, 0, 3, true, spi | DeviceFunctions.Jtag);
        Capabilities(2, 0, 0, true, DeviceFunctions.Uart);
        Capabilities(2, 4, 1, true, spi);
        Capabilities(2, 0, 2, true, DeviceFunctions.Jtag | DeviceFunctions.I2c);
        Capabilities(1, 0, 0, true, DeviceFunctions.Uart);
        Capabilities(1, 1, 1, true, spi);
        Capabilities(1, 2, 1, true, spi);
        Capabilities(1, 3, 2, true, DeviceFunctions.Jtag);
        Capabilities(1, 3, 0, true, DeviceFunctions.Uart);
        Capabilities(1, 0, 1, false, DeviceFunctions.None);
        Capabilities(1, 1, 2, false, DeviceFunctions.None);
        Capabilities(1, 3, 3, false, DeviceFunctions.None);
        Capabilities(1, 4, 1, false, DeviceFunctions.None);
        Capabilities(2, 0, 255, false, DeviceFunctions.None);
        Capabilities(0, 0, 1, false, DeviceFunctions.None);
        Capabilities(3, 0, 3, false, DeviceFunctions.None);
        Capabilities(255, 0, 3, false, DeviceFunctions.None);

        // Malformed and wrong-architecture inputs are inspected as data, never loaded.
        MethodInfo readPe = native.GetMethod("TryReadPeMachine", BindingFlags.Static | BindingFlags.NonPublic)!;
        string directory = Path.Combine(Path.GetTempPath(), "Ch347DeviceChecks-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string malformed = Path.Combine(directory, "malformed.dll");
            File.WriteAllBytes(malformed, [0x4D, 0x5A]);
            object?[] arguments = [malformed, (ushort)0, null];
            Check(!(bool)readPe.Invoke(null, arguments)! && arguments[2] is string,
                "malformed PE produces a diagnostic without loading");
            arguments = [Path.Combine(directory, "missing.dll"), (ushort)0, null];
            Check(!(bool)readPe.Invoke(null, arguments)! && arguments[2] is string,
                "missing PE produces a diagnostic without loading");
            byte[] ownDll = File.ReadAllBytes(typeof(Ch347Device).Assembly.Location);
            string candidate = Path.Combine(directory, "inspection-only.dll");
            File.WriteAllBytes(candidate, ownDll);
            arguments = [candidate, (ushort)0, null];
            Check((bool)readPe.Invoke(null, arguments)! && (ushort)arguments[1]! == 0x8664,
                "x64 PE DLL machine is read from the image");
            int peOffset = BinaryPrimitives.ReadInt32LittleEndian(ownDll.AsSpan(0x3C));
            foreach (ushort machine in new ushort[] { 0x014C, 0xAA64 })
            {
                BinaryPrimitives.WriteUInt16LittleEndian(ownDll.AsSpan(peOffset + 4), machine);
                File.WriteAllBytes(candidate, ownDll);
                arguments = [candidate, (ushort)0, null];
                Check((bool)readPe.Invoke(null, arguments)! && (ushort)arguments[1]! == machine,
                    "x86/ARM64 machine is not mistaken for x64");
            }
            ushort characteristics = BinaryPrimitives.ReadUInt16LittleEndian(ownDll.AsSpan(peOffset + 22));
            BinaryPrimitives.WriteUInt16LittleEndian(ownDll.AsSpan(peOffset + 22), (ushort)(characteristics & ~0x2000));
            File.WriteAllBytes(candidate, ownDll);
            arguments = [candidate, (ushort)0, null];
            Check(!(bool)readPe.Invoke(null, arguments)! && arguments[2] is string,
                "non-DLL PE image is rejected without loading");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }

        string[] loadedVendorModules = Process.GetCurrentProcess().Modules
            .Cast<ProcessModule>()
            .Select(module => module.ModuleName)
            .Where(name => name is not null && name.StartsWith("CH347DLL", StringComparison.OrdinalIgnoreCase) &&
                name.EndsWith(".DLL", StringComparison.OrdinalIgnoreCase))
            .Cast<string>()
            .ToArray();
        Check(loadedVendorModules.Length == 0,
            "offline checks must not load a CH347DLL*.DLL module: " + string.Join(", ", loadedVendorModules));
        Console.WriteLine("Device checks passed (offline ABI/export and lease gates/capabilities/PE parsing; no vendor DLL loaded; no devices opened).");
    }

    private static void DebugProtocolChecks(Type native)
    {
        MethodInfo spiValidation = typeof(Ch347Device).GetMethod("ValidateSpiRequest", BindingFlags.Static | BindingFlags.NonPublic)!;
        var defaults = new SpiDebugSettings();
        Validate(spiValidation, SpiTransferKind.Write, 1, 0, defaults);
        Validate(spiValidation, SpiTransferKind.Write, 4096, 0, defaults);
        Validate(spiValidation, SpiTransferKind.Read, 0, 1, defaults);
        Validate(spiValidation, SpiTransferKind.Read, 0, 4096, defaults);
        Validate(spiValidation, SpiTransferKind.CommandRead, 4096, 4096, defaults);
        Validate(spiValidation, SpiTransferKind.FullDuplex, 4093, 4093, defaults);
        foreach (int length in new[] { 4094, 4095, 4096 })
            Reject(spiValidation, SpiTransferKind.FullDuplex, length, length, defaults);
        Reject(spiValidation, SpiTransferKind.Write, 0, 0, defaults);
        Reject(spiValidation, SpiTransferKind.Write, 4097, 0, defaults);
        Reject(spiValidation, SpiTransferKind.Read, 0, 4097, defaults);
        Reject(spiValidation, SpiTransferKind.CommandRead, 0, 1, defaults);
        Reject(spiValidation, SpiTransferKind.CommandRead, 1, 0, defaults);
        Reject(spiValidation, SpiTransferKind.FullDuplex, 2, 1, defaults);
        Reject(spiValidation, SpiTransferKind.Write, 1, 0, defaults with { Mode = 4 });
        Reject(spiValidation, SpiTransferKind.Write, 1, 0, defaults with { Clock = 8 });
        Reject(spiValidation, SpiTransferKind.Write, 1, 0, defaults with { ChipSelect = 2 });

        MethodInfo addressValidation = typeof(Ch347Device).GetMethod("ValidateI2cAddress", BindingFlags.Static | BindingFlags.NonPublic)!;
        Validate(addressValidation, (byte)0);
        Validate(addressValidation, (byte)0x7F);
        Reject(addressValidation, (byte)0x80);
        MethodInfo speedValidation = typeof(Ch347Device).GetMethod("ValidateI2cSpeed", BindingFlags.Static | BindingFlags.NonPublic)!;
        foreach (I2cSpeed speed in Enum.GetValues<I2cSpeed>()) Validate(speedValidation, speed);
        Reject(speedValidation, (I2cSpeed)4);
        MethodInfo lengthValidation = typeof(Ch347Device).GetMethod("ValidateI2cLength", BindingFlags.Static | BindingFlags.NonPublic)!;
        Validate(lengthValidation, 1, false);
        Validate(lengthValidation, 4096, false);
        Validate(lengthValidation, 0, true);
        Reject(lengthValidation, 0, false);
        Reject(lengthValidation, 4097, true);

        var exports = new Dictionary<string, bool>(StringComparer.Ordinal)
        {
            ["CH347SPI_Init"] = true, ["CH347SPI_Write"] = true, ["CH347SPI_Read"] = true,
            ["CH347SPI_WriteRead"] = true, ["CH347SPI_SetChipSelect"] = true,
            ["CH347SPI_SetDataBits"] = true,
            ["CH347I2C_Set"] = true, ["CH347StreamI2C"] = true, ["CH347StreamI2C_RetACK"] = true,
            ["CH347GPIO_Get"] = true, ["CH347GPIO_Set"] = true
        };
        var diagnostics = new Ch347LibraryDiagnostics(true, "offline-only", null, [], exports, [], null);
        MethodInfo spiExports = typeof(Ch347Device).GetMethod("HasSpiTransferExports", BindingFlags.Static | BindingFlags.NonPublic)!;
        foreach (SpiTransferKind kind in Enum.GetValues<SpiTransferKind>())
            Check((bool)spiExports.Invoke(null, [diagnostics, (byte)1, kind])!, $"SPI {kind} export gate");
        var noFullDuplex = diagnostics with
        {
            OptionalExports = new Dictionary<string, bool>(exports, StringComparer.Ordinal)
            {
                ["CH347SPI_WriteRead"] = false
            }
        };
        Check((bool)spiExports.Invoke(null, [noFullDuplex, (byte)1, SpiTransferKind.Read])! &&
            (bool)spiExports.Invoke(null, [noFullDuplex, (byte)1, SpiTransferKind.CommandRead])! &&
            !(bool)spiExports.Invoke(null, [noFullDuplex, (byte)1, SpiTransferKind.FullDuplex])!,
            "ordinary SPI Read/CommandRead remain available through CH347SPI_Read without WriteRead");
        Check(!(bool)spiExports.Invoke(null, [diagnostics with
        {
            OptionalExports = new Dictionary<string, bool>(exports, StringComparer.Ordinal)
            {
                ["CH347SPI_SetDataBits"] = false
            }
        }, (byte)2, SpiTransferKind.Write])!, "CH347F SPI debug requires 8-bit configuration export");
        MethodInfo i2cExports = typeof(Ch347Device).GetMethod("HasI2cDebugExports", BindingFlags.Static | BindingFlags.NonPublic)!;
        Check((bool)i2cExports.Invoke(null, [diagnostics, (byte)1])!, "I2C debug requires setup and ACK-counting exports");
        MethodInfo i2cProbeExports = typeof(Ch347Device).GetMethod("HasI2cProbeExports", BindingFlags.Static | BindingFlags.NonPublic)!;
        MethodInfo i2cTransferExports = typeof(Ch347Device).GetMethod("HasI2cTransferExports", BindingFlags.Static | BindingFlags.NonPublic)!;
        Check((bool)i2cProbeExports.Invoke(null, [diagnostics, (byte)1])!, "I2C address probing requires setup and ACK-counting exports");
        Check((bool)i2cTransferExports.Invoke(null, [diagnostics])!, "I2C reads and writes require setup and ACK-counting exports");
        Check((bool)i2cProbeExports.Invoke(null, [diagnostics with
        {
            OptionalExports = new Dictionary<string, bool>(exports, StringComparer.Ordinal)
            {
                ["CH347StreamI2C"] = false
            }
        }, (byte)1])!, "address probing does not require ordinary I2C stream export");
        Check((bool)i2cTransferExports.Invoke(null, [diagnostics with
        {
            OptionalExports = new Dictionary<string, bool>(exports, StringComparer.Ordinal)
            {
                ["CH347StreamI2C"] = false
            }
        }])!, "acknowledged reads and writes do not require ordinary I2C stream export");
        foreach (string export in new[] { "CH347I2C_Set", "CH347StreamI2C_RetACK" })
        {
            var missing = new Dictionary<string, bool>(exports, StringComparer.Ordinal) { [export] = false };
            Check(!(bool)i2cProbeExports.Invoke(null, [diagnostics with { OptionalExports = missing }, (byte)1])!,
                $"missing {export} disables I2C address probing");
            Check(!(bool)i2cTransferExports.Invoke(null, [diagnostics with { OptionalExports = missing }])!,
                $"missing {export} disables I2C reads and writes");
        }
        MethodInfo ackRule = typeof(Ch347Device).GetMethod("IsI2cAddressAcknowledged", BindingFlags.Static | BindingFlags.NonPublic)!;
        Check(!(bool)ackRule.Invoke(null, [0u])! && (bool)ackRule.Invoke(null, [1u])! &&
            (bool)ackRule.Invoke(null, [uint.MaxValue])!, "probe maps zero ACKs to not-ready and positive ACK counts to ready");
        MethodInfo transferResult = typeof(Ch347Device).GetMethod("ValidateI2cTransferResult", BindingFlags.Static | BindingFlags.NonPublic)!;
        Validate(transferResult, 0u, "write", 3u, true, 3u);
        foreach ((bool succeeded, uint count) in new[] { (true, 2u), (true, 0u), (true, 4u), (false, 3u) })
        {
            try { transferResult.Invoke(null, [0u, "write", 3u, succeeded, count]); }
            catch (TargetInvocationException error) when (error.InnerException is IOException) { continue; }
            throw new Exception("I2C write must reject native failure and any incomplete or invalid ACK count.");
        }
        MethodInfo readAckCount = typeof(Ch347Device).GetMethod("ExpectedI2cReadAckCount", BindingFlags.Static | BindingFlags.NonPublic)!;
        foreach ((int prefixLength, uint expected) in new[] { (0, 1u), (1, 3u), (2, 4u), (4095, 4097u) })
        {
            Check((uint)readAckCount.Invoke(null, [prefixLength])! == expected,
                "I2C reads count slave ACKs for the prefix and repeated-START read address only");
            Validate(transferResult, 0u, "read", expected, true, expected);
            foreach ((bool succeeded, uint count) in new[] { (true, expected - 1), (true, expected + 1), (false, expected) })
            {
                try { transferResult.Invoke(null, [0u, "read", expected, succeeded, count]); }
                catch (TargetInvocationException error) when (error.InnerException is IOException) { continue; }
                throw new Exception("I2C read must reject native failure and address/prefix NACKs before returning data.");
            }
        }
        MethodInfo gpioExports = typeof(Ch347Device).GetMethod("HasGpioDebugExports", BindingFlags.Static | BindingFlags.NonPublic)!;
        Check((bool)gpioExports.Invoke(null, [diagnostics, (byte)1])!, "GPIO requires get and set exports");
        foreach (string export in exports.Keys.ToArray())
        {
            var missing = new Dictionary<string, bool>(exports, StringComparer.Ordinal) { [export] = false };
            var unavailable = diagnostics with { OptionalExports = missing };
            if (export.StartsWith("CH347SPI_", StringComparison.Ordinal))
            {
                foreach (SpiTransferKind kind in Enum.GetValues<SpiTransferKind>())
                {
                    bool expected = export switch
                    {
                        "CH347SPI_Write" => kind != SpiTransferKind.Write,
                        "CH347SPI_Read" => kind is SpiTransferKind.Write or SpiTransferKind.FullDuplex,
                        "CH347SPI_WriteRead" => kind != SpiTransferKind.FullDuplex,
                        "CH347SPI_Init" or "CH347SPI_SetChipSelect" => false,
                        _ => true
                    };
                    Check((bool)spiExports.Invoke(null, [unavailable, (byte)1, kind])! == expected,
                        $"missing {export} gate for {kind}");
                }
            }
            if (export.StartsWith("CH347I2C", StringComparison.Ordinal) || export.StartsWith("CH347StreamI2C", StringComparison.Ordinal))
                Check((bool)i2cExports.Invoke(null, [unavailable, (byte)1])! == (export == "CH347StreamI2C"),
                    $"I2C debug export requirement for {export}");
            if (export.StartsWith("CH347GPIO_", StringComparison.Ordinal))
                Check(!(bool)gpioExports.Invoke(null, [unavailable, (byte)1])!, $"missing {export} disables GPIO debug");
        }

        Check(typeof(IProgrammerSpiDebugger).GetMethod(nameof(IProgrammerSpiDebugger.ExecuteSpiTransferAsync)) is not null &&
            typeof(IProgrammerI2cDebugger).GetMethod(nameof(IProgrammerI2cDebugger.ScanI2cAsync)) is not null &&
            typeof(IProgrammerI2cAddressProbe).GetMethod(nameof(IProgrammerI2cAddressProbe.ProbeI2cAddressAsync)) is not null &&
            typeof(Ch347Backend).GetInterfaces().Contains(typeof(IProgrammerI2cAddressProbe)) &&
            typeof(IProgrammerGpioDebugger).GetMethod(nameof(IProgrammerGpioDebugger.SetGpioAsync)) is not null,
            "bus debugger interfaces expose fakeable Core contracts");
        Check(new SpiDebugSettings().ReadOutputDefault == 0xFF && (int)I2cSpeed.KHz100 == 1,
            "safe SPI default fill and documented I2C speed encoding");
        MethodInfo jedecFrame = typeof(Ch347Device).GetMethod("ReadJedecIdFrame", BindingFlags.Static | BindingFlags.NonPublic)!;
        byte[]? sentFrame = null;
        var fakeFullDuplex = new Func<SpiTransferKind, byte[], int, SpiDebugSettings, CancellationToken, byte[]>(
            (kind, output, inputLength, settings, token) =>
            {
                token.ThrowIfCancellationRequested();
                Check(kind == SpiTransferKind.FullDuplex && inputLength == 4 &&
                    settings.Mode == 0 && settings.Clock == 7 && !settings.LsbFirst &&
                    settings.ChipSelect == 0 && !settings.ActiveHigh &&
                    settings.ReadOutputDefault == 0xFF,
                    "JEDEC identification uses default SPI configuration and four-byte full-duplex transaction");
                sentFrame = output.ToArray();
                return [0x00, 0xEF, 0x40, 0x16];
            });
        var readId = (byte[])jedecFrame.Invoke(null, [fakeFullDuplex, CancellationToken.None])!;
        Check(readId.SequenceEqual(new byte[] { 0xEF, 0x40, 0x16 }) &&
            sentFrame!.SequenceEqual(new byte[] { 0x9F, 0xFF, 0xFF, 0xFF }),
            "JEDEC 9F FF FF FF full-duplex frame returns exactly the three ID bytes");
        var shortFullDuplex = new Func<SpiTransferKind, byte[], int, SpiDebugSettings, CancellationToken, byte[]>(
            (_, _, _, _, _) => [0xEF, 0x40, 0x16]);
        try { jedecFrame.Invoke(null, [shortFullDuplex, CancellationToken.None]); }
        catch (TargetInvocationException error) when (error.InnerException is IOException) { goto JedecShortFrameRejected; }
        throw new Exception("JEDEC ID must reject a short full-duplex frame.");
    JedecShortFrameRejected:
        _ = native;
    }

    private static void Validate(MethodInfo method, params object[] args)
    {
        try { method.Invoke(null, args); }
        catch (TargetInvocationException error) { throw new Exception($"Expected {method.Name} to accept test values.", error.InnerException); }
    }

    private static void Reject(MethodInfo method, params object[] args)
    {
        try { method.Invoke(null, args); }
        catch (TargetInvocationException error) when (error.InnerException is ArgumentException or ArgumentOutOfRangeException) { return; }
        throw new Exception($"Expected {method.Name} to reject invalid test values.");
    }

    private static void ReadLeaseChecks(Ch347LibraryDiagnostics diagnostics)
    {
        const uint index = 31;
        const BindingFlags instance = BindingFlags.Instance | BindingFlags.NonPublic;
        const BindingFlags shared = BindingFlags.Static | BindingFlags.NonPublic;
        Type deviceType = typeof(Ch347Device);
        Type leaseType = deviceType.GetNestedType("OpenLease", BindingFlags.NonPublic)!;
        var gate = (SemaphoreSlim)deviceType.GetField("NativeGate", shared)!.GetValue(null)!;
        var leases = (System.Collections.IDictionary)deviceType.GetField("Leases", shared)!.GetValue(null)!;
        MethodInfo read = deviceType.GetMethod("ExecuteNorMemoryRead", instance)!;
        using DeviceLease slot = DeviceLease.TryAcquire("slot:ch347:offline-read-" + Guid.NewGuid().ToString("N"))
            ?? throw new Exception("Could not acquire synthetic read-check lease.");
        var device = new Ch347Device();
        var descriptor = new DeviceDescriptor(index, "offline-only", "id", "CH347", "WCH", "SPI", 1, 1, 1, 2,
            0, 3, 1, 500, 500, null, Ch347Device.InferCapabilities(1, 1, 1), null);
        var session = new Ch347ConnectionSession(Guid.NewGuid(), descriptor);
        object lease = Activator.CreateInstance(leaseType, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            null, [device, slot], null)!;
        // Synthetic ownership only: cleanup must never call the native close entry point.
        leaseType.GetProperty("NativeOpen")!.SetValue(lease, false);
        leaseType.GetProperty("Session")!.SetValue(lease, session);
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();

        void RejectRead(Type exceptionType, NorReadCommand command, uint address, int length)
        {
            try
            {
                // Cancellation is a fail-safe if a lease guard regresses: no native revalidation can run.
                _ = read.Invoke(device, [session.SessionId, command, address, length, canceled.Token, (byte)7]);
            }
            catch (TargetInvocationException error)
            {
                Check(exceptionType.IsInstanceOfType(error.InnerException),
                    $"SPI read gate expected {exceptionType.Name}, got {error.InnerException?.GetType().Name}");
                return;
            }
            throw new Exception("Synthetic SPI read unexpectedly succeeded.");
        }

        try
        {
            gate.Wait();
            try
            {
                Check(!leases.Contains(index), "synthetic read index is unused");
                leases.Add(index, lease);
                deviceType.GetField("_connection", instance)!.SetValue(device, session);
                deviceType.GetField("_connectionLibraryDiagnostics", instance)!.SetValue(device, diagnostics);
                Check(!device.CanReadNorMemory, "busy native gate fails read availability closed without dictionary access");
            }
            finally { gate.Release(); }
            Check(device.CanReadNorMemory, "healthy owned SPI lease allows read availability");
            try
            {
                _ = device.ReadNorMemoryAsync(session.SessionId, NorReadCommand.Read03, 0, 1, clock: 8);
                throw new Exception("Invalid NOR clock must fail before native access.");
            }
            catch (ArgumentOutOfRangeException) { }

            gate.Wait();
            try
            {
                RejectRead(typeof(OperationCanceledException), NorReadCommand.Read03, 0, 1);
                leaseType.GetProperty("CloseFailed")!.SetValue(lease, true);
                RejectRead(typeof(IOException), NorReadCommand.Read03, 0, 1);
                Check(ReferenceEquals(leases[index], lease) && ReferenceEquals(device.Connection, session),
                    "failed-close read rejection preserves ownership for cleanup retry");
            }
            finally { gate.Release(); }
            Check(!device.CanReadNorMemory, "failed close hides NOR read availability despite retained session and exports");
        }
        finally { device.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
        Check(device.Connection is null && !device.CanReadNorMemory, "synthetic lease cleanup clears the session offline");
    }

    private static void NorReadFrameChecks()
    {
        MethodInfo readFrames = typeof(Ch347Device).GetMethod("ReadNorFullDuplexFrames", BindingFlags.Static | BindingFlags.NonPublic)!;
        const uint read03Address = 0x12FFFE;
        const uint read13Address = 0x01000000;

        CheckFrames(NorReadCommand.Read03, read03Address, 4089, [4093]);
        CheckFrames(NorReadCommand.Read13, read13Address, 4088, [4093]);
        CheckFrames(NorReadCommand.Read03, read03Address, 4089 + 13, [4093, 17]);
        CheckFrames(NorReadCommand.Read13, read13Address, 4088 + 7, [4093, 12]);

        int canceledCalls = 0;
        using (var cancellation = new CancellationTokenSource())
        {
            try
            {
                InvokeFrames(readFrames, NorReadCommand.Read03, read03Address, 4090,
                    (frame, _) => { canceledCalls++; cancellation.Cancel(); return frame; }, cancellation.Token);
                throw new Exception("NOR frame reads must stop when cancelled.");
            }
            catch (OperationCanceledException) { }
        }
        Check(canceledCalls == 1, "cancellation stops before the next NOR frame");

        int failedCalls = 0;
        try
        {
            InvokeFrames(readFrames, NorReadCommand.Read03, read03Address, 4090,
                (frame, _) => ++failedCalls == 2 ? throw new IOException("fake full-duplex failure") : frame,
                CancellationToken.None);
            throw new Exception("NOR frame reads must propagate a transfer failure.");
        }
        catch (IOException error) when (error.Message == "fake full-duplex failure") { }
        Check(failedCalls == 2, "a failed NOR frame stops subsequent transfers");

        int shortCalls = 0;
        try
        {
            InvokeFrames(readFrames, NorReadCommand.Read03, read03Address, 1,
                (frame, _) => { shortCalls++; return frame[..^1]; }, CancellationToken.None);
            throw new Exception("NOR frame reads must reject a short full-duplex response.");
        }
        catch (IOException error) when (error.Message.Contains("NOR read-frame bytes", StringComparison.Ordinal)) { }
        Check(shortCalls == 1, "a short full-duplex response is rejected");

        foreach ((NorReadCommand command, uint address, int length) in new[]
        {
            (NorReadCommand.Read03, 0x00FFFFFEu, 3),
            (NorReadCommand.Read13, uint.MaxValue, 2)
        })
        {
            int calls = 0;
            try
            {
                InvokeFrames(readFrames, command, address, length,
                    (frame, _) => { calls++; return frame; }, CancellationToken.None);
                throw new Exception("NOR read address overflow must be rejected.");
            }
            catch (ArgumentOutOfRangeException) { }
            Check(calls == 0, "invalid NOR address ranges are rejected before a transfer");
        }

        void CheckFrames(NorReadCommand command, uint address, int length, int[] expectedFrameLengths)
        {
            int prefixLength = command == NorReadCommand.Read03 ? 4 : 5;
            var frames = new List<byte[]>();
            int dataOffset = 0;
            byte[] result = InvokeFrames(readFrames, command, address, length, (frame, token) =>
            {
                token.ThrowIfCancellationRequested();
                int payloadLength = frame.Length - prefixLength;
                uint frameAddress = checked(address + (uint)dataOffset);
                byte[] expectedPrefix = NorReadPlan.BuildPrefix(command, frameAddress, payloadLength);
                Check(frame.Length <= 4093 && frame.AsSpan(0, prefixLength).SequenceEqual(expectedPrefix),
                    $"{command} frame has the expected opcode and big-endian address");
                Check(frame.AsSpan(prefixLength).ToArray().All(value => value == 0xFF),
                    $"{command} frame clocks read data with FF bytes");
                frames.Add(frame.ToArray());

                byte[] response = new byte[frame.Length];
                Array.Fill(response, (byte)0xA5, 0, prefixLength);
                for (int i = 0; i < payloadLength; i++)
                    response[prefixLength + i] = Payload(dataOffset + i);
                dataOffset += payloadLength;
                return response;
            }, CancellationToken.None);

            byte[] expected = Enumerable.Range(0, length).Select(Payload).ToArray();
            Check(frames.Select(frame => frame.Length).SequenceEqual(expectedFrameLengths),
                $"{command} frames split at the native 4093-byte boundary and short tail");
            Check(result.SequenceEqual(expected) && result[0] == 0x53,
                $"{command} read discards prefix response bytes and preserves payload byte 53");
        }

        static byte Payload(int offset) => offset == 0 ? (byte)0x53 : (byte)(0x40 + offset % 0x40);
    }

    private static byte[] InvokeFrames(MethodInfo method, NorReadCommand command, uint address, int length,
        Func<byte[], CancellationToken, byte[]> transfer, CancellationToken token)
    {
        try { return (byte[])method.Invoke(null, [command, address, length, transfer, token])!; }
        catch (TargetInvocationException error) when (error.InnerException is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error.InnerException).Throw();
            throw;
        }
    }

    private static void Layout<T>(int size, params (string Field, int Offset)[] fields) where T : struct
    {
        Check(typeof(T).StructLayoutAttribute is { Value: LayoutKind.Sequential, Pack: 1 }, typeof(T).Name + " packed layout");
        Check(Marshal.SizeOf<T>() == size, typeof(T).Name + " native size");
        foreach (var field in fields)
            Check(Marshal.OffsetOf<T>(field.Field).ToInt32() == field.Offset, typeof(T).Name + "." + field.Field + " offset");
    }

    private static void Capabilities(byte chip, byte mode, byte function, bool known, DeviceFunctions expected)
    {
        DeviceCapabilities actual = Ch347Device.InferCapabilities(chip, mode, function);
        Check(actual.IsKnown == known && actual.Available == expected && !string.IsNullOrWhiteSpace(actual.Note),
            $"capabilities for chip={chip}, mode={mode}, function={function}");
        Check(actual.SupportsSpi == expected.HasFlag(DeviceFunctions.Spi) &&
            actual.SupportsI2c == expected.HasFlag(DeviceFunctions.I2c) &&
            actual.SupportsJtag == expected.HasFlag(DeviceFunctions.Jtag) &&
            actual.SupportsGpio == expected.HasFlag(DeviceFunctions.Gpio) &&
            actual.SupportsUart == expected.HasFlag(DeviceFunctions.Uart), "capability convenience properties");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception("Device check failed: " + message);
    }
}
