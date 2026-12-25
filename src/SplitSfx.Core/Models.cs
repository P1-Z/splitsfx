using System.Globalization;

namespace SplitSfx.Core;

public sealed record LibraryRoot(
    long Id,
    string Path,
    bool IsAvailable,
    DateTime AddedUtc,
    long LastScanUtcTicks = 0,
    string DirectoryFingerprint = "");

public sealed record AudioFileRecord(
    long Id,
    long RootId,
    string Path,
    string FileName,
    string Extension,
    string Directory,
    double DurationSeconds,
    int SampleRate,
    int Channels,
    long SizeBytes,
    long LastWriteUtcTicks,
    string Tags,
    string Keywords,
    string MetadataTitle,
    string MetadataDescription,
    string MetadataKeywords,
    string MetadataCategory,
    string MetadataCreator,
    string MetadataComment,
    string MetadataSummary,
    string MetadataFormat,
    bool IsFavorite,
    string? WaveformCacheKey,
    string Status,
    string? LastError,
    bool RootAvailable = true)
{
    public string DirectoryLabel => System.IO.Path.GetFileName(Directory) is { Length: > 0 } name ? name : Directory;
    public string DurationText => TimeFormatting.Format(DurationSeconds);
    // A disconnected drive makes its files temporarily unreachable without
    // touching their indexed record, so both conditions decide availability.
    public bool IsAvailable => RootAvailable && string.Equals(Status, FileStatus.Available, StringComparison.Ordinal);
    public bool IsRootOffline => !RootAvailable && string.Equals(Status, FileStatus.Available, StringComparison.Ordinal);
    public string ExtensionLabel => Extension.TrimStart('.').ToUpperInvariant();
}

public sealed record AudioMetadata(
    long RootId,
    string Path,
    string FileName,
    string Extension,
    string Directory,
    double DurationSeconds,
    int SampleRate,
    int Channels,
    long SizeBytes,
    long LastWriteUtcTicks,
    string Keywords,
    string MetadataTitle,
    string MetadataDescription,
    string MetadataKeywords,
    string MetadataCategory,
    string MetadataCreator,
    string MetadataComment,
    string MetadataSummary,
    string MetadataFormat,
    string Status,
    string? LastError,
    string ScanGeneration,
    int MetadataIndexVersion = LibraryIndexer.MetadataIndexVersion);

public sealed record EmbeddedAudioMetadata(
    string Title,
    string Description,
    string Keywords,
    string Category,
    string Creator,
    string Comment,
    string SearchText,
    string Summary,
    string Format)
{
    public static EmbeddedAudioMetadata Empty { get; } = new(
        string.Empty, string.Empty, string.Empty, string.Empty, string.Empty,
        string.Empty, string.Empty, string.Empty, string.Empty);
}

public sealed record LibraryStats(long AvailableFiles, long MissingFiles, long ErrorFiles);

public sealed record IndexedFileSignature(
    string Path,
    long SizeBytes,
    long LastWriteUtcTicks,
    string Status,
    int MetadataIndexVersion,
    bool HasErrorNote = false);

public sealed record IndexProgress(
    long RootId,
    string RootPath,
    long Discovered,
    long Indexed,
    long Errors,
    bool IsComplete,
    string? CurrentPath = null,
    long? Total = null,
    string Phase = "VALIDATING PATHS");

public static class FileStatus
{
    public const string Available = "available";
    public const string Missing = "missing";
    public const string Error = "error";
}

public static class TimeFormatting
{
    public static string Format(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds < 0)
            seconds = 0;

        var time = TimeSpan.FromSeconds(seconds);
        return time.TotalHours >= 1
            ? string.Create(CultureInfo.InvariantCulture, $"{(int)time.TotalHours:00}:{time.Minutes:00}:{time.Seconds:00}.{time.Milliseconds:000}")
            : string.Create(CultureInfo.InvariantCulture, $"{time.Minutes:00}:{time.Seconds:00}.{time.Milliseconds:000}");
    }
}
