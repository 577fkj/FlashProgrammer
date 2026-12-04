using System.Runtime.InteropServices;

namespace FlashProgrammer.Devices;

internal static partial class Ch347Native
{
    [DllImport(LibraryName, EntryPoint = "CH347Jtag_INIT", CallingConvention = CallingConvention.StdCall, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool JtagInit(uint index, byte clock);

    [DllImport(LibraryName, EntryPoint = "CH347Jtag_GetCfg", CallingConvention = CallingConvention.StdCall, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool JtagGetConfig(uint index, out byte clock);

    [DllImport(LibraryName, EntryPoint = "CH347Jtag_TmsChange", CallingConvention = CallingConvention.StdCall, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool JtagTmsChange(uint index, [In] byte[] packedBits, uint step, uint skip);

    [DllImport(LibraryName, EntryPoint = "CH347Jtag_IoScanT", CallingConvention = CallingConvention.StdCall, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool JtagIoScan(uint index, [In, Out] byte[] packedData, uint bitLength,
        [MarshalAs(UnmanagedType.Bool)] bool read, [MarshalAs(UnmanagedType.Bool)] bool lastPacket);

    [DllImport(LibraryName, EntryPoint = "CH347Jtag_ResetTrst", CallingConvention = CallingConvention.StdCall, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool JtagResetTrst(uint index, [MarshalAs(UnmanagedType.Bool)] bool high);
}
