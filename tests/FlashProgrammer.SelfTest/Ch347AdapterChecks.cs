using System.Diagnostics;
using FlashProgrammer.Core.Programmers;
using FlashProgrammer.Devices;

namespace FlashProgrammer.SelfTest;

internal static class Ch347AdapterChecks
{
    // Offline only: conversion and file leases; never call native inspection or device APIs here.
    public static void Run()
    {
        string identity = "\\\\synthetic-" + Guid.NewGuid().ToString("N") + "\\CH347";
        DeviceCapabilities capabilities = new(DeviceFunctions.Spi | DeviceFunctions.I2c | DeviceFunctions.Gpio, true,
            "inferred interface");
        DeviceDescriptor descriptor = new(
            7, "  " + identity + "  ", "id", "USB CH347", "WCH", "SPI interface", 1, 1, 1, 2,
            0, 3, 1, 500, 500, null, capabilities, null);

        ProgrammerDevice? converted = Ch347Backend.ConvertDescriptor(descriptor);
        Check(converted is not null, "CH347T descriptor converts");
        Check(converted!.BackendId == "ch347" && converted.Index == 7 && converted.Identity == identity,
            "conversion preserves backend/index and trims stable identity");
        Check(converted.Functions == (ProgrammerFunctions.Spi | ProgrammerFunctions.I2c | ProgrammerFunctions.Gpio) &&
            converted.CapabilitiesKnown && converted.Name.Contains("CH347T", StringComparison.Ordinal),
            "conversion preserves known capabilities and chip name");
        Check(converted.Details.Contains("WCH", StringComparison.Ordinal) &&
            converted.Details.Contains("inferred interface", StringComparison.Ordinal),
            "conversion retains readable descriptor details");

        foreach ((DeviceFunctions native, ProgrammerFunctions expected) in new[]
        {
            (DeviceFunctions.None, ProgrammerFunctions.None),
            (DeviceFunctions.Spi, ProgrammerFunctions.Spi),
            (DeviceFunctions.I2c, ProgrammerFunctions.I2c),
            (DeviceFunctions.Jtag, ProgrammerFunctions.Jtag),
            (DeviceFunctions.Gpio, ProgrammerFunctions.Gpio),
            (DeviceFunctions.Uart, ProgrammerFunctions.Uart)
        })
        {
            ProgrammerDevice mapped = Ch347Backend.ConvertDescriptor(descriptor with
            {
                ChipType = 2,
                Capabilities = new DeviceCapabilities(native, true, "individual capability")
            })!;
            Check(mapped.Functions == expected && mapped.CapabilitiesKnown &&
                mapped.Name.Contains("CH347F", StringComparison.Ordinal), "CH347F individual capability mapping");
        }
        ProgrammerDevice unknown = Ch347Backend.ConvertDescriptor(descriptor with
        {
            Capabilities = new DeviceCapabilities(DeviceFunctions.None, false, "unknown interface"),
            DiagnosticNote = "version unavailable"
        })!;
        Check(!unknown.CapabilitiesKnown && unknown.Functions == ProgrammerFunctions.None &&
            unknown.Details.Contains("unknown interface", StringComparison.Ordinal) &&
            unknown.Details.Contains("version unavailable", StringComparison.Ordinal),
            "unknown capability state and diagnostic note remain conservative");

        DeviceDescriptor unsupported = descriptor with { ChipType = 3 };
        Check(Ch347Backend.ConvertDescriptor(unsupported) is null,
            "CH339W is not advertised by the CH347 backend");
        Check(Ch347Backend.ConvertDescriptor(descriptor with { ChipType = 0 }) is null,
            "CH341 is not advertised by the CH347 backend");

        using (var canceled = new CancellationTokenSource())
        {
            canceled.Cancel();
            var backend = new Ch347Backend();
            Check(!backend.CanReadNorMemory, "offline CH347 read availability stays false");
            Check(!backend.CanDebugSpi && !backend.CanDebugI2c && !backend.CanDebugGpio,
                "offline CH347 debug availability stays false without loading native exports");
            Check(!Process.GetCurrentProcess().Modules.Cast<ProcessModule>().Any(module =>
                module.ModuleName is not null && module.ModuleName.StartsWith("CH347DLL", StringComparison.OrdinalIgnoreCase) &&
                module.ModuleName.EndsWith(".DLL", StringComparison.OrdinalIgnoreCase)),
                "offline read availability does not load the vendor DLL");
            try
            {
                _ = backend.ConnectAsync(new ProgrammerDevice("CH347", 0, identity, "synthetic",
                    ProgrammerFunctions.None, false, ""), canceled.Token).GetAwaiter().GetResult();
                throw new Exception("Pre-cancelled CH347 connection unexpectedly succeeded.");
            }
            catch (OperationCanceledException) { }
            backend.DisconnectAsync(canceled.Token).GetAwaiter().GetResult();
        }

        string slotKey = "slot:ch347:synthetic-" + Guid.NewGuid().ToString("N");
        using (DeviceLease? firstSlot = DeviceLease.TryAcquire(slotKey))
        {
            Check(firstSlot is not null, "synthetic slot lease acquired");
            using DeviceLease? competingSlot = DeviceLease.TryAcquire(slotKey);
            Check(competingSlot is null, "same slot is excluded while held");
        }
        using (DeviceLease? reacquiredSlot = DeviceLease.TryAcquire(slotKey))
            Check(reacquiredSlot is not null, "slot lease can be reacquired after release");

        string identityKey = "identity:" + identity;
        using (DeviceLease? firstIdentity = DeviceLease.TryAcquire(identityKey))
        {
            Check(firstIdentity is not null, "synthetic identity lease acquired");
            using DeviceLease? competingIdentity = DeviceLease.TryAcquire("IDENTITY:" + identity.ToUpperInvariant());
            Check(competingIdentity is null,
                "identity lease keys are case-insensitive across cooperating instances");
        }
        using (DeviceLease? reacquiredIdentity = DeviceLease.TryAcquire(identityKey))
            Check(reacquiredIdentity is not null, "identity lease can be reacquired after release");

        var diagnostics = new Ch347LibraryDiagnostics(false, null, null, ["CH347OpenDevice"],
            new Dictionary<string, bool> { ["CH347GetVersion"] = false }, ["offline warning"], "DLL unavailable");
        string diagnosticText = Ch347Backend.FormatDiagnostics(diagnostics);
        Check(diagnosticText.Contains("unavailable", StringComparison.OrdinalIgnoreCase) &&
            diagnosticText.Contains("CH347OpenDevice", StringComparison.Ordinal) &&
            diagnosticText.Contains("offline warning", StringComparison.Ordinal),
            "diagnostics are readable without loading the DLL");

        Console.WriteLine("CH347 adapter checks passed (offline conversion/leases; no vendor DLL loaded; no devices opened).");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception("CH347 adapter check failed: " + message);
    }
}
