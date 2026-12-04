using System.Text.Json;

namespace FlashProgrammer.Chips;

internal static partial class CatalogValidator
{
    private static void CheckSerialEepromProfile(string bus, JsonElement readId, JsonElement parameters, string rp, string pp)
    {
        Object(readId, rp, "method");
        Is(readId.GetProperty("method"), At(rp, "method"), "manual");
        if (bus == "SPI_EEPROM")
        {
            Object(parameters, pp, "addressBytes readOpcode writeOpcode readStatusOpcode writeEnableOpcode writeDisableOpcode busyMask welMask protectionMask writeStatusOpcode writeProtectEnableMask");
            N(parameters, "addressBytes", pp, 2, 2);
            foreach (var (field, value) in new (string, string)[]
            {
                ("readOpcode", "03"), ("writeOpcode", "02"), ("readStatusOpcode", "05"), ("writeEnableOpcode", "06"),
                ("writeDisableOpcode", "04"), ("busyMask", "01"), ("welMask", "02"), ("protectionMask", "0C"),
                ("writeStatusOpcode", "01"), ("writeProtectEnableMask", "80")
            }) Is(parameters.GetProperty(field), At(pp, field), value);
        }
        else
        {
            Object(parameters, pp, "addressBits wordBits dummyReadBits halfCycleUs");
            N(parameters, "addressBits", pp, 6, 6); N(parameters, "wordBits", pp, 16, 16);
            N(parameters, "dummyReadBits", pp, 1, 1); N(parameters, "halfCycleUs", pp, 500, 1000000);
        }
    }
}
