using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using NetPortMonitor.Native;

namespace NetPortMonitor.Services;

public sealed class NetworkMonitorService
{
    private readonly ConcurrentDictionary<int, string> _pidNameCache = new();
    private PortRangeInfo _portRange = new();
    private DateTime _lastRangeRefresh = DateTime.MinValue;
    private int _rangeRefreshing;

    private bool _hasPrevStats;
    private DateTime _prevStatsTime;
    private uint _prevAttemptFails;
    private uint _prevRetransSegs;
    private uint _prevActiveOpens;

    public NetworkMonitorService()
    {
        RefreshPortRangeSync();
    }

    public NetworkSnapshot Collect()
    {
        // Refresh OS dynamic port range periodically in background (every 5 minutes)
        if ((DateTime.UtcNow - _lastRangeRefresh).TotalSeconds >= 300 &&
            Interlocked.CompareExchange(ref _rangeRefreshing, 1, 0) == 0)
        {
            Task.Run(() =>
            {
                try { RefreshPortRangeSync(); }
                finally { Interlocked.Exchange(ref _rangeRefreshing, 0); }
            });
        }

        var range = _portRange;
        var tcpList = IpHlpApi.GetAllTcpConnections();
        var udpList = IpHlpApi.GetAllUdpEndpoints();

        // Live TCP stats delta
        double failsPerSec = 0, retransPerSec = 0, opensPerSec = 0;
        var nowUtc = DateTime.UtcNow;
        if (IpHlpApi.GetTcpStatisticsEx(out var stats, IpHlpApi.AF_INET) == 0)
        {
            if (_hasPrevStats)
            {
                double dt = (nowUtc - _prevStatsTime).TotalSeconds;
                if (dt > 0.2)
                {
                    failsPerSec = unchecked(stats.AttemptFails - _prevAttemptFails) / dt;
                    retransPerSec = unchecked(stats.RetransSegs - _prevRetransSegs) / dt;
                    opensPerSec = unchecked(stats.ActiveOpens - _prevActiveOpens) / dt;
                }
            }
            _prevAttemptFails = stats.AttemptFails;
            _prevRetransSegs = stats.RetransSegs;
            _prevActiveOpens = stats.ActiveOpens;
            _prevStatsTime = nowUtc;
            _hasPrevStats = true;
        }

        int tcpEstab = 0, tcpTw = 0, tcpCw = 0, tcpSyn = 0, tcpListen = 0, tcpFin = 0, tcpOther = 0;
        var usedDynTcp = new HashSet<int>();
        var usedDynUdp = new HashSet<int>();
        var activePids = new HashSet<int>();

        // Accumulators per PID
        var pidBuckets = new Dictionary<int, PidAccumulator>(64);
        var kernelTwBucket = new PidAccumulator { Pid = 0, Name = "TIME_WAIT (内核回收中)", IsKernelTimeWait = true };

        foreach (var c in tcpList)
        {
            switch (c.State)
            {
                case IpHlpApi.TcpState.Estab: tcpEstab++; break;
                case IpHlpApi.TcpState.TimeWait: tcpTw++; break;
                case IpHlpApi.TcpState.CloseWait: tcpCw++; break;
                case IpHlpApi.TcpState.SynSent:
                case IpHlpApi.TcpState.SynRcvd: tcpSyn++; break;
                case IpHlpApi.TcpState.Listen: tcpListen++; break;
                case IpHlpApi.TcpState.FinWait1:
                case IpHlpApi.TcpState.FinWait2: tcpFin++; break;
                default: tcpOther++; break;
            }

            if (c.LocalPort >= range.TcpStartPort && c.LocalPort <= range.TcpEndPort &&
                !range.TcpExcludedPorts.Contains(c.LocalPort))
            {
                usedDynTcp.Add(c.LocalPort);
            }

            if (c.Pid == 0 && c.State == IpHlpApi.TcpState.TimeWait)
            {
                kernelTwBucket.AddTcp(c);
                continue;
            }

            activePids.Add(c.Pid);
            if (!pidBuckets.TryGetValue(c.Pid, out var acc))
            {
                acc = new PidAccumulator { Pid = c.Pid, Name = ResolveProcessName(c.Pid) };
                pidBuckets[c.Pid] = acc;
            }
            acc.AddTcp(c);
        }

        foreach (var u in udpList)
        {
            if (u.LocalPort >= range.UdpStartPort && u.LocalPort <= range.UdpEndPort &&
                !range.UdpExcludedPorts.Contains(u.LocalPort))
            {
                usedDynUdp.Add(u.LocalPort);
            }

            activePids.Add(u.Pid);
            if (!pidBuckets.TryGetValue(u.Pid, out var acc))
            {
                acc = new PidAccumulator { Pid = u.Pid, Name = ResolveProcessName(u.Pid) };
                pidBuckets[u.Pid] = acc;
            }
            acc.UdpTotal++;
        }

        // Evict stale PIDs from cache occasionally so memory never grows
        if (_pidNameCache.Count > 512)
        {
            foreach (var cachedPid in _pidNameCache.Keys)
            {
                if (!activePids.Contains(cachedPid))
                    _pidNameCache.TryRemove(cachedPid, out _);
            }
        }

        // Build per-PID list
        int totalAll = Math.Max(1, tcpList.Count + udpList.Count);
        var pidSummaries = new List<ProcessConnectionSummary>(pidBuckets.Count + 1);
        foreach (var acc in pidBuckets.Values)
            pidSummaries.Add(acc.ToSummary(totalAll, instanceCount: 1, showPidInTitle: true));
        if (kernelTwBucket.TcpTotal > 0)
            pidSummaries.Add(kernelTwBucket.ToSummary(totalAll, instanceCount: 1, showPidInTitle: false));

        // Build merged-by-name list
        var mergedMap = new Dictionary<string, MergedAccumulator>(StringComparer.OrdinalIgnoreCase);
        foreach (var acc in pidBuckets.Values)
        {
            if (!mergedMap.TryGetValue(acc.Name, out var m))
            {
                m = new MergedAccumulator { Name = acc.Name, PrimaryPid = acc.Pid };
                mergedMap[acc.Name] = m;
            }
            m.Merge(acc);
        }

        var mergedSummaries = new List<ProcessConnectionSummary>(mergedMap.Count + 1);
        foreach (var m in mergedMap.Values)
            mergedSummaries.Add(m.ToSummary(totalAll));
        if (kernelTwBucket.TcpTotal > 0)
            mergedSummaries.Add(kernelTwBucket.ToSummary(totalAll, instanceCount: 1, showPidInTitle: false));

        return new NetworkSnapshot
        {
            Timestamp = DateTime.Now,
            PortRange = range,
            TotalTcp = tcpList.Count,
            TotalUdp = udpList.Count,
            TcpEstab = tcpEstab,
            TcpTimeWait = tcpTw,
            TcpCloseWait = tcpCw,
            TcpSynSent = tcpSyn,
            TcpListen = tcpListen,
            TcpFinWait = tcpFin,
            TcpOther = tcpOther,
            UsedDynamicTcpPorts = usedDynTcp.Count,
            UsedDynamicUdpPorts = usedDynUdp.Count,
            FailedConnectsPerSec = failsPerSec,
            RetransmitsPerSec = retransPerSec,
            ActiveOpensPerSec = opensPerSec,
            MergedProcesses = mergedSummaries,
            PidProcesses = pidSummaries
        };
    }

