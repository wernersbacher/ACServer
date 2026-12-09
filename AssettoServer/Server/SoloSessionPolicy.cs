using System.Collections.Generic;
using System.Linq;
using AssettoServer.Shared.Model;
using AssettoServer.Shared.Network.Packets.Outgoing;
using AssettoServer.Utils;

namespace AssettoServer.Server;

/// <summary>
/// Decides which sessions are solo sessions (every driver drives alone: other cars invisible, no collisions) and how
/// visible a car is to one viewer. Holds no reference to the server so it can be tested without one.
/// </summary>
internal sealed class SoloSessionPolicy
{
    public static SoloSessionPolicy Disabled { get; } = new([]);

    private readonly HashSet<SessionType> _soloSessions;

    private SoloSessionPolicy(IEnumerable<SessionType> soloSessions)
    {
        _soloSessions = soloSessions.Where(t => t != SessionType.Booking).ToHashSet();
    }

    public bool IsEnabled => _soloSessions.Count > 0;

    public bool IsSolo(SessionType sessionType) => _soloSessions.Contains(sessionType);

    /// <summary>
    /// The policy for the configured session types. Collisions are switched off by the server Lua script through the online
    /// event AS_CollisionUpdate (CSP 0.2.8), and a player learns the state of the other cars once their script reports
    /// AS_LuaReady; both need client messages. Without them the feature stays off and <paramref name="warning"/> says why.
    /// </summary>
    public static SoloSessionPolicy Create(IReadOnlyCollection<SessionType>? soloSessions, uint? minimumCspVersion,
        bool enableClientMessages, out string? warning)
    {
        warning = null;
        if (soloSessions == null || soloSessions.Count == 0) return Disabled;

        if (minimumCspVersion is null or < CSPVersion.V0_2_8)
        {
            warning = "Solo sessions are disabled. Please set a minimum required CSP version of 0.2.8 (3424) or higher";
            return Disabled;
        }

        if (!enableClientMessages)
        {
            warning = "Solo sessions are disabled. They need EnableClientMessages to switch collisions off";
            return Disabled;
        }

        return new SoloSessionPolicy(soloSessions);
    }

    /// <summary>
    /// How <paramref name="viewer"/>'s client shows a car. A player always sees their own car; AI cars follow HideAiCars
    /// only, a solo session does not change them; other players' cars are invisible in a solo session.
    /// </summary>
    public static CSPCarVisibility Visibility(bool ownCar, bool aiControlled, bool hideAiCars, bool soloSession)
    {
        if (ownCar) return CSPCarVisibility.Visible;
        if (aiControlled) return hideAiCars ? CSPCarVisibility.Invisible : CSPCarVisibility.Visible;
        return soloSession ? CSPCarVisibility.Invisible : CSPCarVisibility.Visible;
    }
}
