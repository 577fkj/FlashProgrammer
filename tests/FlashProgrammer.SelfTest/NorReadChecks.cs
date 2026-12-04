using System.Reflection;
using System.Text.Json;
using FlashProgrammer.Core.Programmers;

namespace FlashProgrammer.SelfTest;

internal static class NorReadChecks
{
    private const string Hash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    public static async Task RunAsync()
    {
        CheckBounds();
        await CheckRangeChecksAsync();
        string directory = Path.Combine(Path.GetTempPath(), "nor-read-check-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            await CheckMultiChunkAsync(directory);
            await CheckLastBytesAsync(directory);
            await CheckWrongLengthsAsync(directory);
            await CheckFailureAsync(directory);
            await CheckCancellationAsync(directory);
            await CheckConflictsAsync(directory);
            await CheckPromotionRaceAsync(directory);
            await CheckOwnedPromotionAsync(directory);
            await CheckCleanupErrorsAsync(directory);
            await CheckEvidenceFailureAsync(directory);
            await CheckPostPromotionEvidenceFailureAsync(directory);
            Console.WriteLine("PASS: NOR bounds, durable checkpoints, retained evidence/fallback, cancellation, conflicts, protected handle promotion and Unicode/long paths");
        }
        finally { Directory.Delete(directory, true); }
    }

