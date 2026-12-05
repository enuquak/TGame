using Grpc.Core;
using TGame.Business;
using TGame.Server.Engine;

namespace TGame.Server.Logic;

internal static class PlayerControlIdentity
{
    internal static string ControllerId(PeerIdentity gate, PlayerControl key) =>
        GatePrefix(gate) + key.SessionId;

    internal static string GatePrefix(PeerIdentity gate) => FormattableString.Invariant($"{gate.Name}/{gate.Generation}/");

    internal static void Validate(PeerIdentity peer, PlayerControl? key)
    {
        LoginAccounts.RequirePeer(peer, ProcessType.GateSvr);
        if (key == null ||
            !Guid.TryParseExact(key.SessionId, "N", out _) ||
            !IdText.IsValid(key.PlayerId) ||
            !IdText.IsValid(key.SoulId))
        {
            throw AccountDirectory.Error(StatusCode.InvalidArgument, "Invalid scoped control identity.");
        }
    }
}
