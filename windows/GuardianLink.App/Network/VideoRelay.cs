using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using GuardianLink.App.UI;

namespace GuardianLink.App.Network
{
    public class VideoRelay : IDisposable
    {
        private TcpListener? _listener;
        private CancellationTokenSource? _cts;
        private Task? _listenTask;
        private VideoBubbleForm? _bubbleForm;

        public int Port { get; }
        public static byte[]? LastReceivedFrame { get; private set; }
        public static bool IsActive { get; private set; }

        // Only one relay is created per process (tray app or service), so a static handle lets
        // other components (e.g. the lock screen) raise the bubble above themselves.
        public static VideoRelay? Instance { get; private set; }

        public VideoRelay(int port = 58745)
        {
            Port = port;
            Instance = this;
        }

        public void Start()
        {
            try
            {
                _cts = new CancellationTokenSource();
                _listener = new TcpListener(IPAddress.Any, Port);
                _listener.Start();
                _listenTask = Task.Run(() => AcceptClients(_cts.Token));
            }
            catch (Exception ex)
            {
                Storage.ActivityLogger.Log("MonitoringGap", $"Video relay failed to start: {ex.Message}");
            }
        }

        public void Stop()
        {
            try
            {
                _cts?.Cancel();
                _listener?.Stop();
                IsActive = false;
                CloseBubbleForm();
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
                    IsActive = true;
                    OpenBubbleForm();
                    Task.Run(() => HandleVideoClient(client, ct));
                }
                catch (SocketException) { break; }
                catch { }
            }
        }

        private void HandleVideoClient(TcpClient client, CancellationToken ct)
        {
            try
            {
                using (client)
                using (var stream = client.GetStream())
                using (var br = new BinaryReader(stream))
                {
                    while (!ct.IsCancellationRequested && client.Connected)
                    {
                        // Read 4-byte length prefix (big-endian)
                        byte[] lenBytes = br.ReadBytes(4);
                        if (lenBytes.Length < 4) break;

                        if (BitConverter.IsLittleEndian)
                            Array.Reverse(lenBytes);

                        int length = BitConverter.ToInt32(lenBytes, 0);
                        if (length <= 0 || length > 10 * 1024 * 1024) break;

                        byte[] frameData = br.ReadBytes(length);
                        if (frameData.Length < length) break;

                        LastReceivedFrame = frameData;
                    }
                }
            }
            catch { }
            finally
            {
                IsActive = false;
                CloseBubbleForm();
            }
        }

        private void OpenBubbleForm()
        {
            try
            {
                if (_bubbleForm == null || _bubbleForm.IsDisposed)
                {
                    // The bubble is a WinForms control, so it needs its own STA thread with a
                    // message pump (same pattern as MessageForm.ShowPopup). Creating it on the
                    // relay's threadpool thread would leave it without a pump and misbehave.
                    var thread = new Thread(() =>
                    {
                        _bubbleForm = new VideoBubbleForm();
                        _bubbleForm.FormClosed += (_, _) => _bubbleForm = null;
                        Application.Run(_bubbleForm);
                    });
                    thread.SetApartmentState(ApartmentState.STA);
                    thread.IsBackground = true;
                    thread.Start();
                }
            }
            catch { }
        }

        private void CloseBubbleForm()
        {
            try
            {
                if (_bubbleForm != null && !_bubbleForm.IsDisposed)
                {
                    _bubbleForm.Invoke(new Action(() => _bubbleForm.Close()));
                }
            }
            catch { }
        }

        /// <summary>
        /// Re-raises the video bubble above the full-screen lock when a call is already in
        /// progress and the lock is shown. Marshal to the bubble's own message pump thread.
        /// </summary>
        public static void RaiseBubbleAboveLock()
        {
            var relay = Instance;
            if (relay == null) return;
            var bubble = relay._bubbleForm;
            if (bubble == null || bubble.IsDisposed) return;
            try
            {
                bubble.BeginInvoke(new Action(() =>
                {
                    bubble.TopMost = true;
                    bubble.BringToFront();
                    bubble.Activate();
                }));
            }
            catch { }
        }
    }
}
