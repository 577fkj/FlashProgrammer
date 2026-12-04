using System.Runtime.InteropServices;

namespace FlashProgrammer.Devices;

internal static partial class Ch347Native
{
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    internal delegate void GpioInterruptCallback(nint status);

    [DllImport(LibraryName, EntryPoint = "CH347SetIntRoutine", CallingConvention = CallingConvention.StdCall, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool SetInterruptRoutine(uint index, byte int0Pin, byte int0Edge,
        byte int1Pin, byte int1Edge, GpioInterruptCallback? callback);
}