    private string ResolveProcessName(int pid)
    {
        if (pid == 0) return "System Idle / 内核";
        if (pid == 4) return "System";
        if (_pidNameCache.TryGetValue(pid, out var cached)) return cached;

        string name = $"PID {pid}";
        IntPtr hProc = Win32Taskbar.OpenProcess(Win32Taskbar.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (hProc != IntPtr.Zero)
        {
            try
            {
                var sb = new StringBuilder(512);
                int len = sb.Capacity;
                if (Win32Taskbar.QueryFullProcessImageName(hProc, 0, sb, ref len) && len > 0)
                {
                    name = Path.GetFileNameWithoutExtension(sb.ToString(0, len));
                }
            }
            finally
            {
                Win32Taskbar.CloseHandle(hProc);
            }
        }
        else
        {
            try
            {
                using var p = Process.GetProcessById(pid);
                name = p.ProcessName;
            }
            catch { }
        }

        _pidNameCache[pid] = name;
        return name;
    }

    private void RefreshPortRangeSync()
    {
        var (tcpStart, tcpNum) = QueryNetshDynamicRange("tcp");
        var (udpStart, udpNum) = QueryNetshDynamicRange("udp");
        var tcpExcl = QueryNetshExcludedPorts("tcp", tcpStart, tcpStart + tcpNum - 1);
        var udpExcl = QueryNetshExcludedPorts("udp", udpStart, udpStart + udpNum - 1);

        int twDelay = 120;
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters");
            if (key?.GetValue("TcpTimedWaitDelay") is int v && v >= 10 && v <= 300)
                twDelay = v;
        }
        catch { }

        _portRange = new PortRangeInfo
        {
            TcpStartPort = tcpStart,
            TcpTotalPorts = tcpNum,
            TcpExcludedCount = tcpExcl.Count,
            TcpExcludedPorts = tcpExcl,
            UdpStartPort = udpStart,
            UdpTotalPorts = udpNum,
            UdpExcludedCount = udpExcl.Count,
            UdpExcludedPorts = udpExcl,
            TcpTimedWaitDelaySeconds = twDelay
        };
        _lastRangeRefresh = DateTime.UtcNow;
    }