    private static async Task CheckRangeChecksAsync()
    {
        const long start = 0x1000001;
        const int length = NorReadPlan.ChunkBytes + 9;
        const int expectedOffset = 7;
        var plan = Plan(1L << 32, start, length, NorReadCommand.Read13);
        byte[] bytes = new byte[length + expectedOffset + 3];
        AddressBytes(checked((uint)start), length).CopyTo(bytes, expectedOffset);
        using (var expected = new MemoryStream(bytes, writable: false))
        {
            var calls = new List<(uint Address, int Length)>();
            NorRangeCheckResult match = await NorRangeCheck.VerifyAsync(plan, expected, expectedOffset,
                (address, count, _) =>
                {
                    calls.Add((address, count));
                    Check(NorReadPlan.BuildPrefix(NorReadCommand.Read13, address, count)[0] == 0x13,
                        "verification retains dedicated 13 read command");
                    return Task.FromResult(AddressBytes(address, count));
                });
            Check(match.IsComplete && match.RequestedBytes == length && match.BytesChecked == length && match.DifferenceCount == 0,
                "matching image verifies completely at a nonzero reference offset");
            Check(calls.SequenceEqual(new[] { ((uint)start, NorReadPlan.ChunkBytes), ((uint)(start + NorReadPlan.ChunkBytes), 9) }),
                "verification uses bounded absolute-address chunks above 16 MiB");
        }

        int[] mismatchOffsets = [0, 5, NorReadPlan.ChunkBytes, length - 1];
        foreach (int offset in mismatchOffsets) bytes[expectedOffset + offset] ^= 0xFF;
        using (var expected = new MemoryStream(bytes, writable: false))
        {
            NorRangeCheckResult mismatch = await NorRangeCheck.VerifyAsync(plan, expected, expectedOffset,
                (address, count, _) => Task.FromResult(AddressBytes(address, count)));
            byte actualFirst = AddressBytes(checked((uint)start), 1)[0];
            Check(mismatch.IsComplete && mismatch.DifferenceCount == mismatchOffsets.Length &&
                mismatch.FirstDifferenceAddress == start && mismatch.Expected == (byte)(actualFirst ^ 0xFF) && mismatch.Actual == actualFirst,
                "verification counts first, interior, chunk-boundary and last-byte differences");
        }

        var blankPlan = Plan(1L << 32, start, NorReadPlan.ChunkBytes + 5, NorReadCommand.Read13);
        NorRangeCheckResult blank = await NorRangeCheck.CheckErasedAsync(blankPlan, (address, count, _) =>
        {
            byte[] data = Enumerable.Repeat((byte)0xFF, count).ToArray();
            if (address == start) data[2] = 0x00;
            else data[0] = 0x7F;
            return Task.FromResult(data);
        });
        Check(blank.IsComplete && blank.DifferenceCount == 2 && blank.FirstDifferenceAddress == start + 2 &&
            blank.Expected == 0xFF && blank.Actual == 0x00, "full blank scan counts non-FF bytes across chunks");

        int stopCalls = 0;
        NorRangeCheckResult stopped = await NorRangeCheck.CheckErasedAsync(
            Plan(1L << 24, 0x1000, NorReadPlan.ChunkBytes * 2L, NorReadCommand.Read03),
            (address, count, _) =>
            {
                stopCalls++;
                byte[] data = Enumerable.Repeat((byte)0xFF, count).ToArray();
                data[3] = 0x00;
                return Task.FromResult(data);
            }, stopAtFirstDifference: true);
        Check(!stopped.IsComplete && stopped.RequestedBytes == NorReadPlan.ChunkBytes * 2L &&
            stopped.BytesChecked == 4 && stopped.DifferenceCount == 1 && stopped.FirstDifferenceAddress == 0x1003 && stopCalls == 1,
            "first-difference blank option reports scanned prefix and does not read later chunks");

        NorRangeCheckResult capped = await NorRangeCheck.CheckErasedAsync(Plan(1024, 0, 300, NorReadCommand.Read03),
            (_, count, _) => Task.FromResult(new byte[count]));
        Check(capped.IsComplete && capped.DifferenceCount == 300 && capped.Details.Count == NorRangeCheckResult.DetailLimit &&
            capped.OmittedDifferenceCount == 44 && capped.Details[0] == new NorRangeCheckDifference(0, 0xFF, 0) &&
            capped.Details[^1].Address == NorRangeCheckResult.DetailLimit - 1,
            "full scans retain a bounded immutable detail prefix and exact omitted count");
        string cappedReport = NorRangeCheckReport.Format(Plan(1024, 0, 300, NorReadCommand.Read03), capped, 9, Hash);
        Check(cappedReport.Contains("0x0", StringComparison.Ordinal) && cappedReport.Contains("Differences observed: 300", StringComparison.Ordinal) &&
            cappedReport.Contains("Omitted 44", StringComparison.Ordinal) && cappedReport.Contains(Hash, StringComparison.Ordinal),
            "bounded range report includes range, exact count, cap omission and reference metadata");

        var verifyFailure = new IOException("second reference comparison read failed");
        using (var expectedFailure = new MemoryStream(new byte[NorReadPlan.ChunkBytes + 3], writable: false))
        {
            int calls = 0;
            NorRangeCheckException failure = await ExpectAsync<NorRangeCheckException>(() => NorRangeCheck.VerifyAsync(
                Plan(1L << 24, 0, NorReadPlan.ChunkBytes + 3, NorReadCommand.Read03), expectedFailure, 0,
                (_, count, _) => ++calls == 1 ? Task.FromResult(new byte[count]) : throw verifyFailure));
            Check(ReferenceEquals(failure.InnerException, verifyFailure) && calls == 2 &&
                failure.PartialResult.BytesChecked == NorReadPlan.ChunkBytes &&
                !failure.PartialResult.IsComplete && failure.Message.Contains("0x0000FFFF", StringComparison.Ordinal),
                "verification failure reports the last complete comparison prefix and original error");
        }
        var erasedFailure = new IOException("second blank comparison read failed");
        {
            int calls = 0;
            NorRangeCheckException failure = await ExpectAsync<NorRangeCheckException>(() => NorRangeCheck.CheckErasedAsync(
                Plan(1L << 24, 0, NorReadPlan.ChunkBytes + 3, NorReadCommand.Read03),
                (_, count, _) => ++calls == 1 ? Task.FromResult(Enumerable.Repeat((byte)0xFF, count).ToArray()) : throw erasedFailure));
            Check(ReferenceEquals(failure.InnerException, erasedFailure) && calls == 2 &&
                failure.PartialResult.BytesChecked == NorReadPlan.ChunkBytes &&
                failure.Message.Contains("0x0000FFFF", StringComparison.Ordinal),
                "blank-scan failure reports the last complete comparison prefix and original error");
        }

        int referenceCalls = 0;
        using (var shortReference = new ShortReferenceStream(3, 4))
        {
            NorRangeCheckException failure = await ExpectAsync<NorRangeCheckException>(() => NorRangeCheck.VerifyAsync(
                Plan(32, 0, 4, NorReadCommand.Read03), shortReference, 0,
                (_, _, _) => { referenceCalls++; return Task.FromResult(new byte[4]); }));
            Check(failure.InnerException is EndOfStreamException && referenceCalls == 0 &&
                failure.PartialResult.BytesChecked == 0, "short reference fails before hardware access");
        }
        using (var failingReference = new FailingReferenceStream(4))
        {
            NorRangeCheckException failure = await ExpectAsync<NorRangeCheckException>(() => NorRangeCheck.VerifyAsync(
                Plan(32, 0, 4, NorReadCommand.Read03), failingReference, 0,
                (_, _, _) => { referenceCalls++; return Task.FromResult(new byte[4]); }));
            Check(failure.InnerException is IOException && referenceCalls == 0 && failure.PartialResult.BytesChecked == 0,
                "reference read failure is wrapped before hardware access");
        }
        Expect<ArgumentNullException>(() => NorRangeCheck.VerifyAsync(Plan(32, 0, 1, NorReadCommand.Read03), null!, 0,
            (_, _, _) => Task.FromResult(new byte[1])));
        using (var unreadable = new UnreadableReferenceStream(new byte[1]))
            Expect<ArgumentException>(() => NorRangeCheck.VerifyAsync(Plan(32, 0, 1, NorReadCommand.Read03), unreadable, 0,
                (_, _, _) => Task.FromResult(new byte[1])));
        using (var unseekable = new UnseekableReferenceStream(new byte[1]))
            Expect<ArgumentException>(() => NorRangeCheck.VerifyAsync(Plan(32, 0, 1, NorReadCommand.Read03), unseekable, 0,
                (_, _, _) => Task.FromResult(new byte[1])));

        using (var canceledReference = new CancellationTokenSource())
        using (var reference = new CancelDuringReadStream(canceledReference, new byte[4]))
        {
            int hardwareCalls = 0;
            await ExpectAsync<OperationCanceledException>(() => NorRangeCheck.VerifyAsync(
                Plan(32, 0, 4, NorReadCommand.Read03), reference, 0,
                (_, _, _) => { hardwareCalls++; return Task.FromResult(new byte[4]); }, token: canceledReference.Token));
            Check(hardwareCalls == 0, "reference-phase cancellation never reaches hardware");
        }

        foreach (long offset in new long[] { -1, bytes.LongLength })
            Expect<ArgumentOutOfRangeException>(() => NorRangeCheck.VerifyAsync(plan,
                new MemoryStream(bytes, writable: false), offset, (_, _, _) => Task.FromResult(Array.Empty<byte>())));
        Expect<ArgumentOutOfRangeException>(() => NorRangeCheck.VerifyAsync(plan,
            new MemoryStream(new byte[4], writable: false), 0, (_, _, _) => Task.FromResult(Array.Empty<byte>())));
        Expect<ArgumentException>(() => NorRangeCheck.VerifyAsync(plan, Stream.Null, 0,
            (_, _, _) => Task.FromResult(Array.Empty<byte>())));

        foreach (int returnedLength in new[] { 0, 3, 5 })
        {
            using var reference = new MemoryStream(new byte[4], writable: false);
            NorRangeCheckException failure = await ExpectAsync<NorRangeCheckException>(() => NorRangeCheck.VerifyAsync(
                Plan(32, 4, 4, NorReadCommand.Read03), reference, 0,
                (_, _, _) => Task.FromResult(new byte[returnedLength])));
            Check(failure.InnerException is InvalidDataException && failure.PartialResult.BytesChecked == 0,
                "invalid hardware length preserves a zero-byte partial result");
        }
        using (var reference = new MemoryStream(new byte[4], writable: false))
        {
            NorRangeCheckException failure = await ExpectAsync<NorRangeCheckException>(() => NorRangeCheck.VerifyAsync(
                Plan(32, 4, 4, NorReadCommand.Read03), reference, 0,
                (_, _, _) => Task.FromResult<byte[]>(null!)));
            Check(failure.InnerException is InvalidDataException && failure.PartialResult.BytesChecked == 0,
                "null hardware data preserves the original failure");
        }

        using (var canceledBeforeRead = new CancellationTokenSource())
        using (var reference = new MemoryStream(new byte[4], writable: false))
        {
            canceledBeforeRead.Cancel();
            int callsBefore = 0;
            await ExpectAsync<OperationCanceledException>(() => NorRangeCheck.VerifyAsync(
                Plan(32, 4, 4, NorReadCommand.Read03), reference, 0,
                (_, _, _) => { callsBefore++; return Task.FromResult(new byte[4]); }, token: canceledBeforeRead.Token));
            Check(callsBefore == 0, "pre-canceled verification never accesses the reader");
        }

        using (var canceledDuringRead = new CancellationTokenSource())
        using (var reference = new MemoryStream(new byte[4], writable: false))
        {
            int callsDuring = 0;
            await ExpectAsync<OperationCanceledException>(() => NorRangeCheck.VerifyAsync(
                Plan(32, 4, 4, NorReadCommand.Read03), reference, 0,
                (_, _, _) => { callsDuring++; canceledDuringRead.Cancel(); return Task.FromResult(new byte[4]); },
                token: canceledDuringRead.Token));
            Check(callsDuring == 1, "cancellation during the hardware callback cannot produce a result");
        }

        using (var canceledAtCompletion = new CancellationTokenSource())
        using (var reference = new MemoryStream(new byte[4], writable: false))
            await ExpectAsync<OperationCanceledException>(() => NorRangeCheck.VerifyAsync(
                Plan(32, 4, 4, NorReadCommand.Read03), reference, 0,
                (_, _, _) => Task.FromResult(new byte[4]), new CallbackProgress(_ => canceledAtCompletion.Cancel()),
                canceledAtCompletion.Token));

        Console.WriteLine("PASS: NOR verification/blank scans, exact differences, stop-first progress, 13 addresses, bounds and cancellation");
    }

