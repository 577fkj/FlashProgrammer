using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace FlashProgrammer.Core.Programmers;

public sealed record NorReadResult(string OutputPath, string MetadataPath, long ValidLength);

/// <summary>The caller holds its programmer session lock for this entire operation.</summary>
public static class NorReadFile
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static async Task<NorReadResult> ReadAsync(NorReadPlan plan, string destination,
        Func<uint, int, CancellationToken, Task<byte[]>> readChunk, IProgress<long>? progress = null,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentException.ThrowIfNullOrWhiteSpace(destination);
        ArgumentNullException.ThrowIfNull(readChunk);
        destination = Path.GetFullPath(destination);
        string partialPath = destination + ".partial";
        string evidencePath = partialPath + ".json";
        string metadataPath = destination + ".read.json";
        if (Exists(destination) || Exists(partialPath) || Exists(evidencePath) || Exists(metadataPath))
            throw new IOException("The output or NOR read evidence path already exists.");

        FileStream? output = null;
        FileStream? evidence = null;
        FileStream? metadata = null;
        bool promoted = false;
        long validLength = 0;
        long? lastSuccessfulAddress = null;

        ReadEvidence Snapshot(string status, string? error = null) => new(plan.ChipKey, plan.CatalogSha256,
            plan.Address, plan.Length, plan.Command, plan.ActualClockHz, validLength, lastSuccessfulAddress, promoted, status, error);

        try
        {
            output = CreateOutput(partialPath);
            evidence = Create(evidencePath);
            metadata = Create(metadataPath);
            await PersistAsync(evidence, Snapshot("reading"));
            // Reserve the completion evidence before touching the bus; it is not success yet.
            await PersistAsync(metadata, Snapshot("reading"));
            if (Exists(destination)) throw new IOException("The destination appeared before the NOR read.");

            while (validLength < plan.Length)
            {
                token.ThrowIfCancellationRequested();
                uint address = checked((uint)(plan.Address + validLength));
                int count = (int)Math.Min(NorReadPlan.ChunkBytes, plan.Length - validLength);
                byte[] bytes = await readChunk(address, count, token);
                token.ThrowIfCancellationRequested();
                if (bytes is null || bytes.Length != count)
                    throw new InvalidDataException($"NOR read returned {bytes?.Length ?? 0} bytes; expected {count}.");

                await output.WriteAsync(bytes.AsMemory(), token);
                await FlushAsync(output);
                validLength += count;
                // Inclusive final byte of the durable prefix, null until the first chunk completes.
                lastSuccessfulAddress = plan.Address + validLength - 1;
                await PersistAsync(evidence, Snapshot("reading"));
                progress?.Report(validLength);
            }

            await FlushAsync(output);
            token.ThrowIfCancellationRequested();
            Promote(output, destination);
            promoted = true;
            // Promotion is the commit point; later evidence errors must not roll back published data.
            // Retain both records: closing then deleting/reopening by path could touch a raced replacement.
            await PersistAsync(metadata, Snapshot("success"));
            await PersistAsync(evidence, Snapshot("success"));
            FileStream completedEvidence = evidence;
            evidence = null;
            await completedEvidence.DisposeAsync();
            FileStream completedMetadata = metadata;
            metadata = null;
            await completedMetadata.DisposeAsync();
            FileStream completedOutput = output;
            output = null;
            await completedOutput.DisposeAsync();
            return new NorReadResult(destination, metadataPath, validLength);
        }
        catch (Exception primary)
        {
            var cleanupErrors = new List<Exception>();
            if (output is not null)
            {
                try
                {
                    if (!promoted)
                    {
                        // A failed/cancelled write may have written part of its chunk.
                        output.SetLength(validLength);
                        await FlushAsync(output);
                    }
                }
                catch (Exception ex) { cleanupErrors.Add(ex); }
                try { await output.DisposeAsync(); }
                catch (Exception ex) { cleanupErrors.Add(ex); }
            }
            string status = primary is OperationCanceledException ? "cancelled" : "failed";
            if (evidence is not null)
            {
                try { await PersistAsync(evidence, Snapshot(status, Describe(primary, cleanupErrors))); }
                catch (Exception ex) { cleanupErrors.Add(ex); }
                try { await evidence.DisposeAsync(); }
                catch (Exception ex) { cleanupErrors.Add(ex); }
            }
            // Only the original reservations are ours to update; never reopen or delete a closed evidence path.
            if (metadata is not null)
            {
                try { await PersistAsync(metadata, Snapshot(status, Describe(primary, cleanupErrors))); }
                catch (Exception ex) { cleanupErrors.Add(ex); }
                try { await metadata.DisposeAsync(); }
                catch (Exception ex) { cleanupErrors.Add(ex); }
            }
            if (cleanupErrors.Count != 0 || promoted)
                throw new AggregateException(promoted
                    ? $"NOR output was committed to '{destination}', but evidence finalization failed."
                    : "NOR read failed and recovery also reported errors.", [primary, .. cleanupErrors]);
            throw;
        }
    }

    private static FileStream CreateOutput(string path)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("NOR output requires Windows handle-based promotion.");
        // DELETE access permits renaming our original handle; sharing still denies other writers/deleters.
        return new FileInfo(path).Create(FileMode.CreateNew,
            FileSystemRights.Read | FileSystemRights.Write | FileSystemRights.Delete,
            FileShare.Read, NorReadPlan.ChunkBytes, FileOptions.Asynchronous | FileOptions.SequentialScan, null);
    }

    private static void Promote(FileStream output, string destination)
    {
        // Unlike FileStream, this native API needs an explicit extended prefix for long absolute paths.
        string nativePath = destination.StartsWith(@"\\?\", StringComparison.Ordinal) ? destination
            : destination.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + destination[2..]
            : @"\\?\" + destination;
        byte[] name = Encoding.Unicode.GetBytes(nativePath);
        // FILE_RENAME_INFO: zeroed ReplaceIfExists/RootDirectory, then DWORD length and UTF-16 name.
        int nameOffset = IntPtr.Size == 8 ? 20 : 12;
        byte[] info = new byte[nameOffset + name.Length + 2];
        BinaryPrimitives.WriteInt32LittleEndian(info.AsSpan(nameOffset - 4), name.Length);
        name.CopyTo(info, nameOffset);
        if (!SetFileInformationByHandle(output.SafeFileHandle, 3 /* FileRenameInfo */, info, (uint)info.Length))
        {
            int error = Marshal.GetLastPInvokeError();
            throw new IOException("NOR output promotion failed: " + new Win32Exception(error).Message,
                unchecked((int)(0x80070000u | (uint)error)));
        }
    }

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int informationClass,
        [In] byte[] information, uint bufferSize);

    private static FileStream Create(string path, int bufferSize = 4096) => new(path, FileMode.CreateNew,
        FileAccess.ReadWrite, FileShare.Read, bufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);

    private static async Task PersistAsync(FileStream file, ReadEvidence snapshot)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(snapshot, JsonOptions);
        file.Position = 0;
        await file.WriteAsync(json, CancellationToken.None);
        file.SetLength(json.Length);
        await FlushAsync(file);
    }

    private static async Task FlushAsync(FileStream file)
    {
        await file.FlushAsync(CancellationToken.None);
        file.Flush(true);
    }

    private static bool Exists(string path) => File.Exists(path) || Directory.Exists(path);
    private static string Describe(Exception primary, List<Exception> cleanupErrors) =>
        (cleanupErrors.Count == 0 ? primary : new AggregateException([primary, .. cleanupErrors])).ToString();

    private sealed record ReadEvidence(string ChipKey, string CatalogSha256, long Address, long Length,
        NorReadCommand Command, int ClockHz, long ValidLength, long? LastSuccessfulAddress, bool OutputPromoted, string Status, string? Error);
}