    private static (int Start, int Count) QueryNetshDynamicRange(string proto)
    {
        try
        {
            var output = RunNetsh($"int ipv4 show dynamicport {proto}");
            var nums = new List<int>();
            foreach (Match m in Regex.Matches(output, @":\s*(\d+)"))
            {
                if (int.TryParse(m.Groups[1].Value, out int n))
                    nums.Add(n);
            }
            if (nums.Count >= 2 && nums[0] > 0 && nums[1] > 0)
                return (nums[0], nums[1]);
        }
        catch { }
        return (49152, 16384);
    }

    private static HashSet<int> QueryNetshExcludedPorts(string proto, int rangeStart, int rangeEnd)
    {
        var set = new HashSet<int>();
        try
        {
            var output = RunNetsh($"int ipv4 show excludedportrange protocol={proto}");
            foreach (var line in output.Split('\n'))
            {
                var m = Regex.Match(line, @"^\s*(\d+)\s+(\d+)");
                if (m.Success &&
                    int.TryParse(m.Groups[1].Value, out int s) &&
                    int.TryParse(m.Groups[2].Value, out int e) &&
                    e >= s && (e - s) < 65536)
                {
                    int lo = Math.Max(s, rangeStart);
                    int hi = Math.Min(e, rangeEnd);
                    for (int p = lo; p <= hi; p++) set.Add(p);
                }
            }
        }
        catch { }
        return set;
    }

    private static string RunNetsh(string args)
    {
        using var proc = new Process();
        proc.StartInfo = new ProcessStartInfo
        {
            FileName = "netsh",
            Arguments = args,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            CreateNoWindow = true
        };
        proc.Start();
        string text = proc.StandardOutput.ReadToEnd();
        proc.WaitForExit(2000);
        return text;
    }

    private sealed class PidAccumulator
    {
        public int Pid;
        public string Name = "";
        public bool IsKernelTimeWait;
        public int TcpTotal, TcpEstab, TcpTimeWait, TcpCloseWait, TcpSynSent, TcpListen, TcpOther;
        public int UdpTotal;
        public readonly Dictionary<string, (int Count, Dictionary<string, int> States)> Remotes = new();

        public void AddTcp(IpHlpApi.RawTcpConn c)
        {
            TcpTotal++;
            switch (c.State)
            {
                case IpHlpApi.TcpState.Estab: TcpEstab++; break;
                case IpHlpApi.TcpState.TimeWait: TcpTimeWait++; break;
                case IpHlpApi.TcpState.CloseWait: TcpCloseWait++; break;
                case IpHlpApi.TcpState.SynSent:
                case IpHlpApi.TcpState.SynRcvd: TcpSynSent++; break;
                case IpHlpApi.TcpState.Listen: TcpListen++; break;
                default: TcpOther++; break;
            }

            if (c.State != IpHlpApi.TcpState.Listen && c.RemotePort > 0)
            {
                string ep = c.IsIPv6 ? $"[{c.RemoteAddress}]:{c.RemotePort}" : $"{c.RemoteAddress}:{c.RemotePort}";
                string st = ShortState(c.State);
                if (!Remotes.TryGetValue(ep, out var entry))
                {
                    entry = (0, new Dictionary<string, int>());
                }
                entry.Count++;
                entry.States[st] = entry.States.GetValueOrDefault(st) + 1;
                Remotes[ep] = entry;
            }
        }

