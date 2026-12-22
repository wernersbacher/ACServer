using System.Runtime.CompilerServices;
using AssettoServer.Shared.Model;

namespace ReplayPlugin;

/// <summary>
/// Numbers the uninterrupted drives of the cars, so the replay never joins positions across a change of driver, a new
/// session or the respawn of an AI car. A car gets a new <see cref="CarStatus"/> when it is reset (a driver leaves) and
/// when the session changes; an AI state keeps its own and counts its spawns. Only used by the main loop.
/// </summary>
internal sealed class ReplayMotionIds
{
    private sealed class Motion
    {
        public ushort Id;
        public byte Spawn;
    }

    private readonly ConditionalWeakTable<CarStatus, Motion> _motions = [];
    private ushort _lastId; // wraps after 65536 drives, far more than a buffer holds

    public ushort Get(CarStatus status, byte spawn = 0)
    {
        if (!_motions.TryGetValue(status, out var motion))
        {
            motion = new Motion { Id = ++_lastId, Spawn = spawn };
            _motions.Add(status, motion);
        }
        else if (motion.Spawn != spawn)
        {
            motion.Id = ++_lastId;
            motion.Spawn = spawn;
        }

        return motion.Id;
    }
}
