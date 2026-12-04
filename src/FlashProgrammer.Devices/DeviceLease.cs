using System.Security.Cryptography;
using System.Text;

namespace FlashProgrammer.Devices;

/// <summary>Non-thread-affine, crash-released ownership among cooperating local application instances.</summary>
public sealed class DeviceLease : IDisposable
{
    private readonly FileStream handle;
    private DeviceLease(FileStream handle) => this.handle = handle;

    public static DeviceLease? TryAcquire(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        string directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "FlashProgrammer", "leases");
        Directory.CreateDirectory(directory);
        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key.ToUpperInvariant())));
        try
        {
            return new DeviceLease(new FileStream(Path.Combine(directory, hash + ".lease"),
                FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None));
        }
        catch (IOException ex) when ((ex.HResult & 0xFFFF) is 32 or 33)
        {
            return null;
        }
    }

    // Keep the file: deleting a lease path can race another instance acquiring the same name.
    public void Dispose() => handle.Dispose();
}
