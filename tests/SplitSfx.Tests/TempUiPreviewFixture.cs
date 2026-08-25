using SplitSfx.Core;
using Xunit.Abstractions;

namespace SplitSfx.Tests;

// Temporary: builds an isolated library so the UI can be launched and looked at.
public sealed class TempUiPreviewFixture(ITestOutputHelper output)
{
    [Fact]
    public async Task Build()
    {
        var root = Path.Combine(Path.GetTempPath(), "SplitSfx.UiPreview");
        var media = Path.Combine(root, "SFX Library");
        var data = Path.Combine(root, "data");
        if (Directory.Exists(root))
            Directory.Delete(root, recursive: true);

        var packs = new[]
        {
            ("Impacts", new[] { "metal_hit_heavy", "concrete_slam", "wood_crack", "glass_shatter_large" }),
            ("Foley", new[] { "cloth_movement_soft", "footstep_gravel_01", "footstep_gravel_02", "door_creak_slow" }),
            ("Ambience", new[] { "room_tone_studio", "wind_desert_night", "rain_on_window" }),
            ("Gore", new[] { "blood_splatter_wet", "flesh_tear_slow", "bone_break_sharp" })
        };
        foreach (var (pack, names) in packs)
        {
            for (var index = 0; index < names.Length; index++)
            {
                TestAudio.WriteSineWave(
                    Path.Combine(media, pack, names[index] + ".wav"),
                    0.6 + index * 0.9,
                    frequency: 120 + index * 90);
            }
        }

        var paths = new AppPaths(data);
        paths.EnsureCreated();
        var database = new LibraryDatabase(paths.DatabasePath);
        await database.InitializeAsync();
        await using (var indexer = new LibraryIndexer(database))
        {
            await indexer.StartAsync();
            await indexer.AddRootAsync(media);
        }
        var indexed = await database.SearchAsync(string.Empty, null);
        foreach (var favorite in indexed.Take(2))
            await database.SetFavoriteAsync(favorite.Id, true);
        output.WriteLine($"PREVIEW DATA ROOT: {data}");
        output.WriteLine($"PREVIEW FILES: {indexed.Count}");
    }
}