    private static byte[] AddressBytes(uint address, int count)
        => Enumerable.Range(0, count).Select(index => (byte)(address + (uint)index)).ToArray();

    private static void CheckBounds()
    {
        Check(NorReadPlan.ChunkBytes == 65536, "64 KiB independent transactions");
        foreach (var (requested, index, actual) in new[]
        {
            (468750, 7, 468750), (1000000, 6, 937500), (15000000, 2, 15000000), (30000000, 1, 30000000)
        })
        {
            var clockPlan = new NorReadPlan("test-chip", Hash, 16, 0, 1, NorReadCommand.Read03, requested);
            Check(clockPlan.ClockIndex == index && clockPlan.ActualClockHz == actual, "NOR reads use the highest clock not exceeding the configured limit");
        }
        foreach (int invalid in new[] { 0, -1, 468749 })
            Expect<NotSupportedException>(() => new NorReadPlan("test-chip", Hash, 16, 0, 1, NorReadCommand.Read03, invalid));
        Check(NorReadPlan.BuildPrefix(NorReadCommand.Read03, 0x123456, 1).SequenceEqual(new byte[] { 0x03, 0x12, 0x34, 0x56 }),
            "03 prefix byte order");
        Check(NorReadPlan.BuildPrefix(NorReadCommand.Read13, 0x89abcdef, 1).SequenceEqual(new byte[] { 0x13, 0x89, 0xab, 0xcd, 0xef }),
            "13 prefix byte order");
        Check(NorReadPlan.BuildPrefix(NorReadCommand.Read03, 0xffffff, 1).SequenceEqual(new byte[] { 3, 255, 255, 255 }),
            "03 last byte prefix");
        Check(NorReadPlan.BuildPrefix(NorReadCommand.Read13, uint.MaxValue, 1).SequenceEqual(new byte[] { 0x13, 255, 255, 255, 255 }),
            "13 last byte prefix");
        Check(NorReadPlan.AddressLimit(NorReadCommand.Read03) == 1L << 24, "16 MiB limit");
        Check(NorReadPlan.AddressLimit(NorReadCommand.Read13) == 1L << 32, "4 GiB limit");
        foreach (NorReadCommand command in new[] { NorReadCommand.Read03, NorReadCommand.Read13 })
        {
            long limit = NorReadPlan.AddressLimit(command);
            _ = Plan(limit, limit - 1, 1, command);
            Expect<ArgumentOutOfRangeException>(() => Plan(limit, limit - 1, 2, command));
            Expect<ArgumentOutOfRangeException>(() => Plan(limit + 1, 0, 1, command));
            Expect<ArgumentOutOfRangeException>(() => Plan(limit, limit, 1, command));
            Expect<ArgumentOutOfRangeException>(() => Plan(limit, limit - 1, long.MaxValue, command));
            Expect<ArgumentOutOfRangeException>(() => Plan(long.MaxValue, 0, 1, command));
            Expect<ArgumentOutOfRangeException>(() => Plan(limit, long.MaxValue, 1, command));
            Expect<ArgumentOutOfRangeException>(() => NorReadPlan.BuildPrefix(command, checked((uint)(limit - 1)), 2));
        }
        Expect<ArgumentOutOfRangeException>(() => Plan(16, 0, 0, NorReadCommand.Read03));
        Expect<ArgumentOutOfRangeException>(() => Plan(0, 0, 1, NorReadCommand.Read03));
        Expect<ArgumentOutOfRangeException>(() => Plan(16, -1, 1, NorReadCommand.Read03));
        Expect<ArgumentOutOfRangeException>(() => Plan(16, 0, 17, NorReadCommand.Read03));
        Expect<ArgumentOutOfRangeException>(() => Plan(16, 0, 1, (NorReadCommand)0x99));
        Expect<ArgumentOutOfRangeException>(() => NorReadPlan.AddressLimit((NorReadCommand)0x99));
        Expect<ArgumentOutOfRangeException>(() => NorReadPlan.BuildPrefix((NorReadCommand)0x99, 0, 1));
        foreach (int count in new[] { 0, -1, int.MinValue, NorReadPlan.ChunkBytes + 1, int.MaxValue })
            Expect<ArgumentOutOfRangeException>(() => NorReadPlan.BuildPrefix(NorReadCommand.Read03, 0, count));
        Expect<ArgumentOutOfRangeException>(() => NorReadPlan.BuildPrefix(NorReadCommand.Read03, 0x1000000, 1));
    }

