using System;
using System.Collections;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using ScriptPortal.Vegas;

namespace SplitSfx.VegasBridge
{
    public sealed class SplitSfxBridgeModule : ICustomCommandModule
    {
        private const string PipeName = "P1Z.SplitSfx.VegasBridge.v1";
        private Vegas _vegas;
        private SynchronizationContext _uiContext;
        private CancellationTokenSource _shutdown;
        private Task _serverTask;

        public void InitializeModule(Vegas vegas)
        {
            BridgeLog.Write("InitializeModule entered");
            _vegas = vegas ?? throw new ArgumentNullException("vegas");
            _uiContext = SynchronizationContext.Current;
            if (_uiContext == null)
            {
                _uiContext = new WindowsFormsSynchronizationContext();
                SynchronizationContext.SetSynchronizationContext(_uiContext);
            }
            _shutdown = new CancellationTokenSource();
            _serverTask = Task.Run(() => RunServerAsync(_shutdown.Token));
            BridgeLog.Write("Named-pipe server scheduled");
        }

        public ICollection GetCustomCommands()
        {
            var status = new CustomCommand(CommandCategory.Tools, "P1ZSplitSfxBridgeStatus");
            status.DisplayName = "SPLITSFX Bridge Status";
            status.MenuItemName = "SPLITSFX Bridge Status";
            status.Invoked += ShowStatus;
            return new CustomCommand[] { status };
        }

