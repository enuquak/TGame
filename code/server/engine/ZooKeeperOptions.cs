using System;
using System.Net;

namespace TGame.Server.Engine;

public sealed record ZooKeeperOptions
{
    public const string SectionName = "zooKeeperOptions";

    public string Endpoint { get; init; } = "";
    public string PeerAddress { get; init; } = IPAddress.Loopback.ToString();
    public string[] AllowedPeers { get; init; } = [];
    public string DiscoveryRoot { get; init; } = "";
    public string WorkerRootPath { get; init; } = "";
    public required int SessionTimeoutMilliseconds { get; init; }
    public required int ConnectTimeoutMilliseconds { get; init; }

    internal bool AllowsPeer(string host) => host == PeerAddress || AllowedPeers.Contains(host, StringComparer.Ordinal);

    private static void ValidatePeer(string address)
    {
        if (!IPAddress.TryParse(address, out var ip) || ip.ToString() != address)
        {
            throw new ArgumentException("请填写规范的进程通信 IPv4 地址。");
        }

        if (!ip.Equals(IPAddress.Loopback) &&
            ip.GetAddressBytes() is not ([10, _, _, _] or [172, >= 16 and <= 31, _, _] or [192, 168, _, _]))
        {
            throw new ArgumentException("进程通信仅允许本机回环或私有 IPv4 地址。");
        }
    }

    public void Validate()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(Endpoint);
        ValidatePeer(PeerAddress);
        ArgumentNullException.ThrowIfNull(AllowedPeers);
        foreach (var peer in AllowedPeers)
        {
            ValidatePeer(peer);
        }
        ZooKeeperPath.ValidateRoot(DiscoveryRoot);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(SessionTimeoutMilliseconds);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(ConnectTimeoutMilliseconds);
    }
}
