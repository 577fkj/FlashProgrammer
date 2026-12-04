using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;

namespace FlashProgrammer.Devices;

// ABI: WCH CH341DLL.H (HANDLE/VOID/PVOID/ULONG/BOOL, WINAPI), not the 32-bit Pascal HANDLE declaration.
// https://github.com/TalusL/ch341a-SPI-helper-debug/blob/master/ch341a%20SPI%20helper%20debugger/native/CH341DLL.H
// Lifecycle reference: https://github.com/therealdreg/asprogrammer-dregmod/blob/main/software/ch341hw.pas
internal static class Ch341Native
{
    internal const string DllFileName = "CH341DLLA64.DLL";
    internal const uint IndexCount = 16; // mCH341_MAX_NUMBER in CH341DLL.H
    internal const int MaxDevicePathSize = 128;
    internal const DllImportSearchPath DependencySearchPath = DllImportSearchPath.System32;
    private static readonly string[] RequiredExports = ["CH341OpenDevice", "CH341CloseDevice", "CH341GetDeviceName"];
    private static LibraryState? loaded;

    [UnmanagedFunctionPointer(CallingConvention.StdCall, SetLastError = true)]
    internal delegate nint OpenDeviceDelegate(uint index);
    [UnmanagedFunctionPointer(CallingConvention.StdCall, SetLastError = true)]
    internal delegate void CloseDeviceDelegate(uint index);
    [UnmanagedFunctionPointer(CallingConvention.StdCall, SetLastError = true)]
    internal delegate nint GetDeviceNameDelegate(uint index);
    [UnmanagedFunctionPointer(CallingConvention.StdCall, SetLastError = true)]
    internal delegate uint GetVerICDelegate(uint index);
    [UnmanagedFunctionPointer(CallingConvention.StdCall, SetLastError = true)]
    internal delegate uint GetVersionDelegate();
    [UnmanagedFunctionPointer(CallingConvention.StdCall, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal delegate bool SetTimeoutDelegate(uint index, uint writeTimeoutMs, uint readTimeoutMs);

    internal sealed class Api(nint module)
    {
        internal OpenDeviceDelegate OpenDevice { get; } = Required<OpenDeviceDelegate>(module, "CH341OpenDevice");
        internal CloseDeviceDelegate CloseDevice { get; } = Required<CloseDeviceDelegate>(module, "CH341CloseDevice");
        internal GetDeviceNameDelegate GetDeviceName { get; } = Required<GetDeviceNameDelegate>(module, "CH341GetDeviceName");
        internal GetVerICDelegate? GetVerIC { get; } = Optional<GetVerICDelegate>(module, "CH341GetVerIC");
        internal GetVersionDelegate? GetVersion { get; } = Optional<GetVersionDelegate>(module, "CH341GetVersion");
        internal GetVersionDelegate? GetDrvVersion { get; } = Optional<GetVersionDelegate>(module, "CH341GetDrvVersion");
        internal SetTimeoutDelegate? SetTimeout { get; } = Optional<SetTimeoutDelegate>(module, "CH341SetTimeout");
    }

    internal sealed record LibraryState(Api? Api, string? Path, IReadOnlyList<string> Warnings, string? Error);

    // Called only by explicit Scan/Connect/Diagnose under Ch341Backend's process-wide gate.
    // No resolver registration, native loading, or native calls in type/instance initializers.
    internal static LibraryState Load()
    {
        if (loaded is not null) return loaded;
        var warnings = new List<string>();
        LibraryState Failure(string error) => new(null, null, warnings.AsReadOnly(), error);
        if (!OperatingSystem.IsWindows()) return Failure("CH341 hardware support requires Windows.");
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64)
            return Failure("The CH341 x64 adapter requires an x64 process.");

        string[] candidates =
        [
            System.IO.Path.GetFullPath(System.IO.Path.Combine(AppContext.BaseDirectory, "runtimes", "win-x64", "native", DllFileName)),
            System.IO.Path.GetFullPath(System.IO.Path.Combine(AppContext.BaseDirectory, DllFileName)),
            System.IO.Path.GetFullPath(System.IO.Path.Combine(Environment.SystemDirectory, DllFileName))
        ];
        foreach (string candidate in candidates)
        {
            if (!File.Exists(candidate)) continue;
            nint module = 0;
            try
            {
                // Keep the validated file open without write/delete sharing through the load.
                using var stream = new FileStream(candidate, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (!TryValidatePeImage(stream, out string? error))
                {
                    warnings.Add($"Ignored {candidate}: {error}");
                    continue;
                }
                // Absolute main-module path; dependencies may resolve from System32 only.
                if (!NativeLibrary.TryLoad(candidate, typeof(Ch341Native).Assembly, DependencySearchPath, out module))
                {
                    warnings.Add($"Could not load {candidate} with System32-only dependencies.");
                    continue;
                }
                string[] missing = RequiredExports.Where(name => !NativeLibrary.TryGetExport(module, name, out _)).ToArray();
                if (missing.Length != 0)
                {
                    warnings.Add($"Ignored {candidate}: missing required exports: {string.Join(", ", missing)}.");
                    continue;
                }
                var api = new Api(module);
                if (api.GetVerIC is null) warnings.Add("CH341GetVerIC unavailable: no SPI/I2C capability will be assumed.");
                if (api.SetTimeout is null) warnings.Add("CH341SetTimeout unavailable: vendor calls may use the driver's default timeout.");
                loaded = new LibraryState(api, candidate, warnings.AsReadOnly(), null);
                // Delegates reference this module. Retain it until process exit, including after failed device cleanup.
                module = 0;
                return loaded;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException or
                DllNotFoundException or EntryPointNotFoundException or ArgumentException)
            {
                warnings.Add($"Could not use {candidate}: {ex.Message}");
            }
            finally
            {
                if (module != 0) NativeLibrary.Free(module);
            }
        }
        return Failure($"{DllFileName} unavailable. Supply a trusted x64 PE DLL in runtimes/win-x64/native, the application directory, or Windows System32. No binary is distributed.");
    }

    // Inspects data only. Tests call this without loading any module.
    internal static bool TryValidatePeImage(Stream stream, out string? error)
    {
        error = null;
        try
        {
            using var pe = new PEReader(stream, PEStreamOptions.LeaveOpen);
            if (pe.PEHeaders.PEHeader is null || (pe.PEHeaders.CoffHeader.Characteristics & Characteristics.Dll) == 0)
                error = "not a PE DLL image";
            else if (pe.PEHeaders.CoffHeader.Machine != Machine.Amd64 || pe.PEHeaders.PEHeader.Magic != PEMagic.PE32Plus)
                error = "not an x64 PE32+ image";
            return error is null;
        }
        catch (Exception ex) when (ex is IOException or BadImageFormatException or ArgumentException or InvalidOperationException)
        {
            error = ex.Message;
            return false;
        }
    }

    private static T Required<T>(nint module, string name) where T : Delegate
        => Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(module, name));
    private static T? Optional<T>(nint module, string name) where T : Delegate
        => NativeLibrary.TryGetExport(module, name, out nint address) ? Marshal.GetDelegateForFunctionPointer<T>(address) : null;
}
