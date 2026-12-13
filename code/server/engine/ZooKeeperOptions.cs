using System;

namespace TGame.Server.Engine;

public sealed record ZooKeeperOptions
{
    public const string SectionName = "zooKeeperOptions";

    public string Endpoint { get; init; } = "";
    public string DiscoveryRoot { get; init; } = "";
    public string WorkerRootPath { get; init; } = "";
    public required int SessionTimeoutMilliseconds { get; init; }
    public required int ConnectTimeoutMilliseconds { get; init; }

    public void Validate()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(Endpoint);
        ZooKeeperPath.ValidateRoot(DiscoveryRoot);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(SessionTimeoutMilliseconds);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(ConnectTimeoutMilliseconds);
    }
}
