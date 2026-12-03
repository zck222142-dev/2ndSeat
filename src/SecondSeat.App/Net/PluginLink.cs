using System;
using System.Globalization;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SecondSeat.Core;

namespace SecondSeat.Net
{
    /// <summary>
    /// Talks to the 2nd|Seat game plugin on 127.0.0.1:47811 (same PC only).
    /// Receives truck state, sends drive commands. Reconnects by itself.
    /// </summary>
    public sealed class PluginLink : IDisposable
    {
        public const int Port = 47811;

        public event Action<TruckState> StateReceived;
        public event Action<string> Notice;          // watchdog trips, connect / disconnect
        public bool Connected => _writer != null;
        public TruckState Latest { get; private set; }
        public string PluginVersion { get; private set; }   // from the plugin's hello

        private readonly CancellationTokenSource _cts = new CancellationTokenSource();
        private readonly object _sendLock = new object();
        private StreamWriter _writer;

        private static readonly JsonSerializerOptions Json = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
        };

        public void Start() => _ = RunLoop(_cts.Token);

        private async Task RunLoop(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    using var tcp = new TcpClient { NoDelay = true };
                    await tcp.ConnectAsync("127.0.0.1", Port, ct);
                    using var stream = tcp.GetStream();
                    using var reader = new StreamReader(stream, Encoding.UTF8);
                    lock (_sendLock) _writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
                    Notice?.Invoke("Connected to the game.");

                    string line;
                    while (!ct.IsCancellationRequested && (line = await reader.ReadLineAsync(ct)) != null)
                        Handle(line);
                }
                catch (OperationCanceledException) { break; }
                catch (Exception) { /* game not running yet, or it closed */ }

                if (_writer != null)
                {
                    lock (_sendLock) _writer = null;
                    Notice?.Invoke("Lost the game. Waiting for it...");
                }
                try { await Task.Delay(1000, ct); } catch (OperationCanceledException) { break; }
            }
        }

        private void Handle(string line)
        {
            using var doc = JsonDocument.Parse(line);
            var type = doc.RootElement.TryGetProperty("type", out var t) ? t.GetString() : null;
            switch (type)
            {
                case "state":
                    var s = doc.RootElement.Deserialize<TruckState>(Json);
                    s.ReceivedUtc = DateTime.UtcNow;
                    Latest = s;
                    StateReceived?.Invoke(s);
                    break;
                case "watchdog":
                    Notice?.Invoke("Game plugin let go of the wheel: commands stopped arriving in time.");
                    break;
                case "hello":
                    PluginVersion = doc.RootElement.TryGetProperty("version", out var pv) ? pv.GetString() : null;
                    Notice?.Invoke("Game plugin: " + line);
                    break;
            }
        }

        public void Drive(DriveCommand c)
        {
            Send(string.Format(CultureInfo.InvariantCulture,
                "{{\"type\":\"drive\",\"steer\":{0:0.0000},\"throttle\":{1:0.000},\"brake\":{2:0.000}}}",
                c.Steer, c.Throttle, c.Brake));
        }

        public void Release() => Send("{\"type\":\"release\"}");

        /// <summary>Arm the plugin. It only accepts this while the game window is in front.</summary>
        public void Engage() => Send("{\"type\":\"engage\"}");

        /// <summary>How the player's controls want steering: relative (wheel speed) or absolute, and the sign.</summary>
        public void Configure(bool steerRelative, float steerSign) =>
            Send(string.Format(CultureInfo.InvariantCulture, "{{\"type\":\"config\",\"steerRelative\":{0},\"steerSign\":{1}}}",
                steerRelative ? 1 : 0, steerSign < 0 ? -1 : 1));

        private void Send(string line)
        {
            lock (_sendLock)
            {
                try { _writer?.WriteLine(line); }
                catch (Exception) { _writer = null; }
            }
        }

        public void Dispose()
        {
            Release();
            _cts.Cancel();
        }
    }
}
