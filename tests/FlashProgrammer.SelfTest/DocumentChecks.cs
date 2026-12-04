using FlashProgrammer.Core.Documents;

namespace FlashProgrammer.SelfTest;

internal static class DocumentChecks
{
    public static async Task RunAsync()
    {
        string directory = Path.Combine(Path.GetTempPath(), "ch347tools-check-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string original = Path.Combine(directory, "original.bin");
            byte[] data = new byte[(1 << 20) + 100];
            Array.Fill(data, (byte)0xFF);
            byte[] pattern = [0xDE, 0xAD, 0xBE, 0xEF];
            pattern.CopyTo(data, (1 << 20) - 2);
            await File.WriteAllBytesAsync(original, data);
            using (var document = await BufferDocument.OpenAsync(original))
            {
                Check(document.Length == data.Length, "length");
                document.WorkingStream.Position = 0;
                document.WorkingStream.WriteByte(0x12);
                document.MarkDirty();
                document.WorkingStream.Flush(true);
                Check((await File.ReadAllBytesAsync(original))[0] == 0xFF, "input never edited");
                Check(await FileSearch.FindAsync(document.WorkPath, pattern) == (1 << 20) - 2, "cross-chunk search");
                Check(await FileSearch.FindAsync(document.WorkPath, [0x12]) == 0, "find at zero");
                Check(await FileSearch.FindAsync(document.WorkPath, [0x12], 1) == -1, "search start");
                Check(await FileSearch.FindAsync(document.WorkPath, [0x55]) == -1, "absent");
                string output = Path.Combine(directory, "saved.bin");
                await document.SaveAsync(output);
                Check(!document.IsDirty && document.SavedPath == output, "saved state");
                Check((await File.ReadAllBytesAsync(output))[0] == 0x12, "saved edited byte");
                var diff = await FileCompare.CompareAsync(output, original);
                Check(diff.DifferenceCount == 1 && diff.FirstDifference == 0 && diff.Expected == 0x12, "compare differences");
                Check((await FileCompare.CompareAsync(output, output)).DifferenceCount == 0, "compare equal");
                Check((await FileCompare.CompareAsync(document.WorkPath, output)).DifferenceCount == 0, "compare live working file");

                // Existing target locked against replacement: original and dirty work must survive.
                document.WorkingStream.Position = 1; document.WorkingStream.WriteByte(0x34); document.MarkDirty();
                byte[] before = await File.ReadAllBytesAsync(output);
                using (var locked = new FileStream(output, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    await ExpectAsync<IOException>(() => document.SaveAsync(output));
                    Check(document.IsDirty, "failed save stays dirty");
                    Check(File.Exists(document.WorkPath), "work survives failed save");
                }
                byte[] afterFailure = await File.ReadAllBytesAsync(output);
                Check(before.SequenceEqual(afterFailure), "failed replace preserves original");
                Check(!Directory.GetFiles(directory, "*.tmp").Any(), "failed save cleans temporary");
                await document.SaveAsync(output);
                Check((await File.ReadAllBytesAsync(output))[1] == 0x34, "existing target replaced");
                Check((await File.ReadAllBytesAsync(original))[0] == 0xFF, "source remains unmodified");
                using var cts = new CancellationTokenSource(); cts.Cancel();
                document.MarkDirty();
                await ExpectAsync<OperationCanceledException>(() => document.SaveAsync(output, cts.Token));
                await ExpectAsync<OperationCanceledException>(() => FileSearch.FindAsync(document.WorkPath, pattern, 0, cts.Token));
                Check(document.IsDirty, "cancel preserves dirty state");
                await ExpectAsync<ArgumentOutOfRangeException>(() => FileSearch.FindAsync(document.WorkPath, [], 0));
                document.Discard();
            }
            using (var fresh = await BufferDocument.CreateAsync(257, 0xFF))
            {
                Check(fresh.IsDirty && fresh.Length == 257, "new document");
                fresh.WorkingStream.Position = 256;
                Check(fresh.WorkingStream.ReadByte() == 0xFF, "new fill");
                fresh.Discard();
            }
            await ExpectAsync<ArgumentOutOfRangeException>(() => BufferDocument.CreateAsync(0, 0xFF));
            string rejectedHex = Path.Combine(directory, "firmware.hex");
            await File.WriteAllTextAsync(rejectedHex, "not an Intel HEX record");
            await ExpectAsync<InvalidDataException>(() => BufferDocument.OpenAsync(rejectedHex));

            string preservedWork;
            using (var unsaved = await BufferDocument.CreateAsync(16, 0xFF)) preservedWork = unsaved.WorkPath;
            Check(File.Exists(preservedWork), "dirty document disposal preserves recovery");
            Directory.Delete(Path.GetDirectoryName(preservedWork)!, true);

            // Exercise long file offsets without allocating or scanning >2 GiB in managed memory.
            string large = Path.Combine(directory, "long-offset.bin");
            long high = (long)int.MaxValue + 17;
            using (var file = new FileStream(large, FileMode.CreateNew, FileAccess.Write))
            {
                file.SetLength(high + pattern.Length);
                file.Position = high; file.Write(pattern);
            }
            Check(await FileSearch.FindAsync(large, pattern, high - 2) == high, ">2 GiB offset");

            string shortFile = Path.Combine(directory, "short.bin");
            await File.WriteAllBytesAsync(shortFile, [1]);
            string longFile = Path.Combine(directory, "long.bin");
            await File.WriteAllBytesAsync(longFile, [1, 2, 3]);
            var lengthDiff = await FileCompare.CompareAsync(shortFile, longFile);
            Check(lengthDiff.DifferenceCount == 2 && lengthDiff.FirstDifference == 1 && lengthDiff.Expected is null && lengthDiff.Actual == 2,
                "compare length differences");
            Console.WriteLine("PASS: documents, atomic save failure, cancel, search, compare, >2 GiB offsets");
        }
        finally { Directory.Delete(directory, true); }
    }

    private static void Check(bool condition, string name)
    {
        if (!condition) throw new Exception("FAIL: " + name);
    }

    private static async Task ExpectAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        throw new Exception("Expected " + typeof(T).Name);
    }
}
