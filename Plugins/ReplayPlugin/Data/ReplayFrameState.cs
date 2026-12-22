using AssettoServer.Server.Ai;
using AssettoServer.Shared.Model;

namespace ReplayPlugin.Data;

public class ReplayFrameState
{
    public readonly List<(byte SessionId, ushort MotionId, CarStatus Status)> PlayerCars = [];
    public readonly List<(byte SessionId, ushort MotionId, CarStatus Status)> AiCars = [];
    public readonly Dictionary<AiState, short> AiStateMapping = [];
    public readonly Dictionary<byte, List<short>> AiFrameMapping = [];

    public void Reset()
    {
        PlayerCars.Clear();
        AiCars.Clear();
        AiStateMapping.Clear();
        AiFrameMapping.Clear();
    }
}
