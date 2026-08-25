using System.Text.Json;
using System.Windows;
using SplitSfx.Audio;
using SplitSfx.Core;

namespace SplitSfx.App;

public sealed class AudioDragService
{
    public const string DataFormat = "P1Z.SPLITSFX.SELECTION.V1";
    private readonly VegasBridgeClient _bridge = new();
    private readonly CroppedAudioCache _croppedAudio;

    public AudioDragService(CroppedAudioCache croppedAudio) => _croppedAudio = croppedAudio;

    public async Task<BridgeResult> BeginDragAsync(
        DependencyObject source,
        AudioFileRecord file,
        double start,
        double end,
        bool hasSelection,
        CancellationToken cancellationToken = default)
    {
        var effectiveStart = hasSelection ? start : 0;
        var effectiveEnd = hasSelection ? end : file.DurationSeconds;
        using var cropped = hasSelection
            ? await _croppedAudio.GetOrCreateAsync(
                file.Path, effectiveStart, effectiveEnd, cancellationToken).ConfigureAwait(true)
            : null;
        cancellationToken.ThrowIfCancellationRequested();
        var data = CreateDragData(
            file.Path, effectiveStart, effectiveEnd, hasSelection, cropped?.Path);

        var label = $"▣ {(hasSelection ? "WAV" : file.ExtensionLabel)}  {Math.Max(0, effectiveEnd - effectiveStart):0.000}s";
        var badge = new DragBadgeWindow(label);
        var cancelled = false;
        QueryContinueDragEventHandler? cancellationHandler = (_, args) =>
        {
            if (args.EscapePressed)
                cancelled = true;
        };
        var dragElement = source as UIElement;
        if (dragElement is not null)
            dragElement.QueryContinueDrag += cancellationHandler;
        using var minimizeRegistration = dragElement is not null
            ? NativeWindow.MinimizeWhenDragStarts(dragElement)
            : null;
        badge.Start();
        DragDropEffects effect;
        try
        {
            effect = DragDrop.DoDragDrop(source, data, hasSelection ? DragDropEffects.Copy : DragDropEffects.Copy | DragDropEffects.Link);
        }
        finally
        {
            badge.Finish();
            badge.Close();
            if (dragElement is not null)
                dragElement.QueryContinueDrag -= cancellationHandler;
        }

        await Task.Yield();
        if (cancelled)
            return new BridgeResult(false, "DRAG CANCELLED");
        if (hasSelection)
        {
            return effect == DragDropEffects.None
                ? new BridgeResult(false, "CROPPED WAV READY  DRAG CANCELLED OR TARGET REJECTED IT")
                : new BridgeResult(true, cropped!.CacheHit ? "CACHED CROPPED WAV DROPPED" : "CROPPED WAV DROPPED");
        }
        if (!NativeWindow.IsVegasAtCursor())
            return effect == DragDropEffects.None
                ? new BridgeResult(false, "DRAG CANCELLED OR TARGET DOES NOT ACCEPT SPLITSFX SELECTIONS")
                : new BridgeResult(true, "SOURCE DROPPED");

        if (!hasSelection && effect != DragDropEffects.None)
            return new BridgeResult(true, "FULL SOURCE DROPPED INTO VEGAS");

        return await _bridge.InsertAsync(file.Path, effectiveStart, effectiveEnd).ConfigureAwait(true);
    }

    internal static DataObject CreateDragData(
        string path,
        double start,
        double end,
        bool hasSelection,
        string? croppedFilePath = null)
    {
        var descriptor = new SelectionDescriptor(path, start, end);
        var data = new DataObject();
        data.SetData(DataFormat, JsonSerializer.Serialize(descriptor));
        data.SetData(DataFormats.UnicodeText, $"SPLITSFX|{path}|{start:R}|{end:R}");
        if (!hasSelection || !string.IsNullOrWhiteSpace(croppedFilePath))
            data.SetData(DataFormats.FileDrop, new[] { croppedFilePath ?? path });
        return data;
    }

    private sealed record SelectionDescriptor(string SourcePath, double SelectionStartSeconds, double SelectionEndSeconds);
}
