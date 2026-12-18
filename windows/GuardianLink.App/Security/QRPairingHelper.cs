using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace GuardianLink.App.Security
{
    public class QRPairingPayload
    {
        public string DeviceName { get; set; } = Environment.MachineName;
        public string IpAddress { get; set; } = "";
        public int Port { get; set; } = 58743;
        public string PairingCode { get; set; } = "";
    }

    public static class QRPairingHelper
    {
        public static string GetLocalIpAddress()
        {
            try
            {
                foreach (var ip in Dns.GetHostAddresses(Dns.GetHostName()))
                {
                    if (ip.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ip))
                    {
                        return ip.ToString();
                    }
                }
            }
            catch
            {
                // Fallback
            }
            return "127.0.0.1";
        }

        public static string BuildPayloadJson(string pairingCode)
        {
            var payload = new QRPairingPayload
            {
                DeviceName = Environment.MachineName,
                IpAddress = GetLocalIpAddress(),
                Port = 58743,
                PairingCode = pairingCode
            };

            return JsonSerializer.Serialize(payload);
        }

        public static Bitmap GenerateQRBitmap(string content, int width = 250, int height = 250)
        {
            // Real QR code (QRCoder), scannable by the Android app's ML Kit barcode reader.
            // The old version here drew a fake hash-based grid that no scanner could read.
            // QRCoder's GetGraphic renders at a fixed pixels-per-module; the requested width/height
            // was previously ignored, so the bitmap came out small and cramped once the PictureBox's
            // Zoom mode shrank it. We now upscale to the requested pixel size with high-quality
            // interpolation so the QR is crisp and reliably scannable at any window size.
            using var generator = new QRCoder.QRCodeGenerator();
            var data = generator.CreateQrCode(content, QRCoder.QRCodeGenerator.ECCLevel.M);
            using var qr = new QRCoder.QRCode(data);
            var dark = Color.FromArgb(20, 30, 55);
            using var raw = qr.GetGraphic(6, dark, Color.White, drawQuietZones: true);

            if (raw.Width == width && raw.Height == height)
                return new Bitmap(raw);

            var target = new Bitmap(width, height);
            using (var g = Graphics.FromImage(target))
            {
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.HighQuality;
                g.Clear(Color.White);
                g.DrawImage(raw, 0, 0, width, height);
            }
            return target;
        }
    }
}
