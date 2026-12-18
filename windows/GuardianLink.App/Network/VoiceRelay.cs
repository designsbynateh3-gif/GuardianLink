using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using NAudio.Wave;

namespace GuardianLink.App.Network
{
    public class VoiceRelay : IDisposable
    {
        private TcpListener? _listener;
        private CancellationTokenSource? _cts;
        private WaveOutEvent? _waveOut;
        private BufferedWaveProvider? _waveProvider;
        private Task? _listenTask;

        public int Port { get; }
        public bool IsListening => _listener != null;

        public VoiceRelay(int port = 58744)
        {
            Port = port;
        }

        public void Start()
        {
            try
            {
                _cts = new CancellationTokenSource();
                _listener = new TcpListener(IPAddress.Any, Port);
                _listener.Start();

                _waveProvider = new BufferedWaveProvider(new WaveFormat(16000, 16, 1));
                _waveProvider.BufferDuration = TimeSpan.FromSeconds(5);
                _waveProvider.DiscardOnBufferOverflow = true;

                _waveOut = new WaveOutEvent();
                _waveOut.Init(_waveProvider);
                _waveOut.Volume = 1.0f;
                _waveOut.Play();

                _listenTask = Task.Run(() => AcceptClients(_cts.Token));
            }
            catch (Exception ex)
            {
                Storage.ActivityLogger.Log("MonitoringGap", $"Voice relay failed to start: {ex.Message}");
            }
        }

        public void Stop()
        {
            try
            {
                _cts?.Cancel();
                _listener?.Stop();
                _waveOut?.Stop();
                _waveOut?.Dispose();
                _waveProvider = null;
            }
            catch { }
        }

        public void Dispose() => Stop();

        private void AcceptClients(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested && _listener != null)
            {
                try
                {
                    var client = _listener.AcceptTcpClient();
                    Task.Run(() => HandleVoiceClient(client, ct));
                }
                catch (SocketException) { break; }
                catch { }
            }
        }

        private void HandleVoiceClient(TcpClient client, CancellationToken ct)
        {
            try
            {
                using (client)
                using (var stream = client.GetStream())
                {
                    var buffer = new byte[4096];
                    while (!ct.IsCancellationRequested && client.Connected)
                    {
                        int read = stream.Read(buffer, 0, buffer.Length);
                        if (read <= 0) break;

                        if (_waveProvider != null)
                        {
                            _waveProvider.AddSamples(buffer, 0, read);
                        }
                    }
                }
            }
            catch { }
        }
    }
}
