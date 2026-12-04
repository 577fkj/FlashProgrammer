using System.Buffers.Binary;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using FlashProgrammer.Core.Programmers;
using FlashProgrammer.Devices;

namespace FlashProgrammer.SelfTest;

internal static class Ch341AdapterChecks
{
    // Offline only: reflection, PE bytes, capability inference and pre-cancelled lifecycle calls; no native calls.
    public static void Run()
    {
        string[] before = VendorModules();
        Check(before.Length == 0, "vendor DLL must not already be loaded");
        Assembly assembly = typeof(Ch341Backend).Assembly;
        Type native = assembly.GetType("FlashProgrammer.Devices.Ch341Native", throwOnError: true)!;
        Check(IntPtr.Size == 8 && Marshal.SizeOf<uint>() == 4 && Marshal.SizeOf<bool>() == 4,
            "x64 HANDLE, Windows ULONG and BOOL widths");
        var signatures = new (string Name, Type Result, Type[] Arguments)[]
        {
            ("OpenDeviceDelegate", typeof(nint), [typeof(uint)]),
            ("CloseDeviceDelegate", typeof(void), [typeof(uint)]),
            ("GetDeviceNameDelegate", typeof(nint), [typeof(uint)]),
            ("GetVerICDelegate", typeof(uint), [typeof(uint)]),
            ("GetVersionDelegate", typeof(uint), []),
            ("SetTimeoutDelegate", typeof(bool), [typeof(uint), typeof(uint), typeof(uint)])
        };
        foreach (var signature in signatures)
        {
            Type type = native.GetNestedType(signature.Name, BindingFlags.NonPublic)!;
            MethodInfo invoke = type.GetMethod("Invoke")!;
            Check(type.GetCustomAttribute<UnmanagedFunctionPointerAttribute>() is
                { CallingConvention: CallingConvention.StdCall, SetLastError: true }, signature.Name + " WINAPI ABI");
            Check(invoke.ReturnType == signature.Result &&
                invoke.GetParameters().Select(parameter => parameter.ParameterType).SequenceEqual(signature.Arguments),
                signature.Name + " header signature");
            if (signature.Result == typeof(bool))
                Check(invoke.ReturnParameter.GetCustomAttribute<MarshalAsAttribute>()?.Value == UnmanagedType.Bool,
                    "SetTimeout uses four-byte BOOL");
        }
        Check((uint)native.GetField("IndexCount", BindingFlags.NonPublic | BindingFlags.Static)!.GetRawConstantValue()! == 16,
            "header maximum of 16 indices");
        Check((int)native.GetField("MaxDevicePathSize", BindingFlags.NonPublic | BindingFlags.Static)!.GetRawConstantValue()! == 128,
            "header maximum device path size");
        Check((DllImportSearchPath)native.GetField("DependencySearchPath", BindingFlags.NonPublic | BindingFlags.Static)!.GetRawConstantValue()!
            == DllImportSearchPath.System32, "System32-only dependency policy");
        Check(native.GetMethods(BindingFlags.Static | BindingFlags.NonPublic).All(method => method.GetCustomAttribute<DllImportAttribute>() is null),
            "dynamic bindings do not register a competing DllImport resolver");
        var backend = new Ch341Backend();
        Check(backend is IProgrammerBackend && backend.Id == "ch341" && backend.Connection is null,
            "construction is disconnected and offline");

        const string suffix = "#instance&0#{77989ADF-06DB-4025-92E8-40D902C03B0A}";
        const string parallel = @"\\?\USB#VID_1A86&PID_5512" + suffix;
        foreach (string identity in new[] { parallel, parallel.ToLowerInvariant(), "  " + parallel + "  ",
            @"\\?\USB#VID_4348&PID_5512" + suffix, @"\\?\USB#VID_1A86&PID_5512&REV_0250" + suffix })
            Capability(identity, 0x20, true);
        foreach (string path in new[] { @"\\?\USB#VID_1A86&PID_55DB" + suffix,
            @"\\?\USB#VID_1A86&PID_55DE&MI_04" + suffix })
            Check(!Ch341Backend.IsParallelDevicePath(path),
                "the direct parallel-path filter rejects CH347T and CH347F composite paths");
        using (var canceled = new CancellationTokenSource())
        {
            canceled.Cancel();
            try
            {
                _ = backend.ConnectAsync(new ProgrammerDevice("CH341", 0, parallel, "synthetic",
                    ProgrammerFunctions.None, false, ""), canceled.Token).GetAwaiter().GetResult();
                throw new Exception("Pre-cancelled CH341 connection unexpectedly succeeded.");
            }
            catch (OperationCanceledException) { }
            backend.DisconnectAsync(canceled.Token).GetAwaiter().GetResult();
            backend.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
        Check(!Ch341Backend.IsParallelDevicePath(@"\\?\USB#VID_1A86&PID_5523" + suffix),
            "the direct parallel-path filter rejects a CH341 serial path");
        string malformed = parallel[..parallel.LastIndexOf('#')] + "#not-a-guid";
        Check(!Ch341Backend.IsParallelDevicePath(malformed),
            "the direct parallel-path filter rejects malformed paths");
        foreach (uint? revision in new uint?[] { null, 0, 0x10, 0x21, 0x200, uint.MaxValue })
            Capability(parallel, revision, false);
        foreach (string? identity in new[] { null, "", "  ", "CH341A", "COM3", "USB Serial CH341A",
            @"\\?\USB#VID_1A86&PID_5523" + suffix, @"\\?\USB#VID_1A86&PID_7523" + suffix,
            @"\\?\USB#VID_4348&PID_5523" + suffix, @"\\?\USB#VID_FFFF&PID_5512" + suffix,
            @"\\?\USB#VID_1A86&PID_55120" + suffix, @"\\?\USB#VID_1A86&PID_5512&MI_00" + suffix,
            @"\\?\USB#VID_1A86&PID_5512&REV_bad!" + suffix, "prefix" + parallel,
            @"\\?\USB#VID_1A86&PID_5512#instance&0#not-a-guid", @"\\?\USB#VID_1A86&PID_5512" })
            Capability(identity, 0x20, false);

        MethodInfo validate = native.GetMethod("TryValidatePeImage", BindingFlags.Static | BindingFlags.NonPublic)!;
        void Image(byte[] bytes, bool expected, string label)
        {
            using var stream = new MemoryStream(bytes, writable: false);
            object?[] arguments = [stream, null];
            bool valid = (bool)validate.Invoke(null, arguments)!;
            Check(valid == expected && (valid ? arguments[1] is null : arguments[1] is string), label);
            Check(stream.CanRead, "PE inspection does not dispose its caller's stream");
        }
        Image([], false, "empty image rejected as data");
        Image([0x4D, 0x5A], false, "truncated image rejected as data");
        byte[] ownDll = File.ReadAllBytes(assembly.Location);
        Image(ownDll, true, "x64 PE DLL accepted as data without loading");
        int peOffset = BinaryPrimitives.ReadInt32LittleEndian(ownDll.AsSpan(0x3C));
        foreach (ushort machine in new ushort[] { 0x014C, 0xAA64, 0 })
        {
            byte[] bytes = (byte[])ownDll.Clone();
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(peOffset + 4), machine);
            Image(bytes, false, "non-x64 PE machine rejected as data");
        }
        byte[] executable = (byte[])ownDll.Clone();
        ushort flags = BinaryPrimitives.ReadUInt16LittleEndian(executable.AsSpan(peOffset + 22));
        BinaryPrimitives.WriteUInt16LittleEndian(executable.AsSpan(peOffset + 22), (ushort)(flags & ~0x2000));
        Image(executable, false, "PE without DLL characteristic rejected as data");
        byte[] wrongMagic = (byte[])ownDll.Clone();
        BinaryPrimitives.WriteUInt16LittleEndian(wrongMagic.AsSpan(peOffset + 24), 0);
        Image(wrongMagic, false, "invalid optional header rejected as data");
        Check(VendorModules().Length == 0, "offline ABI/PE/capability checks must not load vendor DLLs");
        Console.WriteLine("CH341 adapter checks passed (offline ABI/capabilities/PE-as-data; no vendor DLL loads or device opens).");
    }

    private static void Capability(string? identity, uint? revision, bool known)
    {
        var actual = Ch341Backend.InferCapabilities(identity, revision);
        Check(actual.Known == known && actual.Functions == (known ? ProgrammerFunctions.Spi | ProgrammerFunctions.I2c : ProgrammerFunctions.None)
            && !string.IsNullOrWhiteSpace(actual.Note), "conservative CH341A parallel interface qualification");
    }

    private static string[] VendorModules() => Process.GetCurrentProcess().Modules.Cast<ProcessModule>()
        .Select(module => module.ModuleName ?? "")
        .Where(name => (name.StartsWith("CH341DLL", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("CH347DLL", StringComparison.OrdinalIgnoreCase) ||
            StringComparer.OrdinalIgnoreCase.Equals(name, "CH341DLLA64.DLL")) && name.EndsWith(".DLL", StringComparison.OrdinalIgnoreCase))
        .ToArray();

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception("CH341 adapter check failed: " + message);
    }
}
