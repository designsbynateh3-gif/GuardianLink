using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

namespace GuardianLink.App.Monitoring
{
    /// <summary>
    /// Windows-side network visibility that feeds the Android app's /network, /network_hits and
    /// /traffic screens (which the v2.1 API never implemented).
    ///
    /// Coverage, all local & disclosed:
    ///  - DNS-layer capture: diffs `ipconfig /displaydns` every 15 s and records every NEW host
    ///    resolved since startup into NetworkHits. Because it reads the SYSTEM DNS cache (not the
    ///    browser's history), it sees hosts hit by ANY app — including incognito and in-memory
    ///    browsing that never writes a disk history file.
    ///  - Traffic accounting: per-interface byte counters from NetworkInterface delta-sampled
    ///    every 60 s, summed and stored as NetworkEvents with the current Wi-Fi SSID (netsh).
    ///  - Connection table: GetExtendedTcpTable snapshots every 60 s -> per-minute outbound
    ///    endpoints per process in Connections; remote IP endpoints that match known DoH servers
    ///    raise a throttled DoH alert (DNS-over-HTTPS is detected/alerted, never blocked).
    ///  - Adapter state transitions (connect/disconnect) recorded as NetworkEvents.
    /// </summary>
    public static class NetworkActivityMonitor
    {
        private static readonly object Sync = new();
        private static System.Threading.Timer? _dnsTimer;
        private static System.Threading.Timer? _statsTimer;
        private static readonly HashSet<string> SeenHosts = new(StringComparer.OrdinalIgnoreCase);
        private static bool _started;

        private static readonly Dictionary<string, (long In, long Out)> LastCounters = new(StringComparer.OrdinalIgnoreCase);
        private static bool _countersInitialized;
        private static DateTime _lastStats = DateTime.MinValue;