    private static async Task CheckMultiChunkAsync(string directory)
    {
        string path = Path.Combine(directory, "multi.bin");
        long start = 0x123400;
        int length = NorReadPlan.ChunkBytes * 2 + 17;
        var plan = Plan(1L << 24, start, length, NorReadCommand.Read03);
        var calls = new List<(uint Address, int Length)>();
        var progress = new List<long>();
        NorReadResult result = await NorReadFile.ReadAsync(plan, path, async (address, count, _) =>
        {
            using JsonDocument evidence = await ReadEvidenceAsync(path + ".partial.json");
            long completed = calls.Sum(call => (long)call.Length);
            Check(evidence.RootElement.GetProperty("ValidLength").GetInt64() == completed &&
                evidence.RootElement.GetProperty("ClockHz").GetInt32() == plan.ActualClockHz &&
                evidence.RootElement.GetProperty("Status").GetString() == "reading" &&
                !evidence.RootElement.GetProperty("OutputPromoted").GetBoolean() &&
                new FileInfo(path + ".partial").Length == completed, "durable checkpoint precedes next bus call");
            JsonElement lastAddress = evidence.RootElement.GetProperty("LastSuccessfulAddress");
            Check(completed == 0 ? lastAddress.ValueKind == JsonValueKind.Null : lastAddress.GetInt64() == start + completed - 1,
                "checkpoint address is null initially, then the inclusive last durable byte");
            using JsonDocument reserved = await ReadEvidenceAsync(path + ".read.json");
            Check(reserved.RootElement.GetProperty("Status").GetString() == "reading" &&
                reserved.RootElement.GetProperty("ValidLength").GetInt64() == 0 &&
                reserved.RootElement.GetProperty("LastSuccessfulAddress").ValueKind == JsonValueKind.Null &&
                !reserved.RootElement.GetProperty("OutputPromoted").GetBoolean(), "completion reservation never claims uncommitted output");
            if (calls.Count == 0)
                Expect<IOException>(() => { using var conflict = new FileStream(path + ".read.json", FileMode.CreateNew); });
            calls.Add((address, count));
            return Enumerable.Range(0, count).Select(i => (byte)(address + (uint)i)).ToArray();
        }, new CallbackProgress(progress.Add));

        byte[] actual = await File.ReadAllBytesAsync(path);
        byte[] expected = Enumerable.Range(0, length).Select(i => (byte)(start + i)).ToArray();
        Check(actual.SequenceEqual(expected), "exact multi-chunk output");
        Check(calls.SequenceEqual(new[]
        {
            ((uint)start, NorReadPlan.ChunkBytes),
            ((uint)(start + NorReadPlan.ChunkBytes), NorReadPlan.ChunkBytes),
            ((uint)(start + 2 * NorReadPlan.ChunkBytes), 17)
        }), "sequential chunk requests");
        Check(progress.SequenceEqual(new long[] { NorReadPlan.ChunkBytes, 2 * NorReadPlan.ChunkBytes, length }), "durable chunk progress");
        Check(result.OutputPath == path && result.MetadataPath == path + ".read.json" && result.ValidLength == length,
            "success result paths and length");
        Check(!File.Exists(path + ".partial") && File.Exists(path + ".partial.json"), "promotion retains the original evidence sidecar");
        byte[] finalMetadata = await File.ReadAllBytesAsync(result.MetadataPath);
        Check((await File.ReadAllBytesAsync(path + ".partial.json")).SequenceEqual(finalMetadata),
            "both retained sidecars contain identical complete success evidence");
        using JsonDocument finalEvidence = await ReadEvidenceAsync(result.MetadataPath);
        JsonElement root = finalEvidence.RootElement;
        Check(root.GetProperty("Status").GetString() == "success" && root.GetProperty("OutputPromoted").GetBoolean() &&
            root.GetProperty("ValidLength").GetInt64() == length &&
            root.GetProperty("ChipKey").GetString() == "test-chip" && root.GetProperty("CatalogSha256").GetString() == Hash &&
            root.GetProperty("Address").GetInt64() == start && root.GetProperty("Length").GetInt64() == length &&
            root.GetProperty("Command").GetInt32() == (int)NorReadCommand.Read03 &&
            root.GetProperty("LastSuccessfulAddress").GetInt64() == start + length - 1 &&
            root.GetProperty("Error").ValueKind == JsonValueKind.Null, "complete success evidence");
    }

