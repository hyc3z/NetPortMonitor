namespace NetPortMonitor.Services;

public sealed class PortRangeInfo
{
    public int TcpStartPort { get; init; } = 49152;
    public int TcpTotalPorts { get; init; } = 16384;
    public int TcpExcludedCount { get; init; }
    public HashSet<int> TcpExcludedPorts { get; init; } = new();

    public int UdpStartPort { get; init; } = 49152;
    public int UdpTotalPorts { get; init; } = 16384;
    public int UdpExcludedCount { get; init; }
    public HashSet<int> UdpExcludedPorts { get; init; } = new();

    public int TcpTimedWaitDelaySeconds { get; init; } = 120;

    public int TcpEndPort => TcpStartPort + TcpTotalPorts - 1;
    public int UdpEndPort => UdpStartPort + UdpTotalPorts - 1;
    public int TcpUsablePorts => Math.Max(1, TcpTotalPorts - TcpExcludedCount);
    public int UdpUsablePorts => Math.Max(1, UdpTotalPorts - UdpExcludedCount);
}

public sealed class RemoteEndpointSummary
{
    public string Endpoint { get; init; } = "";
    public string StateSummary { get; init; } = "";
    public int Count { get; init; }
}

public sealed class ProcessConnectionSummary
{
    public string Name { get; init; } = "";
    public string DisplayTitle { get; init; } = "";
    public int PrimaryPid { get; init; }
    public int InstanceCount { get; init; }
    public bool IsKernelTimeWait { get; init; }

    public int TcpTotal { get; init; }
    public int TcpEstab { get; init; }
    public int TcpTimeWait { get; init; }
    public int TcpCloseWait { get; init; }
    public int TcpSynSent { get; init; }
    public int TcpListen { get; init; }
    public int TcpOther { get; init; }
    public int UdpTotal { get; init; }
    public int Total => TcpTotal + UdpTotal;
    public int AbnormalCount => TcpCloseWait + TcpSynSent;
    public double ShareRatio { get; set; }

    public List<RemoteEndpointSummary> TopRemotes { get; init; } = new();
}

public sealed class NetworkSnapshot
{
    public DateTime Timestamp { get; init; } = DateTime.Now;
    public PortRangeInfo PortRange { get; init; } = new();

    // Total connections across IPv4 + IPv6
    public int TotalTcp { get; init; }
    public int TotalUdp { get; init; }
    public int TotalConnections => TotalTcp + TotalUdp;

    // TCP state breakdown
    public int TcpEstab { get; init; }
    public int TcpTimeWait { get; init; }
    public int TcpCloseWait { get; init; }
    public int TcpSynSent { get; init; }
    public int TcpListen { get; init; }
    public int TcpFinWait { get; init; }
    public int TcpOther { get; init; }

    // Ephemeral / dynamic port consumption (unique ports inside OS dynamic range minus excluded)
    public int UsedDynamicTcpPorts { get; init; }
    public int UsedDynamicUdpPorts { get; init; }
    public int RemainingTcpPorts => Math.Max(0, PortRange.TcpUsablePorts - UsedDynamicTcpPorts);
    public int RemainingUdpPorts => Math.Max(0, PortRange.UdpUsablePorts - UsedDynamicUdpPorts);
    public double TcpUsagePercent => Math.Min(100.0, UsedDynamicTcpPorts * 100.0 / PortRange.TcpUsablePorts);
    public double UdpUsagePercent => Math.Min(100.0, UsedDynamicUdpPorts * 100.0 / PortRange.UdpUsablePorts);
    public double PeakUsagePercent => Math.Max(TcpUsagePercent, UdpUsagePercent);

    // Per-second live deltas from GetTcpStatisticsEx
    public double FailedConnectsPerSec { get; init; }
    public double RetransmitsPerSec { get; init; }
    public double ActiveOpensPerSec { get; init; }

    // Process lists (merged by name & unmerged by PID)
    public List<ProcessConnectionSummary> MergedProcesses { get; init; } = new();
    public List<ProcessConnectionSummary> PidProcesses { get; init; } = new();
}