        public ProcessConnectionSummary ToSummary(int totalAll, int instanceCount, bool showPidInTitle)
        {
            var topRemotes = Remotes
                .OrderByDescending(kv => kv.Value.Count)
                .Take(8)
                .Select(kv => new RemoteEndpointSummary
                {
                    Endpoint = kv.Key,
                    Count = kv.Value.Count,
                    StateSummary = string.Join(", ", kv.Value.States.OrderByDescending(s => s.Value).Select(s => $"{s.Key}:{s.Value}"))
                })
                .ToList();

            return new ProcessConnectionSummary
            {
                Name = Name,
                DisplayTitle = showPidInTitle ? $"{Name} (PID {Pid})" : Name,
                PrimaryPid = Pid,
                InstanceCount = instanceCount,
                IsKernelTimeWait = IsKernelTimeWait,
                TcpTotal = TcpTotal,
                TcpEstab = TcpEstab,
                TcpTimeWait = TcpTimeWait,
                TcpCloseWait = TcpCloseWait,
                TcpSynSent = TcpSynSent,
                TcpListen = TcpListen,
                TcpOther = TcpOther,
                UdpTotal = UdpTotal,
                ShareRatio = Math.Min(1.0, (TcpTotal + UdpTotal) / (double)totalAll),
                TopRemotes = topRemotes
            };
        }

        private static string ShortState(IpHlpApi.TcpState st) => st switch
        {
            IpHlpApi.TcpState.Estab => "Estab",
            IpHlpApi.TcpState.TimeWait => "TW",
            IpHlpApi.TcpState.CloseWait => "CW",
            IpHlpApi.TcpState.SynSent => "SYN",
            IpHlpApi.TcpState.SynRcvd => "SYN_R",
            IpHlpApi.TcpState.FinWait1 or IpHlpApi.TcpState.FinWait2 => "FIN",
            IpHlpApi.TcpState.LastAck => "LAST",
            _ => st.ToString()
        };
    }

    private sealed class MergedAccumulator
    {
        public string Name = "";
        public int PrimaryPid;
        public int InstanceCount;
        public int TcpTotal, TcpEstab, TcpTimeWait, TcpCloseWait, TcpSynSent, TcpListen, TcpOther, UdpTotal;
        public readonly Dictionary<string, (int Count, Dictionary<string, int> States)> Remotes = new();

        public void Merge(PidAccumulator a)
        {
            if (a.TcpTotal + a.UdpTotal > TcpTotal + UdpTotal) PrimaryPid = a.Pid;
            InstanceCount++;
            TcpTotal += a.TcpTotal;
            TcpEstab += a.TcpEstab;
            TcpTimeWait += a.TcpTimeWait;
            TcpCloseWait += a.TcpCloseWait;
            TcpSynSent += a.TcpSynSent;
            TcpListen += a.TcpListen;
            TcpOther += a.TcpOther;
            UdpTotal += a.UdpTotal;

            foreach (var kv in a.Remotes)
            {
                if (!Remotes.TryGetValue(kv.Key, out var cur))
                    cur = (0, new Dictionary<string, int>());
                cur.Count += kv.Value.Count;
                foreach (var s in kv.Value.States)
                    cur.States[s.Key] = cur.States.GetValueOrDefault(s.Key) + s.Value;
                Remotes[kv.Key] = cur;
            }
        }

        public ProcessConnectionSummary ToSummary(int totalAll)
        {
            var topRemotes = Remotes
                .OrderByDescending(kv => kv.Value.Count)
                .Take(8)
                .Select(kv => new RemoteEndpointSummary
                {
                    Endpoint = kv.Key,
                    Count = kv.Value.Count,
                    StateSummary = string.Join(", ", kv.Value.States.OrderByDescending(s => s.Value).Select(s => $"{s.Key}:{s.Value}"))
                })
                .ToList();

            string title = InstanceCount > 1 ? $"{Name} (×{InstanceCount})" : Name;
            return new ProcessConnectionSummary
            {
                Name = Name,
                DisplayTitle = title,
                PrimaryPid = PrimaryPid,
                InstanceCount = InstanceCount,
                TcpTotal = TcpTotal,
                TcpEstab = TcpEstab,
                TcpTimeWait = TcpTimeWait,
                TcpCloseWait = TcpCloseWait,
                TcpSynSent = TcpSynSent,
                TcpListen = TcpListen,
                TcpOther = TcpOther,
                UdpTotal = UdpTotal,
                ShareRatio = Math.Min(1.0, (TcpTotal + UdpTotal) / (double)totalAll),
                TopRemotes = topRemotes
            };
        }
    }
}
