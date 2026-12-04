using System.IO;
using System.Text.Json;

namespace FlashProgrammer.App;

internal sealed class AppSettings
{
    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FlashProgrammer", "settings.json");

    public double WindowWidth { get; set; } = 1440;
    public double WindowHeight { get; set; } = 940;
    public bool Maximized { get; set; }
    public double ChipPaneWidth { get; set; } = 252;
    public double? LogPaneFraction { get; set; }
    public int I2cHertz { get; set; } = 100_000;
    public int SpiHertz { get; set; } = 60_000_000;
    public int JtagClock { get; set; }
    public string Theme { get; set; } = "Auto";
    public string IconTheme { get; set; } = "Color";
    public DetectionOptions Detection { get; set; } = DetectionOptions.Default;
    public bool ProgramFlowUnlock { get; set; }
    public bool ProgramFlowErase { get; set; }
    public bool ProgramFlowBlank { get; set; }
    public bool ProgramFlowWrite { get; set; } = true;
    public bool ProgramFlowVerify { get; set; } = true;
    public bool ProgramFlowProtect { get; set; }

    public static AppSettings Load(string path)
    {
        try { return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path)) ?? new(); }
        catch (FileNotFoundException) { return new(); }
        catch (DirectoryNotFoundException) { return new(); }
    }

    public void Save(string path)
    {
        path = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = path + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temporary, path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
