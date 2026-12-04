using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using FlashProgrammer.App;
using FlashProgrammer.Chips;
using FlashProgrammer.Core.Programmers;

internal static partial class Program
{
    private static async Task CheckStatusProtocolsAsync(ChipCatalog source)
    {
        JsonObject original = JsonNode.Parse(File.ReadAllBytes(source.FilePath))!.AsObject();
        ChipCatalog Parse(Action<JsonObject>? mutation = null)
        {
            JsonObject root = (JsonObject)original.DeepClone();
            mutation?.Invoke(root);
            using JsonDocument document = JsonDocument.Parse(root.ToJsonString());
            MethodInfo validator = typeof(ChipCatalog).Assembly.GetType("FlashProgrammer.Chips.CatalogValidator")!
                .GetMethod("Validate", BindingFlags.NonPublic | BindingFlags.Static)!;
            Dictionary<string, int> lengths;
            try { lengths = (Dictionary<string, int>)validator.Invoke(null, [document.RootElement])!; }
            catch (TargetInvocationException error) when (error.InnerException is InvalidDataException)
            { throw error.InnerException; }
            return (ChipCatalog)typeof(ChipCatalog).GetConstructors(Private).Single()
                .Invoke([source.FilePath, "", document.RootElement, lengths]);
        }
        JsonNode Entry(JsonObject root, string key) => root["chips"]!.AsArray().Single(chip => chip!["key"]!.GetValue<string>() == key)!;
        foreach (ChipEntry chip in source.SelectableChips.Where(chip => chip.NorStatusEditorProtocol is not null || chip.Model == "MX25L3205"))
        {
            ChipCatalog renamed = Parse(root => Entry(root, chip.Key)["model"] = "Status test " + chip.Key);
            ChipEntry renamedChip = renamed.SelectableChips.Single(entry => entry.Key == chip.Key);
            NorStatusProfile profile = NorStatusProfile.FromCatalog(renamed, renamedChip);
            ChipStatusDefinition definition = chip.NorStatusEditorProtocol is null ? chip.StatusRegisters! : new("test", "test", "model", 2,
                profile.Registers.Select(register => new ChipStatusRegisterDefinition(register.Index, register.Name,
                    register.ReadOpcode.ToString("X2"), 1, 0, Enumerable.Repeat("", 8).ToArray())).ToArray(), [new("01", [0, 1])]);
            byte[] id = Convert.FromHexString(Entry(original, chip.Key)["idMatch"]![0]!["value"]!.GetValue<string>());
            var spi = new StatusSpi(definition) { Id = id, Values = [0, 2, 0] };
            NorStatusSnapshot before = await NorStatusRegisters.ReadAsync(profile, spi, manualTargetConfirmed: true);
            NorStatusSnapshot desired = before with { Sr1 = 0x1C };
            Check(await NorStatusRegisters.WriteAsync(profile, before, desired, true, spi, manualTargetConfirmed: true) == desired,
                "renamed record reads and writes through its declared protocol");

            foreach (NorStatusRegisterDescriptor register in profile.Registers.Where(register => register.OneTimeMask != 0))
            {
                byte mask = (byte)(register.OneTimeMask & -register.OneTimeMask);
                NorStatusSnapshot otp = register.Index == 0 ? desired with { Sr1 = (byte)(desired.Sr1 ^ mask) }
                    : register.Index == 1 ? desired with { Sr2 = (byte)(desired.Sr2 ^ mask) }
                    : desired with { Sr3 = (byte)(desired.Sr3 ^ mask) };
                int calls = spi.Calls;
                await Reject(() => NorStatusRegisters.WriteAsync(profile, desired, otp, true, spi, manualTargetConfirmed: true));
                Check(spi.Calls == calls, "OTP writes are rejected before transfers");
            }
            foreach (NorStatusWriteRestriction rule in profile.EditorProtocol.ForbiddenWrites)
            {
                NorStatusSnapshot locked = desired with { Sr1 = (byte)(desired.Sr1 | rule.Sr1Mask),
                    Sr2 = (byte)(desired.Sr2 | rule.Sr2Mask), Sr3 = (byte)(desired.Sr3 | rule.Sr3Mask) };
                int calls = spi.Calls;
                Check(profile.IsForbiddenWrite(locked), "configured lock state is forbidden");
                await Reject(() => NorStatusRegisters.WriteAsync(profile, desired, locked, true, spi, manualTargetConfirmed: true));
                Check(spi.Calls == calls, "permanent and power-down locks are rejected before transfers");
                int uiWrites = 0, confirmations = 0, warnings = 0;
                Type editorType = typeof(MainWindow).Assembly.GetType("FlashProgrammer.App.NorStatusEditorWindow")!;
                var editor = (Window)Activator.CreateInstance(editorType,
                    [profile, renamedChip.Model,
                     new Func<bool, CancellationToken, Task<NorStatusSnapshot>>((_, _) => Task.FromResult(desired)),
                     new Func<NorStatusSnapshot, NorStatusSnapshot, bool, CancellationToken, Task<NorStatusSnapshot>>((_, value, _, _) =>
                         { uiWrites++; return Task.FromResult(value); }),
                     new Action<string>(_ => { }), new Func<string, bool>(_ => { confirmations++; return true; }),
                     new Action<string>(_ => warnings++)])!;
                await (Task)editorType.GetMethod("ReadForTestAsync", Private)!.Invoke(editor, null)!;
                ((TextBox)editorType.GetMethod("RegisterHexForTest", Private)!.Invoke(editor, [0])!).Text = locked.Sr1.ToString("X2");
                ((TextBox)editorType.GetMethod("RegisterHexForTest", Private)!.Invoke(editor, [1])!).Text = locked.Sr2.ToString("X2");
                await (Task)editorType.GetMethod("WriteForTestAsync", Private)!.Invoke(editor, null)!;
                Check(uiWrites == 0 && confirmations == 0 && warnings == 1,
                    "renamed status editor rejects configured lock states before write confirmation");
                editor.Close();
            }
            if (profile.EditorProtocol.Strategy == "gd25q80c-status-v1")
            {
                int calls = spi.Calls;
                await Reject(() => NorStatusRegisters.WriteAsync(profile, desired, desired with { Sr2 = 3 }, true, spi,
                    manualTargetConfirmed: true));
                Check(spi.Calls == calls, "SRP1 alone remains prohibited");
            }

            if (chip.NorStatusEditorProtocol is not null)
            {
                Action<JsonNode>[] invalid = [
                    entry => entry["norStatusEditor"]!["strategy"] = "unknown-status-v1",
                    entry => entry["norStatusEditor"]!["registers"]![0]!["editableMask"] = "FF",
                    entry => entry["norStatusEditor"]!["registers"]![1]!["oneTimeMask"] = "00",
                    entry => entry["norStatusEditor"]!["registers"]![0]!["readOpcode"] = "20",
                    entry => entry["norStatusEditor"]!["writeOpcode"] = "C7",
                    entry => entry["norStatusEditor"]!["registerCount"] = 1,
                    entry => entry["norStatusEditor"]!["volatileWrite"] = !profile.EditorProtocol.VolatileWrite,
                    entry => entry["norStatusEditor"]!["manualTargetConfirmation"] = !profile.EditorProtocol.ManualTargetConfirmation,
                    entry => entry["norStatusEditor"]!["idle1Mask"] = "00",
                    entry => entry["idMatch"]![0]!["value"] = "123456",
                    entry => entry["idMatch"]![0]!["mask"] = "FFFF00",
                    entry => entry["geometry"]!["capacityBytes"] = chip.CapacityBytes * 2,
                    entry => entry["norStatusEditor"]!.AsObject().Remove("forbiddenWrites")];
                foreach (Action<JsonNode> mutation in invalid)
                    Invalid(root => mutation(Entry(root, chip.Key)));
                if (profile.EditorProtocol.ForbiddenWrites.Count > 0)
                    Invalid(root => Entry(root, chip.Key)["norStatusEditor"]!["forbiddenWrites"] = new JsonArray());
                Invalid(root => Entry(root, chip.Key).AsObject().Remove("norStatusEditor"));
                Invalid(root => Entry(root, chip.Key)["statusRegisters"]!["protocol"] = "catalog-status-v1");
                if (chip.ManualIdSelection)
                    Invalid(root => Entry(root, chip.Key).AsObject().Remove("manualIdSelection"));
            }
            else
            {
                Invalid(root => Entry(root, chip.Key)["statusRegisters"]!.AsObject().Remove("protocol"));
                foreach (string mask in new[] { "readOnlyMask", "editableMask", "oneTimeMask" })
                    Invalid(root => Entry(root, chip.Key)["statusRegisters"]!["registers"]![0]![mask] = "FF");
                ChipCatalog readOnly = Parse(root =>
                {
                    JsonNode register = Entry(root, chip.Key)["statusRegisters"]!["registers"]![0]!;
                    foreach (string name in new[] { "readOnlyMask", "editableMask", "oneTimeMask" }) register.AsObject().Remove(name);
                });
                Check(!NorStatusProfile.FromCatalog(readOnly, readOnly.SelectableChips.Single(entry => entry.Key == chip.Key)).CanWriteProtection,
                    "missing permissions retain read access without write authorization");
            }
        }
        Console.WriteLine("PASS: protocol-driven renamed records, invalid configuration rejection, read-only/OTP and lock protections.");

        void Invalid(Action<JsonObject> mutation)
        {
            try { Parse(mutation); }
            catch (InvalidDataException) { return; }
            throw new Exception("Invalid status configuration was accepted.");
        }
        static async Task Reject(Func<Task> action)
        {
            try { await action(); }
            catch (InvalidOperationException) { return; }
            throw new Exception("Forbidden status write was accepted.");
        }
    }
}