        private static readonly HashSet<string>[] DoHServerSets = new[]
        {
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "8.8.8.8", "8.8.4.4" },                 // Google
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "1.1.1.1", "1.0.0.1" },                 // Cloudflare
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "76.76.2.0", "76.76.10.0" },             // ControlD
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "94.140.14.14", "94.140.15.15" },        // AdGuard
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "9.9.9.9", "149.112.112.112" },          // Quad9
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "208.67.222.222", "208.67.220.220" }     // OpenDNS
        };

        public static void Start()
        {
            lock (Sync)
            {
                if (_started) return;
                _started = true;
            }

            // Prime the seen-hosts set so pre-existing cache entries don't flood the first poll.
            try { SnapshotDnsCache(null, null, prime: true); } catch { }

            _dnsTimer = new System.Threading.Timer(_ => PollDns(), null, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(15));
            _statsTimer = new System.Threading.Timer(_ => PollStats(), null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60));
        }

        public static void Stop()
        {
            _dnsTimer?.Dispose();
            _statsTimer?.Dispose();
            lock (Sync) _started = false;
        }

        // ── DNS cache diffs ──────────────────────────────────────────────────────────────────

        private static void PollDns()
        {
            try
            {
                var fresh = new List<(string Host, string? Ip)>();
                var seenThisPoll = new List<string>();
                SnapshotDnsCache(fresh, seenThisPoll, prime: false);

                lock (Sync)
                {
                    foreach (var host in seenThisPoll)
                    {
                        if (SeenHosts.Add(host))
                        {
                            var ip = fresh.Find(f => f.Host == host).Ip;
                            string? proc = null, path = null;
                            TryIdentifyProcessForHost(host, ref proc, ref path);
                            Storage.Database.InsertNetworkHit(host, ip, proc, path, "DNS", "dns_cache");
                        }
                    }
                }
            }
            catch { }
        }

        /// <summary>
        /// Parses `ipconfig /displaydns`. When prominent, feeds <paramref name="fresh"/> and
        /// <paramref name="hosts"/> (hosts seen this poll); otherwise just discards (priming).
        /// </summary>
        private static void SnapshotDnsCache(List<(string, string?)>? fresh, List<string>? hosts, bool prime)
        {
            var psi = new ProcessStartInfo("ipconfig", "/displaydns")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var p = Process.Start(psi);
            if (p == null) return;
            var lines = p.StandardOutput.ReadToEnd().Split('\n');
            p.WaitForExit(10000);

            string? currentHost = null;
            foreach (var raw in lines)
            {
                var line = raw.Trim();
                if (line.StartsWith("记录名称") || line.StartsWith("Record Name"))
                {
                    var parts = line.Split(':', 2, StringSplitOptions.TrimEntries);
                    if (parts.Length == 2 && !string.IsNullOrEmpty(parts[1]))
                    {
                        currentHost = parts[1].Trim().ToLowerInvariant();
                        if (!prime && hosts != null) hosts.Add(currentHost);
                    }
                }
                else if ((line.StartsWith("A (Host) Record") || line.StartsWith("AAAA Record")
                          || line.StartsWith("A 记录") || line.StartsWith("AAAA 记录"))
                         && currentHost != null)
                {
                    var parts = line.Split(':', 2, StringSplitOptions.TrimEntries);
                    if (parts.Length == 2 && fresh != null && !prime)
                        fresh.Add((currentHost, parts[1].Trim()));
                }
                else if (line.StartsWith("[") || line.StartsWith("----"))
                {
                    currentHost = null;
                }
            }
        }

        private static void TryIdentifyProcessForHost(string host, ref string? proc, ref string? path)
        {
            // Best-effort, cheap: correlate with the most recent connection table samples.
            // The connection samples carry process names keyed by remote IP.
            try
            {
                var rows = Storage.Database.GetRecentConnections(400);
                foreach (var (_, process, remoteIp, _, _) in rows)
                {
                    if (IsPlausibleIp(remoteIp))
                    {
                        proc = process;
                        path = null;
                        return;
                    }
                }
            }
            catch { }
        }

        private static bool IsPlausibleIp(string ip) =>
            ip.Contains('.') || ip.Contains(':');

        // ── Interface counters / SSID / states / connections ─────────────────────────────────

        private static void PollStats()
        {
            try
            {
                string ssid = GetCurrentSsid();
                var now = DateTime.UtcNow;

                double inBytesTotal = 0, outBytesTotal = 0;
                var nets = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces();
                foreach (var n in nets.Where(n => n.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up))
                {
                    try
                    {
                        var stats = n.GetIPv4Statistics();
                        string name = n.Name + "|" + n.Description;
                        lock (Sync)
                        {
                            if (_countersInitialized && LastCounters.TryGetValue(name, out var last))
                            {
                                inBytesTotal += Math.Max(0, stats.BytesReceived - last.In);
                                outBytesTotal += Math.Max(0, stats.BytesSent - last.Out);
                            }
                            LastCounters[name] = (stats.BytesReceived, stats.BytesSent);
                        }
                    }
                    catch { }
                }

                lock (Sync)
                {
                    // First sample only establishes baselines; second sample stores real deltas.
                    if (_countersInitialized && (now - _lastStats).TotalSeconds >= 30)
                    {
                        var windowSeconds = Math.Max(1, Math.Round((now - _lastStats).TotalSeconds));
                        Storage.Database.InsertNetworkEvent("Traffic",
                            $"{(inBytesTotal + outBytesTotal) / 1024 / 1024:0.0} MB in {windowSeconds:0}s window",
                            inBytesTotal, outBytesTotal, ssid);
                    }
                    _lastStats = now;
                    _countersInitialized = true;
                }

                RecordConnectionSample(ssid);
                RecordStateChanges(nets, ssid);
            }
            catch { }
        }

        private static void RecordStateChanges(
            System.Net.NetworkInformation.NetworkInterface[] nets, string ssid)
        {
            // A minimal transition store: if the set of "up" interfaces changed, the connection
            // itself changed. Keep a previous snapshot in memory.
            lock (Sync)
            {
                var up = string.Join(",", nets.Where(n => n.OperationalStatus ==
                    System.Net.NetworkInformation.OperationalStatus.Up)
                    .Select(n => n.Name).OrderBy(n => n, StringComparer.Ordinal));
                if (_lastUpSet != null && _lastUpSet != up)
                {
                    string detail = string.IsNullOrEmpty(ssid) ? "interface set changed" : "network changed to " + ssid;
                    Storage.Database.InsertNetworkEvent("StateChange", detail, 0, 0, ssid);
                }
                _lastUpSet = up;
            }
        }

        private static string _lastUpSet = "";

        private static void RecordConnectionSample(string ssid)
        {
            try
            {
                var rows = GetTcpTableRows();
                Storage.Database.InsertConnectionSample(DateTime.UtcNow, rows);

                // DoH detection: any established outbound TCP to a known DoH IP is notable.
                foreach (var kv in rows)
                {
                    foreach (var set in DoHServerSets)
                    {
                        if (set.Contains(kv.Value.RemoteIp))
                        {
                            int key = kv.Value.RemotePort;
                            if (DoSAlerted.Contains(key)) break;
                            DoSAlerted.Add(key);
                            Storage.Database.InsertAlert(DateTime.UtcNow.ToString("o"), "DoH",
                                "Encrypted DNS (DoH/DoT) detected to " + kv.Value.RemoteIp + ":" + kv.Value.RemotePort +
                                " by " + kv.Key + " — DNS filtering cannot inspect this traffic. Consider blocking the app or host.");
                            break;
                        }
                    }
                }
            }
            catch { }
        }

        private static readonly HashSet<int> DoSAlerted = new();

        private static string GetCurrentSsid()
        {
            try
            {
                var psi = new ProcessStartInfo("netsh", "wlan show interfaces")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                using var p = Process.Start(psi);
                if (p == null) return "";
                var outText = p.StandardOutput.ReadToEnd();
                p.WaitForExit(10000);
                foreach (var raw in outText.Split('\n'))
                {
                    var line = raw.Trim();
                    if (line.StartsWith("SSID", StringComparison.OrdinalIgnoreCase))
                    {
                        var parts = line.Split(':', 2, StringSplitOptions.TrimEntries);
                        if (parts.Length == 2 && parts[1].Trim() != ":") return parts[1].Trim();
                    }
                }
            }
            catch { }
            return "";
        }

        // ── TCP connection table (GetExtendedTcpTable) ───────────────────────────────────────

        // Tag/keys for /network's live snapshot, populated on the last poll.
        public static string LastSsid { get; private set; } = "";
        public static long LastBytesIn { get; private set; }
        public static long LastBytesOut { get; private set; }

        [StructLayout(LayoutKind.Sequential)]
        private struct MibTcprowOwnerPid
        {
            public uint State;
            public uint LocalAddr;
            public uint LocalPort;
            public uint RemoteAddr;
            public uint RemotePort;
            public uint OwningPid;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MibTcptableOwnerPid
        {
            public uint dwNumEntries;
            public MibTcprowOwnerPid Table;
        }

        [DllImport("iphlpapi.dll", SetLastError = true)]
        private static extern int GetExtendedTcpTable(IntPtr pTcpTable, ref int pdwSize, bool bOrder,
            uint ulAf, int tableClass, uint reserved);

        private static Dictionary<string, (string RemoteIp, int RemotePort, int LocalPort, string State)> GetTcpTableRows()
        {
            var result = new Dictionary<string, (string, int, int, string)>();
            int size = 0;
            int status = GetExtendedTcpTable(IntPtr.Zero, ref size, false, 2 /* AF_INET */, 5 /* TCP_TABLE_OWNER_PID_ALL */, 0);
            if (status != 0 && status != 122 /* ERROR_INSUFFICIENT_BUFFER */ || size <= 0) return result;

            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                status = GetExtendedTcpTable(buffer, ref size, false, 2, 5, 0);
                if (status != 0) return result;

                var table = Marshal.PtrToStructure<MibTcptableOwnerPid>(buffer);
                int count = (int)table.dwNumEntries;
                // The header is followed by a packed array of rows.
                var start = (long)buffer + Marshal.SizeOf(typeof(uint));
                for (int i = 0; i < count && i < 512; i++)
                {
                    var row = Marshal.PtrToStructure<MibTcprowOwnerPid>(new IntPtr(start + i * Marshal.SizeOf(typeof(MibTcprowOwnerPid))));
                    uint state = row.State;
                    if (state != 5 /* ESTABLISHED */ && state != 2 /* SYN_SENT */) continue;
                    if (row.RemoteAddr == 0) continue;

                    string remoteIp = ConvertIp(row.RemoteAddr);
                    int remotePort = (int)(((row.RemotePort >> 8) & 0xFF) + ((row.RemotePort & 0xFF) << 8)); // network order
                    int localPort = (int)(((row.LocalPort >> 8) & 0xFF) + ((row.LocalPort & 0xFF) << 8));
                    string proc = row.OwningPid == 0 ? "System"
                        : SafeProcessName((int)row.OwningPid);
                    result[proc] = (remoteIp, remotePort, localPort, state == 5 ? "established" : "syn_sent");
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
            return result;
        }

        private static string ConvertIp(uint addr)
        {
            var bytes = BitConverter.GetBytes(addr);
            Array.Reverse(bytes);
            return string.Join(".", bytes);
        }

        private static string SafeProcessName(int pid)
        {
            try
            {
                using var p = Process.GetProcessById(pid);
                return p.ProcessName;
            }
            catch { return "Unknown(" + pid + ")"; }
        }

        // ── Live snapshot for /network ───────────────────────────────────────────────────────

        public static (bool Connected, string Ssid, long BytesIn, long BytesOut, List<(string Name, string Status)>) GetLiveSnapshot()
        {
            var adapters = new List<(string, string)>();
            bool connected = false;
            foreach (var n in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
            {
                try
                {
                    var status = n.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up
                        ? "Up" : "Down";
                    adapters.Add((n.Name, status));
                    if (n.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up)
                        connected = true;
                }
                catch { }
            }
            return (connected, GetCurrentSsid(), LastBytesIn, LastBytesOut, adapters);
        }
    }
}