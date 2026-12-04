using System.Text.Json;

namespace FlashProgrammer.Core.Documents;

/// <summary>Edits always target an owned working file, never the input file.</summary>
public sealed class BufferDocument : IDisposable
{
    public static string WorkspaceRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FlashProgrammer", "work");
    public static string LegacyWorkspaceRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CH347Tools", "work");

    public string WorkPath { get; }
    public string? SavedPath { get; private set; }
    /// <summary>Intel HEX address corresponding to file offset zero; raw inputs use zero.</summary>
    public uint BaseAddress { get; }
    public FileStream WorkingStream { get; }
    public bool IsDirty { get; private set; }
    public long Length => WorkingStream.Length;
    private bool _disposed;
    private bool _discard;

    private BufferDocument(string directory, string? source, bool dirty, uint baseAddress = 0)
    {
        WorkPath = Path.Combine(directory, "buffer.bin");
        SavedPath = source;
        BaseAddress = baseAddress;
        IsDirty = dirty;
        WorkingStream = new FileStream(WorkPath, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
        try
        {
            File.WriteAllText(Path.Combine(directory, "session.json"), JsonSerializer.Serialize(new
            {
                sourcePath = source, createdUtc = DateTimeOffset.UtcNow, hexBaseAddress = baseAddress,
                note = "Recovery contains committed raw working bytes only; editor undo/cache is not persisted. File offset zero maps to hexBaseAddress; BIN files do not embed that address."
            }));
        }
        catch { WorkingStream.Dispose(); throw; }
    }

    public static async Task<BufferDocument> OpenAsync(string path, CancellationToken token = default, bool asNewDocument = false)
    {
        path = Path.GetFullPath(path);
        string directory = CreateDirectory();
        try
        {
            string workPath = Path.Combine(directory, "buffer.bin");
            uint baseAddress = 0;
            if (IntelHexFile.HasExtension(path))
            {
                await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                    1 << 16, FileOptions.Asynchronous | FileOptions.SequentialScan);
                await using var output = new FileStream(workPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    1 << 16, FileOptions.Asynchronous);
                baseAddress = await IntelHexFile.ImportAsync(input, output, token);
                await output.FlushAsync(token);
                output.Flush(true);
            }
            else await CopyAsync(path, workPath, token);
            return new BufferDocument(directory, asNewDocument ? null : path, asNewDocument, baseAddress);
        }
        catch { Directory.Delete(directory, true); throw; }
    }

    public static async Task<BufferDocument> CreateAsync(long length, byte fill, CancellationToken token = default)
    {
        if (length <= 0) throw new ArgumentOutOfRangeException(nameof(length), "长度必须大于零。");
        string directory = CreateDirectory();
        try
        {
            await using (var file = new FileStream(Path.Combine(directory, "buffer.bin"), FileMode.CreateNew,
                FileAccess.Write, FileShare.None, 1 << 20, FileOptions.Asynchronous))
            {
                byte[] chunk = new byte[1 << 20];
                Array.Fill(chunk, fill);
                for (long remaining = length; remaining > 0;)
                {
                    token.ThrowIfCancellationRequested();
                    int count = (int)Math.Min(chunk.Length, remaining);
                    await file.WriteAsync(chunk.AsMemory(0, count), token);
                    remaining -= count;
                }
                await file.FlushAsync(token);
                file.Flush(true);
            }
            return new BufferDocument(directory, null, true);
        }
        catch { Directory.Delete(directory, true); throw; }
    }

    public void MarkDirty() => IsDirty = true;

    /// <summary>The caller must commit its editor cache and freeze edits before saving.</summary>
    public async Task SaveAsync(string target, CancellationToken token = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        target = Path.GetFullPath(target);
        string directory = Path.GetDirectoryName(target)!;
        if (directory.Equals(Path.GetDirectoryName(WorkPath), StringComparison.OrdinalIgnoreCase))
            throw new IOException("不能覆盖当前工作目录中的文件，请选择另一个保存位置。");
        await WorkingStream.FlushAsync(token);
        WorkingStream.Flush(true);
        string temporary = Path.Combine(directory, $".{Path.GetFileName(target)}.{Guid.NewGuid():N}.tmp");
        try
        {
            if (IntelHexFile.HasExtension(target))
            {
                await using var input = new FileStream(WorkPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
                    1 << 16, FileOptions.Asynchronous | FileOptions.SequentialScan);
                await using var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    1 << 16, FileOptions.Asynchronous);
                await IntelHexFile.ExportAsync(input, output, BaseAddress, token);
                await output.FlushAsync(token);
                output.Flush(true);
            }
            else await CopyAsync(WorkPath, temporary, token, FileShare.ReadWrite);
            token.ThrowIfCancellationRequested();
            // Same-directory atomic replacement: failure leaves the original and working file intact.
            if (File.Exists(target)) File.Replace(temporary, target, null);
            else File.Move(temporary, target);
            SavedPath = target;
            IsDirty = false;
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); }
            catch (IOException) { /* A failed cleanup must not hide the save error. */ }
            catch (UnauthorizedAccessException) { }
        }
    }

    public void Discard() => _discard = true;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        WorkingStream.Dispose();
        if (!IsDirty || _discard)
        {
            try { Directory.Delete(Path.GetDirectoryName(WorkPath)!, true); }
            catch (IOException) { /* A leftover working copy is safe to recover manually. */ }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static string CreateDirectory()
    {
        string directory = Path.Combine(WorkspaceRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }

    private static async Task CopyAsync(string source, string destination, CancellationToken token,
        FileShare sourceShare = FileShare.Read)
    {
        await using var input = new FileStream(source, FileMode.Open, FileAccess.Read, sourceShare,
            1 << 20, FileOptions.Asynchronous | FileOptions.SequentialScan);
        await using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            1 << 20, FileOptions.Asynchronous | FileOptions.SequentialScan);
        await input.CopyToAsync(output, 1 << 20, token);
        await output.FlushAsync(token);
        output.Flush(true);
    }
}
