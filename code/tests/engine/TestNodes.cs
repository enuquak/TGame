using TGame;
using TGame.Server.Engine;
using TGame.Transport;

internal static class TestNodes
{
    public static Frame Hello(ServerProcess peer) => new() { Hello = peer.Name };

    public static ServerConfiguration LoadConfiguration() =>
        ServerConfiguration.Load(Path.Combine(AppContext.BaseDirectory, "config", ServerConfiguration.FileName));
}
