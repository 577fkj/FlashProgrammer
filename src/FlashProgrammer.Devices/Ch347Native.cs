using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;

namespace FlashProgrammer.Devices;

[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct SpiConfig
{
    public byte Mode;
    public byte Clock;
    public byte ByteOrder;
    public ushort WriteReadIntervalUs;
    public byte ReadOutputDefault;
    public uint ChipSelect;
    public byte Cs1Polarity;
    public byte Cs2Polarity;
    public ushort AutoDeactivateCs;
    public ushort ActiveDelayUs;
    public uint DeactivateDelayUs;
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
public unsafe struct Ch347NativeDeviceInfo
{
    public byte Index;
    public fixed byte DevicePath[260];
    public byte UsbClass;
    public byte FunctionType;
    public fixed byte DeviceId[64];
    public byte ChipMode;
    public nint DevHandle;
    public ushort BulkOutEndpointMaxSize;
    public ushort BulkInEndpointMaxSize;
    public byte UsbSpeedType;
    public byte InterfaceNumber;
    public byte DataUpEndpoint;
    public byte DataDownEndpoint;
    public fixed byte ProductString[64];
    public fixed byte ManufacturerString[64];
    public uint WriteTimeout;
    public uint ReadTimeout;
    public fixed byte FunctionDescription[64];
    public byte FirmwareVersion;

    public string DevicePathText { get { fixed (byte* p = DevicePath) return AnsiZ(p, 260); } }
    public string DeviceIdText { get { fixed (byte* p = DeviceId) return AnsiZ(p, 64); } }
    public string ProductText { get { fixed (byte* p = ProductString) return AnsiZ(p, 64); } }
    public string ManufacturerText { get { fixed (byte* p = ManufacturerString) return AnsiZ(p, 64); } }
    public string FunctionDescriptionText { get { fixed (byte* p = FunctionDescription) return AnsiZ(p, 64); } }

    private static string AnsiZ(byte* value, int length)
    {
        int end = new ReadOnlySpan<byte>(value, length).IndexOf((byte)0);
        return Marshal.PtrToStringAnsi((nint)value, end < 0 ? length : end) ?? string.Empty;
    }
}

public sealed record Ch347LibraryDiagnostics(
    bool IsLoaded,
    string? LoadedPath,
    string? FileVersion,
    IReadOnlyList<string> MissingRequiredExports,
    IReadOnlyDictionary<string, bool> OptionalExports,
    IReadOnlyList<string> Warnings,
    string? Error)
{
    public bool CanOpenDevices => IsLoaded && MissingRequiredExports.Count == 0;
}

internal static partial class Ch347Native
{
    internal const string LibraryName = "CH347DLL";
    private const string DllFileName = "CH347DLLA64.DLL";
    private const ushort PeMachineAmd64 = 0x8664;
    private static readonly object LoadGate = new();
    // P/Invoke stubs retain pointers into this module; keep it loaded until process exit.
    private static nint _libraryHandle;
    private static Ch347LibraryDiagnostics? _diagnostics;

    private static readonly string[] RequiredExports =
    [
        "CH347OpenDevice",
        "CH347CloseDevice",
        "CH347GetDeviceInfor",
        "CH347GetChipType",
        "CH347GetVersion",
        "CH347SetTimeout"
    ];

    private static readonly string[] OptionalExportNames =
    [
        "CH347SPI_Init",
        "CH347SPI_Write",
        "CH347SPI_Read",
        "CH347SPI_WriteRead",
        "CH347StreamSPI4",
        "CH347SPI_SetDataBits",
        "CH347SPI_SetChipSelect",
        "CH347GetSerialNumber",
        "CH347I2C_Set",
        "CH347StreamI2C",
        "CH347StreamI2C_RetACK",
        "CH347I2C_SetAckClk_DelayuS",
        "CH347I2C_SetDriverMode",
        "CH347I2C_SetIgnoreNack",
        "CH347GPIO_Get",
        "CH347GPIO_Set",
        "CH347SetIntRoutine",
        "CH347Jtag_INIT",
        "CH347Jtag_GetCfg",
        "CH347Jtag_TmsChange",
        "CH347Jtag_IoScanT",
        "CH347Jtag_ResetTrst",
        "CH347Jtag_SwitchTapStateEx",
        "CH347Jtag_WriteReadEx",
        "CH347Jtag_WriteRead_FastEx",
        "CH339GetChipFuncState"
    ];

    static Ch347Native()
    {
        NativeLibrary.SetDllImportResolver(typeof(Ch347Native).Assembly, ResolveLibrary);
    }

    [DllImport(LibraryName, EntryPoint = "CH347OpenDevice", CallingConvention = CallingConvention.StdCall, ExactSpelling = true, SetLastError = true)]
    internal static extern nint OpenDevice(uint index);

    [DllImport(LibraryName, EntryPoint = "CH347CloseDevice", CallingConvention = CallingConvention.StdCall, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool CloseDevice(uint index);

    [DllImport(LibraryName, EntryPoint = "CH347GetDeviceInfor", CallingConvention = CallingConvention.StdCall, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GetDeviceInfo(uint index, out Ch347NativeDeviceInfo info);

    [DllImport(LibraryName, EntryPoint = "CH347GetChipType", CallingConvention = CallingConvention.StdCall, ExactSpelling = true, SetLastError = true)]
    internal static extern byte GetChipType(uint index);

    [DllImport(LibraryName, EntryPoint = "CH347GetVersion", CallingConvention = CallingConvention.StdCall, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GetVersion(uint index, out byte driverVersion, out byte dllVersion, out byte deviceVersion, out byte chipType);

    [DllImport(LibraryName, EntryPoint = "CH347SetTimeout", CallingConvention = CallingConvention.StdCall, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool SetTimeout(uint index, uint writeTimeoutMs, uint readTimeoutMs);

    [DllImport(LibraryName, EntryPoint = "CH347SPI_Init", CallingConvention = CallingConvention.StdCall, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool SpiInit(uint index, in SpiConfig config);

    [DllImport(LibraryName, EntryPoint = "CH347SPI_Write", CallingConvention = CallingConvention.StdCall, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool SpiWrite(uint index, uint chipSelect, uint length, uint writeStep, [In] byte[] buffer);

    [DllImport(LibraryName, EntryPoint = "CH347SPI_Read", CallingConvention = CallingConvention.StdCall, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool SpiRead(uint index, uint chipSelect, uint outputLength, [In, Out] ref uint inputLength, [In, Out] byte[] buffer);

    [DllImport(LibraryName, EntryPoint = "CH347SPI_WriteRead", CallingConvention = CallingConvention.StdCall, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool SpiWriteRead(uint index, uint chipSelect, uint length, [In, Out] byte[] buffer);

    [DllImport(LibraryName, EntryPoint = "CH347StreamSPI4", CallingConvention = CallingConvention.StdCall, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool StreamSpi4(uint index, uint chipSelect, uint length, [In, Out] byte[] buffer);

    [DllImport(LibraryName, EntryPoint = "CH347SPI_SetDataBits", CallingConvention = CallingConvention.StdCall, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool SpiSetDataBits(uint index, byte dataBits);

    [DllImport(LibraryName, EntryPoint = "CH347SPI_SetChipSelect", CallingConvention = CallingConvention.StdCall, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool SpiSetChipSelect(uint index, ushort enableSelect, ushort chipSelect,
        uint autoDeactivate, uint activeDelayUs, uint deactivateDelayUs);

    [DllImport(LibraryName, EntryPoint = "CH347I2C_Set", CallingConvention = CallingConvention.StdCall, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool I2cSet(uint index, uint mode);

    [DllImport(LibraryName, EntryPoint = "CH347StreamI2C", CallingConvention = CallingConvention.StdCall, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool StreamI2c(uint index, uint writeLength, [In] byte[] writeBuffer,
        uint readLength, [Out] byte[]? readBuffer);

    [DllImport(LibraryName, EntryPoint = "CH347StreamI2C_RetACK", CallingConvention = CallingConvention.StdCall, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool StreamI2cRetAck(uint index, uint writeLength, [In] byte[] writeBuffer,
        uint readLength, [Out] byte[]? readBuffer, out uint ackCount);

    [DllImport(LibraryName, EntryPoint = "CH347GPIO_Get", CallingConvention = CallingConvention.StdCall, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GpioGet(uint index, out byte directionMask, out byte dataMask);

    [DllImport(LibraryName, EntryPoint = "CH347GPIO_Set", CallingConvention = CallingConvention.StdCall, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GpioSet(uint index, byte enableMask, byte directionMask, byte dataMask);

    internal static Ch347LibraryDiagnostics? GetCachedDiagnostics()
    {
        lock (LoadGate)
            return _libraryHandle != 0 ? _diagnostics : null;
    }

    internal static Ch347LibraryDiagnostics InspectLibrary()
    {
        lock (LoadGate)
        {
            if (_libraryHandle != 0 && _diagnostics is not null)
                return _diagnostics;

            var warnings = new List<string>();
            if (!OperatingSystem.IsWindows())
                return Failure("CH347 hardware support is available only on Windows.", warnings);
            if (RuntimeInformation.ProcessArchitecture != Architecture.X64)
                return Failure("The CH347 x64 DLL requires an x64 process.", warnings);

            string[] candidates =
            [
                Path.Combine(AppContext.BaseDirectory, "runtimes", "win-x64", "native", DllFileName),
                Path.Combine(AppContext.BaseDirectory, DllFileName),
                Path.Combine(Environment.SystemDirectory, DllFileName)
            ];

            foreach (string candidate in candidates)
            {
                if (!File.Exists(candidate))
                    continue;

                if (!TryReadPeMachine(candidate, out ushort machine, out string? peError))
                {
                    warnings.Add($"Ignored {candidate}: {peError}");
                    continue;
                }
                if (machine != PeMachineAmd64)
                {
                    warnings.Add($"Ignored {candidate}: PE machine 0x{machine:X4} is not x64.");
                    continue;
                }

                try
                {
                    if (NativeLibrary.TryLoad(candidate, typeof(Ch347Native).Assembly,
                        DllImportSearchPath.UseDllDirectoryForDependencies | DllImportSearchPath.System32, out _libraryHandle))
                    {
                        string? version = null;
                        try { version = FileVersionInfo.GetVersionInfo(candidate).FileVersion; }
                        catch (Exception ex) { warnings.Add($"Could not read the DLL file version: {ex.Message}"); }

                        string[] missing = RequiredExports
                            .Where(name => !NativeLibrary.TryGetExport(_libraryHandle, name, out _))
                            .ToArray();
                        var optional = OptionalExportNames.ToDictionary(
                            name => name,
                            name => NativeLibrary.TryGetExport(_libraryHandle, name, out _),
                            StringComparer.Ordinal);

                        string? error = missing.Length == 0
                            ? null
                            : "The CH347 DLL is missing required exports: " + string.Join(", ", missing);
                        _diagnostics = new Ch347LibraryDiagnostics(
                            true,
                            Path.GetFullPath(candidate),
                            version,
                            Array.AsReadOnly(missing),
                            new ReadOnlyDictionary<string, bool>(optional),
                            Array.AsReadOnly(warnings.ToArray()),
                            error);
                        return _diagnostics;
                    }
                    warnings.Add($"Could not load {candidate}.");
                }
                catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException or IOException or UnauthorizedAccessException)
                {
                    warnings.Add($"Could not load {candidate}: {ex.Message}");
                }
            }

            return Failure(
                $"{DllFileName} was not found or could not be loaded from the application runtime folder, application base directory, or Windows System32.",
                warnings);
        }
    }

    internal static void EnsureCanOpenDevices()
    {
        Ch347LibraryDiagnostics diagnostics = InspectLibrary();
        if (!diagnostics.IsLoaded)
            throw new DllNotFoundException(diagnostics.Error);
        if (!diagnostics.CanOpenDevices)
            throw new EntryPointNotFoundException(diagnostics.Error);
    }

    private static nint ResolveLibrary(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (!string.Equals(libraryName, LibraryName, StringComparison.Ordinal))
            return nint.Zero;

        Ch347LibraryDiagnostics diagnostics = InspectLibrary();
        if (_libraryHandle == 0)
            throw new DllNotFoundException(diagnostics.Error);
        return _libraryHandle;
    }

    private static Ch347LibraryDiagnostics Failure(string error, List<string> warnings)
        => new(
            false,
            null,
            null,
            Array.AsReadOnly(RequiredExports.ToArray()),
            new ReadOnlyDictionary<string, bool>(OptionalExportNames.ToDictionary(name => name, _ => false, StringComparer.Ordinal)),
            Array.AsReadOnly(warnings.ToArray()),
            error);

    private static bool TryReadPeMachine(string path, out ushort machine, out string? error)
    {
        machine = 0;
        error = null;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var pe = new PEReader(stream);
            if (pe.PEHeaders.PEHeader is null ||
                (pe.PEHeaders.CoffHeader.Characteristics & Characteristics.Dll) == 0)
            {
                error = "not a PE DLL image";
                return false;
            }
            machine = (ushort)pe.PEHeaders.CoffHeader.Machine;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or BadImageFormatException)
        {
            error = ex.Message;
            return false;
        }
    }
}
