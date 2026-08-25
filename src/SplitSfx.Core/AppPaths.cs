namespace SplitSfx.Core;

public sealed class AppPaths
{
    public AppPaths(string? dataRoot = null)
    {
        DataRoot = dataRoot ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "P1Z",
            "SPLITSFX");
        DatabasePath = Path.Combine(DataRoot, "library.db");
        WaveformCachePath = Path.Combine(DataRoot, "Cache", "Waveforms");
        TemporaryCropsPath = Path.Combine(DataRoot, "Cache", "TemporaryCrops");
        LogsPath = Path.Combine(DataRoot, "Logs");
    }

    public string DataRoot { get; }
    public string DatabasePath { get; }
    public string WaveformCachePath { get; }
    public string TemporaryCropsPath { get; }
    public string LogsPath { get; }

    public void EnsureCreated()
    {
        Directory.CreateDirectory(DataRoot);
        Directory.CreateDirectory(WaveformCachePath);
        Directory.CreateDirectory(TemporaryCropsPath);
        Directory.CreateDirectory(LogsPath);
    }
}
