using System;

namespace AssettoServer.Server;

/// <summary>
/// Reasons why collisions of a car are switched off. Collisions are on when no reason is active.
/// </summary>
[Flags]
public enum CollisionDisableReason
{
    None = 0,
    /// <summary>Set through <see cref="EntryCar.SetCollisions"/>, e.g. by admin commands or plugins; cleared when the driver leaves.</summary>
    Manual = 1 << 0,
    /// <summary>Temporarily set after a car reset; cleared when the driver leaves.</summary>
    CarReset = 1 << 1,
    /// <summary>Set while the player's connection is too bad to race safely against.</summary>
    ConnectionGhost = 1 << 2,
    /// <summary>Set by ACPitwall through the bridge command channel (collisions command, disqualification); cleared when the driver leaves.</summary>
    Steward = 1 << 3,
    /// <summary>Set on every car while a solo session runs (<c>SoloSessions</c> in the extra configuration); cleared when a session of another type starts.</summary>
    SoloSession = 1 << 4
}

/// <summary>
/// Combines several independent sources that switch collisions off, so that one source ending does not switch collisions
/// back on while another one is still active.
/// </summary>
internal sealed class CollisionState
{
    public CollisionDisableReason Reasons { get; private set; }

    public bool Enabled => Reasons == CollisionDisableReason.None;

    /// <returns>Whether the effective collision state changed</returns>
    public bool Set(CollisionDisableReason reason, bool disabled)
    {
        var wasEnabled = Enabled;
        Reasons = disabled ? Reasons | reason : Reasons & ~reason;
        return wasEnabled != Enabled;
    }
}
