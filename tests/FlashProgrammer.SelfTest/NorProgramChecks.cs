using System.Text.Json.Nodes;
using FlashProgrammer.Chips;
using FlashProgrammer.Core.Programmers;

namespace FlashProgrammer.SelfTest;

internal static class NorProgramChecks
{
    public static async Task RunAsync()
    {
        HardwareNorQualificationChecks.CheckPreflightImages();
        HardwareNorFullQualificationChecks.CheckOffline();
        string directory = Path.Combine(Path.GetTempPath(), "nor-program-check-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string path = Path.Combine(directory, "chips.json");
            ChipCatalog reference = LoadCatalog(path);
            ChipEntry referenceNor = reference.Chips.Single(chip => chip.Model == "W25Q64JVSSIQ");
            Check(referenceNor.WritesAllowed, "supported NOR programming is available from validated protocol parameters");
            _ = NorProgramProfile.FromCatalog(reference, referenceNor);

            ChipCatalog catalog = LoadCatalog(path);
            NorProgramProfile profile = NorProgramProfile.FromCatalog(catalog, catalog.Chips.Single(chip => chip.Model == "W25Q64JVSSIQ"));
            await CheckManualW25Q32Async(catalog);
            Check(profile.CapacityBytes == 8L << 20 && profile.PageBytes == 256 && profile.ReadCommand == NorReadCommand.Read03 &&
                profile.ClockHz == 1_000_000 && profile.ClockIndex == 6 && profile.ActualClockHz == 937_500,
                "3-byte profile exposes validated geometry and floors its SPI clock below the selected limit");

            await CheckPageWritesAsync(profile);
            await CheckProgrammerInterfaceAdapterAsync(profile);
            await CheckZeroToOneAndBoundsAsync(profile);
            await CheckWriteEnableAndBusyAsync(profile);
            await CheckReadbackFailureAsync(profile);
            await CheckEraseAsync(profile);
            await CheckFourByteBoundaryAsync(path);
            ChipCatalog bundled = ChipCatalog.Load(Path.Combine(AppContext.BaseDirectory, "chips.json"));
            foreach (ChipEntry chip in bundled.Chips.Skip(8))
            {
                NorProgramProfile added = NorProgramProfile.FromCatalog(bundled, chip);
                var target = new NorSimulation(added, sparse: true);
                long address = added.CapacityBytes - 16;
                byte[] bytes = Enumerable.Range(0, 16).Select(value => (byte)(value * 13)).ToArray();
                using var input = new MemoryStream(bytes, writable: false);
                Check(await NorProgrammer.ProgramAsync(added, address, input, 0, bytes.Length, target, target) == bytes.Length &&
                    (await target.ReadAsync(checked((uint)address), bytes.Length, default)).SequenceEqual(bytes),
                    chip.Model + " programs and verifies the highest-address page through the production executor");
                NorEraseOperation erase = added.EraseOperations.Single();
                Check(await NorProgrammer.EraseAsync(added, added.CapacityBytes - erase.SizeBytes, erase.SizeBytes,
                    erase, target, target) == erase.SizeBytes &&
                    (await target.ReadAsync(checked((uint)address), bytes.Length, default)).All(value => value == 0xFF),
                    chip.Model + " erases and blank-verifies its final D8 block");
            }
            Console.WriteLine("PASS: NOR write/erase profile gate, 3/4-byte boundaries, WEL/BUSY, page splitting, zero-to-one refusal and readback verification");
        }
        finally { Directory.Delete(directory, true); }
    }

