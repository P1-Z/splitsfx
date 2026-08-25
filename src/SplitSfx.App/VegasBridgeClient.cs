using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace SplitSfx.App;

public sealed class VegasBridgeClient
{
    public const string PipeName = "P1Z.SplitSfx.VegasBridge.v1";

    public async Task<BridgeResult> InsertAsync(string sourcePath, double selectionStart, double selectionEnd, CancellationToken cancellationToken = default)
    {
        try
        {
            await using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromMilliseconds(1200));
            await pipe.ConnectAsync(timeout.Token).ConfigureAwait(false);
            var request = new BridgeRequest(sourcePath, selectionStart, selectionEnd, "cursor");
            var json = JsonSerializer.Serialize(request);
            await using var writer = new StreamWriter(pipe, new UTF8Encoding(false), 4096, leaveOpen: true) { AutoFlush = true };
            using var reader = new StreamReader(pipe, Encoding.UTF8, false, 4096, leaveOpen: true);
            await writer.WriteLineAsync(json.AsMemory(), timeout.Token).ConfigureAwait(false);
            var responseLine = await reader.ReadLineAsync(timeout.Token).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(responseLine))
                return new BridgeResult(false, "VEGAS bridge returned no response.");
            var response = JsonSerializer.Deserialize<BridgeResponse>(responseLine);
            return new BridgeResult(response?.Ok == true, response?.Message ?? "Unknown VEGAS bridge response.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new BridgeResult(false, "VEGAS bridge unavailable. Start VEGAS Pro after installing the bridge.");
        }
        catch (Exception exception)
        {
            return new BridgeResult(false, exception.Message);
        }
    }

    private sealed record BridgeRequest(string SourcePath, double SelectionStartSeconds, double SelectionEndSeconds, string InsertionMode);
    private sealed record BridgeResponse(bool Ok, string Message);
}

public sealed record BridgeResult(bool Success, string Message);