    private static async Task CheckLastBytesAsync(string directory)
    {
        foreach (NorReadCommand command in new[] { NorReadCommand.Read03, NorReadCommand.Read13 })
        {
            long limit = NorReadPlan.AddressLimit(command);
            string path = Path.Combine(directory, command + "-last.bin");
            await NorReadFile.ReadAsync(Plan(limit, limit - 1, 1, command), path, (address, count, _) =>
            {
                Check(address == limit - 1 && count == 1, "last-byte hardware address has no wraparound");
                return Task.FromResult(new byte[] { 0xA9 });
            });
            Check((await File.ReadAllBytesAsync(path)).SequenceEqual(new byte[] { 0xA9 }), "last-byte output");
        }
    }

    private static async Task CheckWrongLengthsAsync(string directory)
    {
        foreach (int returned in new[] { 0, 7, 9 })
        {
            string path = Path.Combine(directory, "wrong-length-" + returned + ".bin");
            await ExpectAsync<InvalidDataException>(() => NorReadFile.ReadAsync(Plan(100, 10, 8, NorReadCommand.Read03), path,
                (_, _, _) => Task.FromResult(new byte[returned])));
            await CheckPartialAsync(path, [], "failed");
        }
        string shortPath = Path.Combine(directory, "short-second-chunk.bin");
        int calls = 0;
        await ExpectAsync<InvalidDataException>(() => NorReadFile.ReadAsync(
            Plan(1L << 24, 0, NorReadPlan.ChunkBytes + 5, NorReadCommand.Read03), shortPath,
            (_, count, _) => Task.FromResult(++calls == 1 ? Filled(count) : new byte[count - 1])));
        Check(calls == 2, "short second read stops without retry");
        await CheckPartialAsync(shortPath, Filled(NorReadPlan.ChunkBytes), "failed");
    }

    private static async Task CheckFailureAsync(string directory)
    {
        string path = Path.Combine(directory, "failure.bin");
        var plan = Plan(1L << 24, 0x20000, NorReadPlan.ChunkBytes * 2, NorReadCommand.Read03);
        int calls = 0;
        var primary = new IOException("offline read failure");
        Exception observed = await ExpectAsync<IOException>(() => NorReadFile.ReadAsync(plan, path, (_, count, _) =>
        {
            if (++calls == 2) throw primary;
            return Task.FromResult(Filled(count));
        }));
        Check(ReferenceEquals(primary, observed) && calls == 2, "original bus failure preserved");
        await CheckPartialAsync(path, Filled(NorReadPlan.ChunkBytes), "failed");
        using JsonDocument evidence = await ReadEvidenceAsync(path + ".partial.json");
        Check(evidence.RootElement.GetProperty("LastSuccessfulAddress").GetInt64() == 0x20000 + NorReadPlan.ChunkBytes - 1 &&
            evidence.RootElement.GetProperty("Error").GetString()!.Contains(primary.Message, StringComparison.Ordinal), "failure address and error");
    }

