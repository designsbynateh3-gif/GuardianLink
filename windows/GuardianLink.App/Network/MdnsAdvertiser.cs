using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using GuardianLink.App.Security;

namespace GuardianLink.App.Network
{
    /// <summary>
    /// Minimal DNS-SD / mDNS responder (RFC 6762 / RFC 6763) that advertises this computer as
    /// "_guardianlink._tcp.local." on the local network. This is what makes the Android app's
    /// NSD auto-discovery ("GuardianLink detected at ...") actually find the PC. Previously the
    /// Android side listened for this service but nothing on Windows ever advertised it, so
    /// auto-discovery was dead on arrival and pairing had to be done by typing the IP manually.
    ///
    /// It answers PTR (service discovery), SRV/TXT (instance resolution) and A (host) queries
    /// for our service/host names, unicast back to the querier. No library needed.
    /// </summary>
    public class MdnsAdvertiser : IDisposable
    {
        private const string ServiceType = "_guardianlink._tcp.local.";
        private const string InstanceName = "GuardianLinkPC._guardianlink._tcp.local.";
        private const string HostName = "guardianlinkpc.local.";
        private const ushort MdnsPort = 5353;
        private const uint Ttl = 120;

        private readonly int _servicePort;
        private UdpClient? _udp;
        private CancellationTokenSource? _cts;
        private Task? _listenTask;

        public MdnsAdvertiser(int servicePort = 58743)
        {
            _servicePort = servicePort;
        }

        public bool IsRunning => _udp != null;

        public void Start()
        {
            try
            {
                if (_udp != null) return;
                _cts = new CancellationTokenSource();

                _udp = new UdpClient();
                _udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                _udp.Client.Bind(new IPEndPoint(IPAddress.Any, MdnsPort));
                _udp.JoinMulticastGroup(IPAddress.Parse("224.0.0.251"));

                _listenTask = Task.Run(() => Listen(_cts.Token));
            }
            catch (Exception ex)
            {
                _udp = null;
                Storage.ActivityLogger.Log("MonitoringGap", $"mDNS advertiser could not start: {ex.Message}");
            }
        }

        public void Stop()
        {
            try
            {
                _cts?.Cancel();
                _udp?.Close();
                _udp = null;
            }
            catch { }
        }

        public void Dispose() => Stop();