        private void ShowStatus(object sender, EventArgs args)
        {
            MessageBox.Show(
                "SPLITSFX bridge is running.\n\nSelection drops insert at the current VEGAS timeline cursor and use the selected audio track when possible.",
                "P1Z.SPLITSFX",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
        }

        private async Task RunServerAsync(CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    using (var pipe = new NamedPipeServerStream(
                        PipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous, 4096, 4096))
                    {
                        await pipe.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
                        using (var reader = new StreamReader(pipe, Encoding.UTF8, false, 4096, true))
                        using (var writer = new StreamWriter(pipe, new UTF8Encoding(false), 4096, true) { AutoFlush = true })
                        {
                            var line = await reader.ReadLineAsync().ConfigureAwait(false);
                            BridgeResponse response;
                            try
                            {
                                var request = Deserialize<BridgeRequest>(line);
                                Validate(request);
                                response = await InvokeOnVegasThreadAsync(request).ConfigureAwait(false);
                            }
                            catch (Exception exception)
                            {
                                response = new BridgeResponse { Ok = false, Message = SingleLine(exception.Message) };
                            }
                            await writer.WriteLineAsync(Serialize(response)).ConfigureAwait(false);
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (IOException)
                {
                    await Task.Delay(100, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    BridgeLog.Write("Named-pipe server iteration failed: " + exception);
                    await Task.Delay(500, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        private Task<BridgeResponse> InvokeOnVegasThreadAsync(BridgeRequest request)
        {
            var completion = new TaskCompletionSource<BridgeResponse>();
            _uiContext.Post(_ =>
            {
                try
                {
                    completion.SetResult(InsertSelection(request));
                }
                catch (Exception exception)
                {
                    completion.SetResult(new BridgeResponse { Ok = false, Message = SingleLine(exception.Message) });
                }
            }, null);
            return completion.Task;
        }

        private BridgeResponse InsertSelection(BridgeRequest request)
        {
            var project = _vegas.Project;
            if (project == null)
                throw new InvalidOperationException("No VEGAS project is open.");

            var lengthSeconds = request.SelectionEndSeconds - request.SelectionStartSeconds;
            var eventLength = Timecode.FromSeconds(lengthSeconds);
            var insertionPosition = _vegas.Transport.CursorPosition;
            var media = Media.CreateInstance(project, request.SourcePath);
            AudioStream audioStream = null;
            foreach (var stream in media.Streams)
            {
                audioStream = stream as AudioStream;
                if (audioStream != null)
                    break;
            }
            if (audioStream == null)
                throw new InvalidOperationException("VEGAS found no audio stream in the source file.");

            AudioTrack selectedTrack = null;
            AudioTrack firstAudioTrack = null;
            foreach (var track in project.Tracks)
            {
                var audioTrack = track as AudioTrack;
                if (audioTrack == null)
                    continue;
                if (firstAudioTrack == null)
                    firstAudioTrack = audioTrack;
                if (audioTrack.Selected)
                {
                    selectedTrack = audioTrack;
                    break;
                }
            }
            var destination = selectedTrack ?? firstAudioTrack ?? project.AddAudioTrack();
            var audioEvent = destination.AddAudioEvent(insertionPosition, eventLength);
            audioEvent.Name = Path.GetFileNameWithoutExtension(request.SourcePath);
            audioEvent.Loop = false;
            audioEvent.Selected = true;
            var take = audioEvent.AddTake(audioStream, true, Path.GetFileName(request.SourcePath));
            take.Offset = Timecode.FromSeconds(request.SelectionStartSeconds);

            _vegas.Transport.CursorPosition = insertionPosition + eventLength;
            _vegas.Transport.ViewCursor(false);
            return new BridgeResponse
            {
                Ok = true,
                Message = string.Format(
                    System.Globalization.CultureInfo.InvariantCulture,
                    "inserted {0:0.000}s at cursor; original source retained",
                    lengthSeconds)
            };
        }

        private static void Validate(BridgeRequest request)
        {
            if (request == null)
                throw new InvalidDataException("Invalid SPLITSFX request.");
            if (string.IsNullOrWhiteSpace(request.SourcePath) || !Path.IsPathRooted(request.SourcePath))
                throw new InvalidDataException("The source path must be absolute.");
            if (!File.Exists(request.SourcePath))
                throw new FileNotFoundException("The source file is unavailable.", request.SourcePath);
            if (double.IsNaN(request.SelectionStartSeconds) || double.IsInfinity(request.SelectionStartSeconds) || request.SelectionStartSeconds < 0)
                throw new InvalidDataException("The selection start is invalid.");
            if (double.IsNaN(request.SelectionEndSeconds) || double.IsInfinity(request.SelectionEndSeconds) || request.SelectionEndSeconds <= request.SelectionStartSeconds)
                throw new InvalidDataException("The selection end is invalid.");
        }

        private static T Deserialize<T>(string json)
        {
            if (string.IsNullOrWhiteSpace(json))
                throw new InvalidDataException("The SPLITSFX request was empty.");
            var serializer = new DataContractJsonSerializer(typeof(T));
            using (var stream = new MemoryStream(Encoding.UTF8.GetBytes(json)))
                return (T)serializer.ReadObject(stream);
        }

        private static string Serialize<T>(T value)
        {
            var serializer = new DataContractJsonSerializer(typeof(T));
            using (var stream = new MemoryStream())
            {
                serializer.WriteObject(stream, value);
                return Encoding.UTF8.GetString(stream.ToArray());
            }
        }

        private static string SingleLine(string value)
        {
            if (string.IsNullOrEmpty(value))
                return "Unknown VEGAS bridge error.";
            return value.Replace('\r', ' ').Replace('\n', ' ').Trim();
        }
    }

    [DataContract]
    internal sealed class BridgeRequest
    {
        [DataMember(Name = "SourcePath", IsRequired = true)]
        public string SourcePath { get; set; }

        [DataMember(Name = "SelectionStartSeconds", IsRequired = true)]
        public double SelectionStartSeconds { get; set; }

        [DataMember(Name = "SelectionEndSeconds", IsRequired = true)]
        public double SelectionEndSeconds { get; set; }

        [DataMember(Name = "InsertionMode", IsRequired = false)]
        public string InsertionMode { get; set; }
    }

    [DataContract]
    internal sealed class BridgeResponse
    {
        [DataMember(Name = "Ok")]
        public bool Ok { get; set; }

        [DataMember(Name = "Message")]
        public string Message { get; set; }
    }

    internal static class BridgeLog
    {
        private static readonly object Gate = new object();

        public static void Write(string message)
        {
            try
            {
                var directory = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "P1Z", "SPLITSFX", "Logs");
                Directory.CreateDirectory(directory);
                lock (Gate)
                {
                    File.AppendAllText(
                        Path.Combine(directory, "vegas-bridge.log"),
                        DateTime.UtcNow.ToString("O") + " " + message + Environment.NewLine);
                }
            }
            catch
            {
            }
        }
    }
}