    private static async Task CheckCancellationAsync(string directory)
    {
        foreach (string point in new[] { "before-bus", "inside-bus", "after-checkpoint", "before-promotion" })
        {
            string path = Path.Combine(directory, "cancel-" + point + ".bin");
            using var cts = new CancellationTokenSource();
            int calls = 0;
            int length = point == "after-checkpoint" ? NorReadPlan.ChunkBytes + 3 : 3;
            if (point == "before-bus") cts.Cancel();
            IProgress<long>? progress = point is "after-checkpoint" or "before-promotion" ? new CallbackProgress(_ => cts.Cancel()) : null;
            await ExpectAsync<OperationCanceledException>(() => NorReadFile.ReadAsync(Plan(1L << 24, 0, length, NorReadCommand.Read03), path,
                (_, count, token) =>
                {
                    Check(token == cts.Token, "bus receives operation cancellation token");
                    calls++;
                    if (point == "inside-bus") cts.Cancel();
                    return Task.FromResult(Filled(count));
                }, progress, cts.Token));
            int validLength = point switch { "after-checkpoint" => NorReadPlan.ChunkBytes, "before-promotion" => 3, _ => 0 };
            Check(calls == (point == "before-bus" ? 0 : 1), "cancellation blocks next hardware call");
            await CheckPartialAsync(path, Filled(validLength), "cancelled");
        }
    }

    private static async Task CheckConflictsAsync(string directory)
    {
        foreach (string suffix in new[] { "", ".partial", ".partial.json", ".read.json" })
        {
            string path = Path.Combine(directory, "conflict" + Guid.NewGuid().ToString("N") + ".bin");
            byte[] sentinel = [0xD3, 0x7A];
            await File.WriteAllBytesAsync(path + suffix, sentinel);
            int calls = 0;
            await ExpectAsync<IOException>(() => NorReadFile.ReadAsync(Plan(32, 0, 1, NorReadCommand.Read03), path,
                (_, _, _) => { calls++; return Task.FromResult(new byte[] { 1 }); }));
            Check(calls == 0 && (await File.ReadAllBytesAsync(path + suffix)).SequenceEqual(sentinel), "conflict blocks bus and preserves path");
            foreach (string otherSuffix in new[] { "", ".partial", ".partial.json", ".read.json" }.Where(value => value != suffix))
                Check(!File.Exists(path + otherSuffix), "upfront conflict does not create other paths");
        }
    }

    private static async Task CheckPromotionRaceAsync(string directory)
    {
        string path = Path.Combine(directory, "race.bin");
        byte[] raced = [0x11, 0x22, 0x33];
        byte[] read = [0xAA, 0xBB, 0xCC];
        await ExpectAsync<IOException>(() => NorReadFile.ReadAsync(Plan(32, 0, read.Length, NorReadCommand.Read03), path,
            async (_, _, _) =>
            {
                await File.WriteAllBytesAsync(path, raced);
                return read;
            }));
        Check((await File.ReadAllBytesAsync(path)).SequenceEqual(raced), "promotion race does not overwrite destination");
        await CheckPartialAsync(path, read, "failed", racedDestination: true);
    }