        private async Task Listen(CancellationToken ct)
        {
            var localIp = IPAddress.TryParse(QRPairingHelper.GetLocalIpAddress(), out var parsed)
                ? parsed
                : IPAddress.Loopback;

            while (!ct.IsCancellationRequested && _udp != null)
            {
                try
                {
                    var result = await _udp.ReceiveAsync(ct).ConfigureAwait(false);
                    if (result.Buffer.Length < 12) continue;

                    var response = BuildResponse(result.Buffer, localIp);
                    if (response != null && _udp != null)
                    {
                        await _udp.SendAsync(response, response.Length, result.RemoteEndPoint).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) { break; }
                catch (SocketException) { }
                catch { }
            }
        }

        private byte[]? BuildResponse(byte[] query, IPAddress localIp)
        {
            int qdcount = (query[4] << 8) | query[5];
            if (qdcount == 0) return null;

            var questions = new List<(string name, ushort qtype, ushort qclass)>();
            int offset = 12;
            try
            {
                for (int i = 0; i < qdcount; i++)
                {
                    string name = DecodeName(query, ref offset);
                    ushort qtype = (ushort)((query[offset] << 8) | query[offset + 1]);
                    ushort qclass = (ushort)((query[offset + 2] << 8) | query[offset + 3]);
                    offset += 4;
                    questions.Add((name, qtype, qclass));
                }
            }
            catch { return null; }

            var answers = new List<byte[]>();
            foreach (var (name, qtype, qclass) in questions)
            {
                bool anyClass = (qclass & 0x7FFF) == 0x0001 || qclass == 0xFFFF;
                if (!anyClass) continue;

                if (string.Equals(name, ServiceType, StringComparison.OrdinalIgnoreCase) &&
                    (qtype == 12 /* PTR */ || qtype == 255 /* ANY */))
                {
                    answers.Add(BuildPtrAnswer());
                    answers.Add(BuildSrvAnswer());
                    answers.Add(BuildTxtAnswer());
                }
                else if (string.Equals(name, InstanceName, StringComparison.OrdinalIgnoreCase) &&
                         (qtype == 33 /* SRV */ || qtype == 16 /* TXT */ || qtype == 255))
                {
                    answers.Add(BuildSrvAnswer());
                    answers.Add(BuildTxtAnswer());
                }
                else if (string.Equals(name, HostName, StringComparison.OrdinalIgnoreCase) &&
                         (qtype == 1 /* A */ || qtype == 255))
                {
                    answers.Add(BuildAAnswer(localIp));
                }
            }

            if (answers.Count == 0) return null;

            using var ms = new MemoryStream();
            var bw = new BinaryWriter(ms);

            // Header: ID echoed, QR+AA response flags, QDCOUNT, ANCOUNT, NSCOUNT=0, ARCOUNT=0
            WriteU16(bw, (ushort)((query[0] << 8) | query[1]));
            WriteU16(bw, 0x8400);
            WriteU16(bw, (ushort)questions.Count);
            WriteU16(bw, (ushort)answers.Count);
            WriteU16(bw, 0);
            WriteU16(bw, 0);

            // Echo the raw question section so compression pointers (0xC00C) resolve.
            ms.Write(query, 12, offset - 12);

            foreach (var answer in answers)
                ms.Write(answer, 0, answer.Length);

            return ms.ToArray();
        }

        private byte[] BuildPtrAnswer()
        {
            var rdata = EncodeNameWithSuffixPointer(InstanceName);
            using var ms = new MemoryStream();
            var bw = new BinaryWriter(ms);
            bw.Write((byte)0xC0); bw.Write((byte)0x0C);          // NAME -> pointer to question
            WriteU16(bw, 12);                                    // PTR
            WriteU16(bw, 1);                                     // IN
            WriteU32(bw, Ttl);
            WriteU16(bw, (ushort)rdata.Length);
            ms.Write(rdata, 0, rdata.Length);
            return ms.ToArray();
        }

        private byte[] BuildSrvAnswer()
        {
            var name = EncodeNameWithSuffixPointer(InstanceName);
            var target = EncodeName(HostName);
            using var ms = new MemoryStream();
            var bw = new BinaryWriter(ms);
            ms.Write(name, 0, name.Length);
            WriteU16(bw, 33);                                    // SRV
            WriteU16(bw, 1);                                     // IN
            WriteU32(bw, Ttl);
            WriteU16(bw, (ushort)(6 + target.Length));           // RDLENGTH
            WriteU16(bw, 0);                                     // priority
            WriteU16(bw, 0);                                     // weight
            WriteU16(bw, (ushort)_servicePort);                  // port
            ms.Write(target, 0, target.Length);
            return ms.ToArray();
        }

        private byte[] BuildTxtAnswer()
        {
            var name = EncodeNameWithSuffixPointer(InstanceName);
            using var ms = new MemoryStream();
            var bw = new BinaryWriter(ms);
            ms.Write(name, 0, name.Length);
            WriteU16(bw, 16);                                    // TXT
            WriteU16(bw, 1);                                     // IN
            WriteU32(bw, Ttl);
            WriteU16(bw, 1);                                     // RDLENGTH = single empty string
            bw.Write((byte)0);
            return ms.ToArray();
        }

        private byte[] BuildAAnswer(IPAddress ip)
        {
            var name = EncodeName(HostName);
            var addr = ip.GetAddressBytes();
            using var ms = new MemoryStream();
            var bw = new BinaryWriter(ms);
            ms.Write(name, 0, name.Length);
            WriteU16(bw, 1);                                     // A
            WriteU16(bw, 1);                                     // IN
            WriteU32(bw, Ttl);
            WriteU16(bw, (ushort)addr.Length);
            ms.Write(addr, 0, addr.Length);
            return ms.ToArray();
        }

        private static byte[] EncodeName(string name)
        {
            using var ms = new MemoryStream();
            foreach (var label in name.TrimEnd('.').Split('.'))
            {
                var bytes = Encoding.ASCII.GetBytes(label);
                if (bytes.Length == 0 || bytes.Length > 63) continue;
                ms.WriteByte((byte)bytes.Length);
                ms.Write(bytes, 0, bytes.Length);
            }
            ms.WriteByte(0);
            return ms.ToArray();
        }

        /// <summary>Encodes a full instance name as its leading labels plus a compression
        /// pointer (0xC00C) to the service type that sits at offset 12 in the response.</summary>
        private static byte[] EncodeNameWithSuffixPointer(string fullName)
        {
            var parts = fullName.TrimEnd('.').Split('.');
            // parts = [instance, _guardianlink, _tcp, local] — pointer covers the last 3 labels.
            using var ms = new MemoryStream();
            for (int i = 0; i < parts.Length - 3; i++)
            {
                var bytes = Encoding.ASCII.GetBytes(parts[i]);
                if (bytes.Length == 0 || bytes.Length > 63) continue;
                ms.WriteByte((byte)bytes.Length);
                ms.Write(bytes, 0, bytes.Length);
            }
            ms.WriteByte(0xC0);
            ms.WriteByte(0x0C);
            return ms.ToArray();
        }

        private static string DecodeName(byte[] msg, ref int offset)
        {
            var labels = new List<string>();
            int cursor = offset;
            bool jumped = false;
            while (cursor < msg.Length)
            {
                int len = msg[cursor];
                if (len == 0)
                {
                    // Terminal root label — offset advances past it only when the name
                    // wasn't reached via a compression pointer.
                    if (!jumped) offset = cursor + 1;
                    return string.Join(".", labels) + ".";
                }
                if ((len & 0xC0) == 0xC0)
                {
                    if (cursor + 1 >= msg.Length) throw new InvalidDataException();
                    int ptr = ((len & 0x3F) << 8) | msg[cursor + 1];
                    if (!jumped)
                    {
                        offset = cursor + 2;
                        jumped = true;
                    }
                    cursor = ptr;
                    continue;
                }
                if (cursor + 1 + len > msg.Length) throw new InvalidDataException();
                labels.Add(Encoding.ASCII.GetString(msg, cursor + 1, len));
                cursor += 1 + len;
            }
            throw new InvalidDataException("Truncated DNS name");
        }

        private static void WriteU16(BinaryWriter bw, ushort value)
        {
            bw.Write((byte)(value >> 8));
            bw.Write((byte)value);
        }

        private static void WriteU32(BinaryWriter bw, uint value)
        {
            bw.Write((byte)(value >> 24));
            bw.Write((byte)(value >> 16));
            bw.Write((byte)(value >> 8));
            bw.Write((byte)value);
        }
    }
}