    private static async Task CheckProgrammerInterfaceAdapterAsync(NorProgramProfile profile)
    {
        var sim = new NorSimulation(profile);
        using var image = new MemoryStream([0x55], writable: false);
        await NorProgrammer.ProgramAsync(profile, 0x80, image, 0, 1, sim, sim);
        Check(sim.TransferKinds.Contains(SpiTransferKind.Write) && sim.TransferKinds.Contains(SpiTransferKind.FullDuplex) &&
            !sim.TransferKinds.Contains(SpiTransferKind.CommandRead) && sim.StatusFrames.All(frame => frame.SequenceEqual(new byte[] { 0x05, 0xFF })) && sim.LastSettings is
            { Mode: 0, Clock: 6, LsbFirst: false, ChipSelect: 0, ReadOutputDefault: 0xFF } &&
            sim.ReadBytes(0x80, 1)[0] == 0x55,
            "the SPI debugger adapter reads status with a full-duplex 05 FF frame and keeps the configured safe clock");

        var erase = new NorSimulation(profile);
        NorEraseOperation eraseOperation = profile.EraseOperations.Single(operation => operation.SizeBytes == 4096);
        await NorProgrammer.EraseAsync(profile, 0x1000, eraseOperation.SizeBytes, eraseOperation, erase, erase);
        Check(string.Join(",", erase.StatusFrames.Select(Convert.ToHexString)) == "05FF,05FF,05FF" &&
            string.Join(",", erase.TransferCommands.Select(Convert.ToHexString)) == "06,20001000" &&
            erase.EraseCommands.Count == 1,
            "one exact 4 KiB erase uses only its three status polls, one WREN and one erase command");

        string lowClockPath = Path.Combine(Path.GetTempPath(), "nor-program-low-clock-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            ChipCatalog belowMinimum = LoadCatalog(lowClockPath,
                root => root["chips"]![FindNor(root)]!["clockHz"] = 1000);
            Expect<NotSupportedException>(() => NorProgramProfile.FromCatalog(belowMinimum,
                belowMinimum.Chips.Single(chip => chip.Model == "W25Q64JVSSIQ")));
        }
        finally { if (File.Exists(lowClockPath)) File.Delete(lowClockPath); }
    }

    private static async Task CheckPageWritesAsync(NorProgramProfile profile)
    {
        var sim = new NorSimulation(profile);
        byte[] data = [0xF0, 0xE0, 0xC0, 0x80, 0x00];
        using var image = new MemoryStream([0xAA, 0xBB, .. data], writable: false);
        long written = await NorProgrammer.ProgramAsync(profile, 0xFE, image, 2, data.Length, sim.TransactAsync, sim.ReadAsync);
        Check(written == data.Length && sim.ReadBytes(0xFE, data.Length).SequenceEqual(data), "program succeeds and matches readback");
        Check(sim.ProgramCommands.Count == 2 && Address(sim, sim.ProgramCommands[0]) == 0xFE &&
            PayloadLength(profile, sim.ProgramCommands[0]) == 2 && Address(sim, sim.ProgramCommands[1]) == 0x100 &&
            PayloadLength(profile, sim.ProgramCommands[1]) == 3,
            "page program commands split at the absolute 256-byte page boundary");
        Check(sim.WriteEnableCount == 2 && sim.StatusReads >= 6, "each page checks WEL and polls BUSY to ready");

        var blank = new NorSimulation(profile);
        using var erasedImage = new MemoryStream([0xFF, 0xFF], writable: false);
        Check(await NorProgrammer.ProgramAsync(profile, 0x300, erasedImage, 0, 2, blank.TransactAsync, blank.ReadAsync) == 2 &&
            blank.ProgramCommands.Count == 0 && blank.WriteEnableCount == 0,
            "all-FF bytes on an already erased target do not issue unnecessary page programs");
    }

    private static async Task CheckManualW25Q32Async(ChipCatalog catalog)
    {
        ChipEntry entry = catalog.Chips.Single(chip => chip.Model == "W25Q32BV");
        NorProgramProfile profile = NorProgramProfile.FromCatalog(catalog, entry);
        Check(entry.ManualIdSelection && profile.CapacityBytes == 4L << 20 && profile.PageBytes == 256 &&
            profile.ClockIndex == 1 && profile.ActualClockHz == 30000000,
            "manually selected W25Q32BV gets its exact reviewed 4MiB NOR profile");
        var sim = new NorSimulation(profile, sparse: true);
        using var image = new MemoryStream([0x5A], writable: false);
        await NorProgrammer.ProgramAsync(profile, 0x100, image, 0, 1, sim.TransactAsync, sim.ReadAsync);
        NorEraseOperation sector = profile.EraseOperations.Single(operation => operation.SizeBytes == 4096);
        await NorProgrammer.EraseAsync(profile, 0, sector.SizeBytes, sector, sim.TransactAsync, sim.ReadAsync);
        Check(sim.ProgramCommands.Count == 1 && sim.EraseCommands.Single()[0] == 0x20 && sim.ReadBytes(0, 1)[0] == 0xFF,
            "W25Q32BV fake program/readback and exact sector erase use the reviewed commands");
    }

    private static async Task CheckZeroToOneAndBoundsAsync(NorProgramProfile profile)
    {
        var sim = new NorSimulation(profile);
        sim.Seed(0x200, [0x00]);
        using var image = new MemoryStream([0xFF], writable: false);
        await ExpectAsync<InvalidOperationException>(() => NorProgrammer.ProgramAsync(profile, 0x200, image, 0, 1,
            sim.TransactAsync, sim.ReadAsync));
        Check(sim.TransferCommands.Count == 0, "a 0-to-1 request is rejected before the first modifying transaction");

        using var outOfRangeImage = new MemoryStream([0x00, 0x00], writable: false);
        await ExpectAsync<ArgumentOutOfRangeException>(() => NorProgrammer.ProgramAsync(profile,
            profile.CapacityBytes - 1, outOfRangeImage, 0, 2, sim.TransactAsync, sim.ReadAsync));
        Check(sim.TransferCommands.Count == 0, "capacity overflow is rejected before SPI access");
    }

    private static async Task CheckWriteEnableAndBusyAsync(NorProgramProfile profile)
    {
        var rejected = new NorSimulation(profile) { RejectWriteEnable = true };
        using var image = new MemoryStream([0x7F], writable: false);
        NorProgrammingException noWel = await ExpectAsync<NorProgrammingException>(() => NorProgrammer.ProgramAsync(
            profile, 0x400, image, 0, 1, rejected.TransactAsync, rejected.ReadAsync));
        Check(!noWel.TargetMayHaveChanged && rejected.ProgramCommands.Count == 0,
            "program stops without modification when WEL is not set");

        var busy = new NorSimulation(profile) { BusyReadsAfterModify = 2 };
        using var busyImage = new MemoryStream([0x3F], writable: false);
        await NorProgrammer.ProgramAsync(profile, 0x500, busyImage, 0, 1, busy.TransactAsync, busy.ReadAsync);
        Check(busy.StatusReads >= 5, "BUSY status is polled until the simulated device is ready");

        var pending = new NorSimulation(profile, busyReads: 2);
        pending.Seed(0x580, [0x00]);
        using var allFfImage = new MemoryStream([0xFF], writable: false);
        await ExpectAsync<InvalidOperationException>(() => NorProgrammer.ProgramAsync(profile, 0x580,
            allFfImage, 0, 1, pending.TransactAsync, pending.ReadAsync));
        Check(pending.StatusReads >= 3 && pending.TransferCommands.Count == 0,
            "an all-FF request waits for existing BUSY before reading and rejects a non-erased target");

        var timeoutProfile = LoadProfileWith(path => path["chips"]![FindNor(path)]!["timeoutsMs"]!["program"] = 2);
        var stuck = new NorSimulation(timeoutProfile) { StuckBusyAfterModify = true };
        using var timeoutImage = new MemoryStream([0x1F], writable: false);
        NorProgrammingException timeout = await ExpectAsync<NorProgrammingException>(() => NorProgrammer.ProgramAsync(
            timeoutProfile, 0x600, timeoutImage, 0, 1, stuck.TransactAsync, stuck.ReadAsync));
        Check(timeout.InnerException is TimeoutException && timeout.TargetMayHaveChanged && stuck.ProgramCommands.Count == 1,
            "permanent BUSY times out without blindly retrying a potentially completed write");
        await ExpectAsync<TimeoutException>(() => NorProgrammer.ProgramAsync(timeoutProfile, 0x600,
            allFfImage, 0, 1, stuck.TransactAsync, stuck.ReadAsync));
        Check(stuck.ProgramCommands.Count == 1, "an all-FF request cannot succeed while existing BUSY never clears");

        NorProgramProfile LoadProfileWith(Action<JsonObject> mutate)
        {
            string path = Path.Combine(Path.GetTempPath(), "nor-program-timeout-" + Guid.NewGuid().ToString("N") + ".json");
            try
            {
                JsonObject root = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "chips.json")))!.AsObject();
                int nor = FindNor(root);
                mutate(root);
                File.WriteAllText(path, root.ToJsonString());
                ChipCatalog catalog = ChipCatalog.Load(path);
                return NorProgramProfile.FromCatalog(catalog, catalog.Chips.Single(chip => chip.Model == "W25Q64JVSSIQ"));
            }
            finally { if (File.Exists(path)) File.Delete(path); }
        }
    }

    private static async Task CheckReadbackFailureAsync(NorProgramProfile profile)
    {
        var sim = new NorSimulation(profile) { DropNextProgram = true };
        using var image = new MemoryStream([0x01], writable: false);
        NorProgrammingException error = await ExpectAsync<NorProgrammingException>(() => NorProgrammer.ProgramAsync(
            profile, 0x700, image, 0, 1, sim.TransactAsync, sim.ReadAsync));
        Check(error.TargetMayHaveChanged && error.InnerException is IOException && sim.ProgramCommands.Count == 1,
            "readback mismatch reports possible target change and does not retry");
    }

    private static async Task CheckEraseAsync(NorProgramProfile profile)
    {
        NorEraseOperation erase = profile.EraseOperations.Single(operation => operation.SizeBytes == 4096);
        var sim = new NorSimulation(profile);
        sim.Seed(0, [0x00]);
        sim.Seed(4099, [0x00]);
        sim.Seed(8192, [0x00]);
        Check(await NorProgrammer.EraseAsync(profile, 4096, 4096, erase, sim.TransactAsync, sim.ReadAsync) == 4096,
            "aligned erase range succeeds and verifies the complete block");
        Check(sim.ReadBytes(0, 1)[0] == 0 && sim.ReadBytes(4099, 1)[0] == 0xFF && sim.ReadBytes(8192, 1)[0] == 0,
            "erase changes only the exact requested block");
        Check(sim.EraseCommands.Count == 1 && sim.EraseCommands[0].SequenceEqual(new byte[] { 0x20, 0, 0x10, 0 }),
            "erase uses the profile opcode and big-endian 3-byte address");

        var boundary = new NorSimulation(profile);
        long lastSector = profile.CapacityBytes - erase.SizeBytes;
        boundary.Seed(checked((uint)lastSector), [0x00]);
        await NorProgrammer.EraseAsync(profile, lastSector, erase.SizeBytes, erase, boundary.TransactAsync, boundary.ReadAsync);
        Check(boundary.ReadBytes(checked((uint)lastSector), 1)[0] == 0xFF,
            "the final complete erase unit remains within capacity without address overflow");

        var misaligned = new NorSimulation(profile);
        await ExpectAsync<ArgumentOutOfRangeException>(() => NorProgrammer.EraseAsync(profile, 1, erase.SizeBytes,
            erase, misaligned.TransactAsync, misaligned.ReadAsync));
        Check(misaligned.TransferCommands.Count == 0, "misaligned erase is rejected before SPI access");
    }

    private static async Task CheckFourByteBoundaryAsync(string path)
    {
        ChipCatalog catalog = LoadCatalog(path, root =>
        {
            root["chips"]!.AsArray().Remove(root["chips"]!.AsArray().Single(chip =>
                chip!["model"]!.GetValue<string>() == "GD25Q80C"));
            string name = root["chips"]![FindNor(root)]!["profile"]!.GetValue<string>();
            JsonNode parameters = root["protocolProfiles"]![name]!["parameters"]!;
            parameters["addressStrategy"] = "4-byte-opcodes";
            parameters["readOpcode"] = "13";
            parameters["programOpcode"] = "12";
            string[] eraseOpcodes = ["21", "5C", "DC"];
            foreach (JsonNode? chip in root["chips"]!.AsArray().Where(item =>
                item!["bus"]!.GetValue<string>() == "SPI_NOR" && item["profile"] is not null))
            {
                if (chip!["norStatusEditor"] is not null)
                {
                    chip.AsObject().Remove("norStatus");
                    chip.AsObject().Remove("norStatusEditor");
                    chip.AsObject().Remove("statusRegisters");
                }
                JsonNode geometry = chip!["geometry"]!;
                geometry["capacityBytes"] = 32L << 20;
                foreach (JsonNode erase in geometry["eraseTypes"]!.AsArray().Select(item => item!))
                    erase["opcode"] = erase["sizeBytes"]!.GetValue<long>() switch
                    { 4096 => "21", 32768 => "5C", 65536 => "DC", _ => throw new InvalidDataException("Unexpected NOR erase size.") };
            }
        });
        NorProgramProfile profile = NorProgramProfile.FromCatalog(catalog, catalog.Chips.Single(chip => chip.Model == "W25Q64JVSSIQ"));
        Check(profile.ReadCommand == NorReadCommand.Read13 && profile.CapacityBytes == 32L << 20,
            "dedicated four-byte profile grants addresses above 16 MiB");
        var sim = new NorSimulation(profile, sparse: true);
        using var image = new MemoryStream([0xA5], writable: false);
        await NorProgrammer.ProgramAsync(profile, 0x01000000, image, 0, 1, sim.TransactAsync, sim.ReadAsync);
        Check(sim.ProgramCommands.Single().SequenceEqual(new byte[] { 0x12, 0x01, 0, 0, 0, 0xA5 }) &&
            sim.ReadBytes(0x01000000, 1)[0] == 0xA5,
            "four-byte page program preserves the address at the 16 MiB boundary");
    }

    private static ChipCatalog LoadCatalog(string path, Action<JsonObject>? mutate = null)
    {
        JsonObject root = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "chips.json")))!.AsObject();
        mutate?.Invoke(root);
        File.WriteAllText(path, root.ToJsonString());
        return ChipCatalog.Load(path);
    }

    private static int FindNor(JsonObject root)
    {
        JsonArray chips = root["chips"]!.AsArray();
        for (int i = 0; i < chips.Count; i++)
            if (chips[i]!["bus"]!.GetValue<string>() == "SPI_NOR") return i;
        throw new InvalidOperationException("No SPI NOR record in catalog.");
    }

    private static int FindNor(JsonNode root) => FindNor(root.AsObject());

    private static int AddressBytes(NorProgramProfile profile) => profile.AddressStrategy == NorAddressStrategy.ThreeByte ? 3 : 4;
    private static uint Address(NorSimulation sim, byte[] command)
    {
        int bytes = AddressBytes(sim.Profile);
        uint address = 0;
        for (int i = 0; i < bytes; i++) address = (address << 8) | command[1 + i];
        return address;
    }
    private static int PayloadLength(NorProgramProfile profile, byte[] command) => command.Length - AddressBytes(profile) - 1;

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("NOR program self-test failed: " + message);
    }

    private static void Expect<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    private static async Task<T> ExpectAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action().ConfigureAwait(false); }
        catch (T error) { return error; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    private sealed class NorSimulation : IProgrammerSpiDebugger, IProgrammerNorMemoryReader
    {
        private readonly byte[]? dense;
        private readonly Dictionary<uint, byte> sparse = [];
        private bool wel;
        private int busyReads;
        private bool busyStuck;

        public NorSimulation(NorProgramProfile profile, bool sparse = false, int busyReads = 0)
        {
            Profile = profile;
            this.busyReads = busyReads;
            if (!sparse) dense = Enumerable.Repeat((byte)0xFF, checked((int)profile.CapacityBytes)).ToArray();
        }

        public NorProgramProfile Profile { get; }
        public bool CanDebugSpi => true;
        public bool CanReadNorMemory => true;
        public SpiTransferKind? LastTransferKind { get; private set; }
        public SpiDebugSettings? LastSettings { get; private set; }
        public int BusyReadsAfterModify { get; set; }
        public bool StuckBusyAfterModify { get; set; }
        public bool RejectWriteEnable { get; set; }
        public bool DropNextProgram { get; set; }
        public int StatusReads { get; private set; }
        public int WriteEnableCount { get; private set; }
        public List<byte[]> TransferCommands { get; } = [];
        public List<SpiTransferKind> TransferKinds { get; } = [];
        public List<byte[]> StatusFrames { get; } = [];
        public List<byte[]> ProgramCommands { get; } = [];
        public List<byte[]> EraseCommands { get; } = [];

        public Task<byte[]> ReadAsync(uint address, int length, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            _ = NorReadPlan.BuildPrefix(Profile.ReadCommand, address, length);
            if (busyStuck || busyReads > 0)
                return Task.FromResult(Enumerable.Repeat((byte)0xFF, length).ToArray());
            var result = new byte[length];
            for (int i = 0; i < length; i++) result[i] = Get(checked(address + (uint)i));
            return Task.FromResult(result);
        }

        public Task<byte[]> ReadNorMemoryAsync(NorReadCommand command, uint address, int length, CancellationToken token = default, byte clock = 7)
        {
            Check(clock == Profile.ClockIndex, "program/erase readback retains the profile clock");
            Check(command == Profile.ReadCommand, "the adapter uses the selected NOR address strategy for readback");
            return ReadAsync(address, length, token);
        }

        public async Task<byte[]> ExecuteSpiTransferAsync(SpiTransferKind kind, byte[] output, int inputLength,
            SpiDebugSettings? settings = null, CancellationToken token = default)
        {
            LastTransferKind = kind;
            TransferKinds.Add(kind);
            LastSettings = settings;
            Check(kind == (inputLength == 0 ? SpiTransferKind.Write : SpiTransferKind.FullDuplex),
                "write-enable commands use write and status reads use full duplex");
            if (inputLength == 0) return await TransactAsync(output, 0, token);
            Check(inputLength == output.Length && output.Length == 2 && output[0] == Profile.ReadStatusOpcode && output[1] == 0xFF,
                "RDSR sends 05 FF to clock one status byte");
            StatusFrames.Add(output.ToArray());
            byte[] status = await TransactAsync([output[0]], 1, token);
            return [0xFF, status[0]];
        }

        public Task<byte[]> TransactAsync(byte[] output, int inputLength, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (inputLength != 0)
            {
                Check(output.SequenceEqual([Profile.ReadStatusOpcode]) && inputLength == 1,
                    "status read is one command-read transaction");
                StatusReads++;
                byte status = 0;
                if (busyStuck || busyReads > 0)
                {
                    status |= Profile.BusyMask;
                    if (!busyStuck) busyReads--;
                }
                if (wel) status |= Profile.WelMask;
                return Task.FromResult(new[] { status });
            }

            TransferCommands.Add(output.ToArray());
            if (output.SequenceEqual([Profile.WriteEnableOpcode]))
            {
                WriteEnableCount++;
                if (!RejectWriteEnable) wel = true;
                return Task.FromResult(Array.Empty<byte>());
            }
            if (output[0] == Profile.ProgramOpcode)
            {
                Check(wel, "page program requires WEL");
                ProgramCommands.Add(output.ToArray());
                int addressBytes = AddressBytes(Profile);
                uint address = Address(this, output);
                if (!DropNextProgram)
                    for (int i = 1 + addressBytes; i < output.Length; i++) Set(checked(address + (uint)(i - 1 - addressBytes)),
                        (byte)(Get(checked(address + (uint)(i - 1 - addressBytes))) & output[i]));
                DropNextProgram = false;
                wel = false;
                AfterModify();
                return Task.FromResult(Array.Empty<byte>());
            }
            if (Profile.EraseOperations.Any(erase => erase.Opcode == output[0]))
            {
                Check(wel, "erase requires WEL");
                NorEraseOperation erase = Profile.EraseOperations.Single(item => item.Opcode == output[0]);
                uint address = Address(this, output);
                EraseCommands.Add(output.ToArray());
                for (uint i = 0; i < erase.SizeBytes; i++) Set(checked(address + i), 0xFF);
                wel = false;
                AfterModify();
                return Task.FromResult(Array.Empty<byte>());
            }
            throw new InvalidOperationException($"Unexpected SPI command 0x{output[0]:X2}.");
        }

        public void Seed(uint address, byte[] data)
        {
            for (int i = 0; i < data.Length; i++) Set(checked(address + (uint)i), data[i]);
        }

        public byte[] ReadBytes(uint address, int length)
            => Enumerable.Range(0, length).Select(i => Get(checked(address + (uint)i))).ToArray();

        private byte Get(uint address) => dense is null ? sparse.GetValueOrDefault(address, (byte)0xFF) : dense[address];
        private void Set(uint address, byte value)
        {
            if (dense is null) sparse[address] = value;
            else dense[address] = value;
        }
        private void AfterModify()
        {
            busyReads = BusyReadsAfterModify;
            busyStuck = StuckBusyAfterModify;
        }
    }
}