    private static async Task CheckOwnedPromotionAsync(string directory)
    {
        if (!OperatingSystem.IsWindows()) return;
        const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
        var create = typeof(NorReadFile).GetMethod("CreateOutput", flags)!.CreateDelegate<Func<string, FileStream>>();
        var promote = typeof(NorReadFile).GetMethod("Promote", flags)!.CreateDelegate<Action<FileStream, string>>();
        foreach (string folder in new[] { "owned", "提交-é-芯片", "extended", Path.Combine(new string('a', 100), new string('b', 100)) })
        {
            string parent = Path.Combine(directory, folder);
            Directory.CreateDirectory(parent);
            string path = Path.Combine(parent, "output.bin");
            if (folder == "extended") path = @"\\?\" + path;
            string partial = path + ".partial";
            await using (FileStream output = create(partial))
            {
                await output.WriteAsync(Filled(3));
                output.Flush(true);
                // A competing reader must share our DELETE access, but cannot acquire write/delete access itself.
                using var reader = new FileStream(partial, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                Expect<IOException>(() => { using var writer = new FileStream(partial, FileMode.Open, FileAccess.Write,
                    FileShare.ReadWrite | FileShare.Delete); });
                Expect<IOException>(() => File.Move(partial, path + ".stolen"));
                promote(output, path);
                Check(!output.SafeFileHandle.IsClosed && !File.Exists(partial) && File.Exists(path),
                    "original protected handle remains open across promotion");
                Expect<IOException>(() => { using var writer = new FileStream(path, FileMode.Open, FileAccess.Write,
                    FileShare.ReadWrite | FileShare.Delete); });
                Expect<IOException>(() => File.Delete(path));
                byte[] observed = new byte[3];
                Check(await reader.ReadAsync(observed) == 3 && observed.SequenceEqual(Filled(3)),
                    "the same file identity and bytes survive handle-based promotion");
            }
            Check((await File.ReadAllBytesAsync(path)).SequenceEqual(Filled(3)), "owned normal/Unicode/long-path output");

            byte[] sentinel = [0x11, 0x22, 0x33];
            string conflict = path + ".conflict";
            await File.WriteAllBytesAsync(conflict, sentinel);
            await using (FileStream output = create(partial))
            {
                await output.WriteAsync(Filled(3));
                output.Flush(true);
                Expect<IOException>(() => promote(output, conflict));
                Check(!output.SafeFileHandle.IsClosed && File.Exists(partial), "failed promotion retains source ownership");
            }
            Check((await File.ReadAllBytesAsync(conflict)).SequenceEqual(sentinel) &&
                (await File.ReadAllBytesAsync(partial)).SequenceEqual(Filled(3)), "handle promotion never overwrites a raced destination");

            string readPath = path + ".read.bin";
            await NorReadFile.ReadAsync(Plan(32, 0, 3, NorReadCommand.Read03), readPath,
                (_, count, _) => Task.FromResult(Filled(count)));
            Check((await File.ReadAllBytesAsync(readPath)).SequenceEqual(Filled(3)) &&
                File.Exists(readPath + ".partial.json") && File.Exists(readPath + ".read.json"),
                "public read completes with retained sidecars for normal/Unicode/extended/long paths");
        }
    }

    private static async Task CheckCleanupErrorsAsync(string directory)
    {
        if (!OperatingSystem.IsWindows()) return;
        string path = Path.Combine(directory, "cleanup-error.bin");
        using var cts = new CancellationTokenSource();
        FileStream? locked = null;
        try
        {
            AggregateException error = await ExpectAsync<AggregateException>(() => NorReadFile.ReadAsync(
                Plan(32, 0, 3, NorReadCommand.Read03), path, (_, count, _) => Task.FromResult(Filled(count)),
                new CallbackProgress(_ =>
                {
                    locked = new FileStream(path + ".partial.json", FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    if (OperatingSystem.IsWindows()) locked.Lock(0, long.MaxValue);
                    cts.Cancel();
                }), cts.Token));
            Check(error.InnerExceptions[0] is OperationCanceledException cancelled && cancelled.CancellationToken == cts.Token &&
                error.InnerExceptions.Skip(1).Any(ex => ex is IOException), "cancellation primary/token and cleanup failures preserved");
            Check(!File.Exists(path) && (await File.ReadAllBytesAsync(path + ".partial")).SequenceEqual(Filled(3)),
                "cleanup failure retains exact durable prefix without promotion");
            using JsonDocument evidence = await ReadEvidenceAsync(path + ".read.json");
            Check(evidence.RootElement.GetProperty("Status").GetString() == "cancelled" &&
                evidence.RootElement.GetProperty("ValidLength").GetInt64() == 3 &&
                !evidence.RootElement.GetProperty("OutputPromoted").GetBoolean(), "retained fallback records cancelled prefix");
        }
        finally { locked?.Dispose(); }
    }

    private static async Task CheckEvidenceFailureAsync(string directory)
    {
        if (!OperatingSystem.IsWindows()) return;
        string path = Path.Combine(directory, "evidence-failure.bin");
        int calls = 0;
        int validLength = 2 * NorReadPlan.ChunkBytes;
        long start = 0x30000;
        FileStream? locked = null;
        try
        {
            AggregateException error = await ExpectAsync<AggregateException>(() => NorReadFile.ReadAsync(
                Plan(1L << 24, start, validLength + 5, NorReadCommand.Read03), path, (_, count, _) =>
                {
                    if (++calls == 2)
                    {
                        locked = new FileStream(path + ".partial.json", FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                        if (OperatingSystem.IsWindows()) locked.Lock(0, long.MaxValue);
                    }
                    return Task.FromResult(Filled(count));
                }));
            Check(error.InnerExceptions[0] is IOException && error.InnerExceptions.Count > 1 && calls == 2,
                "primary checkpoint failure and recovery failures stop further bus reads");
            Check(!File.Exists(path) && (await File.ReadAllBytesAsync(path + ".partial")).SequenceEqual(Filled(validLength)) &&
                File.Exists(path + ".partial.json"), "checkpoint failure retains both reservations and exact durable prefix");
            using JsonDocument fallback = await ReadEvidenceAsync(path + ".read.json");
            JsonElement root = fallback.RootElement;
            Check(root.GetProperty("Status").GetString() == "failed" && !root.GetProperty("OutputPromoted").GetBoolean() &&
                root.GetProperty("ValidLength").GetInt64() == validLength &&
                root.GetProperty("LastSuccessfulAddress").GetInt64() == start + validLength - 1 &&
                root.GetProperty("Error").GetString()!.Contains(error.InnerExceptions[0].Message, StringComparison.Ordinal),
                "fallback preserves the latest durable checkpoint and primary error despite locked primary evidence");
        }
        finally { locked?.Dispose(); }
    }

    private static async Task CheckPostPromotionEvidenceFailureAsync(string directory)
    {
        if (!OperatingSystem.IsWindows()) return;
        foreach (string suffix in new[] { ".partial.json", ".read.json" })
        {
            string path = Path.Combine(directory, "committed" + suffix + ".bin");
            FileStream? locked = null;
            try
            {
                AggregateException error = await ExpectAsync<AggregateException>(() => NorReadFile.ReadAsync(
                    Plan(32, 9, 3, NorReadCommand.Read03), path, (_, count, _) => Task.FromResult(Filled(count)),
                    new CallbackProgress(_ =>
                    {
                        locked = new FileStream(path + suffix, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                        if (OperatingSystem.IsWindows()) locked.Lock(0, long.MaxValue);
                    })));
                Check(error.InnerExceptions[0] is IOException && error.Message.Contains("committed", StringComparison.Ordinal) &&
                    error.Message.Contains(path, StringComparison.Ordinal), "post-commit evidence failure reports the committed destination");
                Check((await File.ReadAllBytesAsync(path)).SequenceEqual(Filled(3)) && !File.Exists(path + ".partial") &&
                    File.Exists(path + ".partial.json") && File.Exists(path + ".read.json"),
                    "evidence failure never rolls back published output or leaves success pointing to missing data");
                using JsonDocument fallback = await ReadEvidenceAsync(path + (suffix == ".read.json" ? ".partial.json" : ".read.json"));
                JsonElement root = fallback.RootElement;
                Check(root.GetProperty("Status").GetString() == "failed" && root.GetProperty("OutputPromoted").GetBoolean() &&
                    root.GetProperty("ValidLength").GetInt64() == 3 && root.GetProperty("LastSuccessfulAddress").GetInt64() == 11 &&
                    root.GetProperty("Error").GetString()!.Contains(error.InnerExceptions[0].Message, StringComparison.Ordinal),
                    "available original sidecar accurately records committed data and the evidence failure");
            }
            finally { locked?.Dispose(); }
        }
    }

    private static async Task CheckPartialAsync(string path, byte[] expected, string status, bool racedDestination = false)
    {
        Check((await File.ReadAllBytesAsync(path + ".partial")).SequenceEqual(expected), "exact recoverable partial prefix");
        Check(racedDestination || !File.Exists(path), "failed read never promotes output");
        foreach (string suffix in new[] { ".partial.json", ".read.json" })
        {
            using JsonDocument evidence = await ReadEvidenceAsync(path + suffix);
            Check(evidence.RootElement.GetProperty("Status").GetString() == status &&
                !evidence.RootElement.GetProperty("OutputPromoted").GetBoolean() &&
                evidence.RootElement.GetProperty("ValidLength").GetInt64() == expected.LongLength &&
                evidence.RootElement.GetProperty("Error").GetString() is { Length: > 0 }, "both retained sidecars record failure/cancellation");
            if (expected.Length == 0)
                Check(evidence.RootElement.GetProperty("LastSuccessfulAddress").ValueKind == JsonValueKind.Null, "zero-prefix successful address is null");
            else
                Check(evidence.RootElement.GetProperty("LastSuccessfulAddress").GetInt64() ==
                    evidence.RootElement.GetProperty("Address").GetInt64() + expected.LongLength - 1, "inclusive durable prefix address");
        }
    }

    private static async Task<JsonDocument> ReadEvidenceAsync(string path)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        return await JsonDocument.ParseAsync(stream);
    }

    private static byte[] Filled(int count) => Enumerable.Repeat((byte)0xA5, count).ToArray();
    private static NorReadPlan Plan(long capacity, long address, long length, NorReadCommand command) =>
        new("test-chip", Hash, capacity, address, length, command);

    private static void Check(bool condition, string name)
    {
        if (!condition) throw new Exception("FAIL: " + name);
    }

    private static void Expect<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new Exception("Expected " + typeof(T).Name);
    }

    private static async Task<T> ExpectAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T exception) { return exception; }
        throw new Exception("Expected " + typeof(T).Name);
    }

    private sealed class CallbackProgress(Action<long> callback) : IProgress<long>
    {
        public void Report(long value) => callback(value);
    }

    private sealed class ShortReferenceStream(int dataLength, long reportedLength) : MemoryStream(new byte[dataLength], writable: false)
    {
        public override long Length => reportedLength;
    }

    private sealed class FailingReferenceStream(long reportedLength) : MemoryStream(Array.Empty<byte>(), writable: false)
    {
        public override long Length => reportedLength;

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => ValueTask.FromException<int>(new IOException("reference stream failure"));
    }

    private sealed class UnreadableReferenceStream(byte[] data) : MemoryStream(data, writable: false)
    {
        public override bool CanRead => false;
    }

    private sealed class UnseekableReferenceStream(byte[] data) : MemoryStream(data, writable: false)
    {
        public override bool CanSeek => false;
    }

    private sealed class CancelDuringReadStream(CancellationTokenSource source, byte[] data) : MemoryStream(data, writable: false)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            source.Cancel();
            return await base.ReadAsync(buffer, cancellationToken);
        }
    }
}
