using JetBrains.Annotations;
using YamlDotNet.Serialization;

namespace AssettoServer.Server.Configuration.Extra;

/// <summary>
/// What the server is tuned for. Race favours accuracy for every car on track, Freeroam favours bandwidth and CPU
/// with many players spread over a large map.
/// </summary>
public enum ServerMode
{
    Race,
    Freeroam
}

[UsedImplicitly(ImplicitUseKindFlags.Assign, ImplicitUseTargetFlags.WithMembers)]
public class NetworkConfiguration
{
    [YamlMember(Description = "Rate of the server update loop that forwards position updates to the other players. Empty = same as CLIENT_SEND_INTERVAL_HZ in server_cfg.ini. Higher values lower the latency between players at little cost: every position is still sent only once, in more and smaller packets. AI traffic has its own rate (AiParams.UpdateRateHz), which cannot exceed this one")]
    public int? ServerTickRateHz { get; init; }

    [YamlMember(Description = "Interval between ping requests to each player, in milliseconds. Pings measure latency and keep each player's clock in sync with the server")]
    public int PingIntervalMs { get; init; } = 1000;

    [YamlMember(Description = "Faster ping interval used shortly before and after a session start, so that every player's start lights are in sync with the server, in milliseconds")]
    public int SessionStartPingIntervalMs { get; init; } = 200;

    [YamlMember(Description = "Number of recent ping samples used to estimate each player's clock offset. The samples with the lowest round trip time are trusted most")]
    public int ClockSyncWindowSize { get; init; } = 16;

    [YamlMember(Description = "Maximum change of a player's estimated clock offset per ping sample, in milliseconds. Smooths out latency jitter, which would otherwise make other cars jump. A persistent larger difference is applied after a few samples")]
    public int ClockSyncMaxSlewMs { get; init; } = 4;

    [YamlMember(Description = "Drop position updates that arrive after a newer update of the same car (UDP reordering), so cars never jump back")]
    public bool RejectOutOfOrderUpdates { get; init; } = true;

    [YamlMember(Description = "Collisions are switched off for a player whose connection is too bad to race safely against (ghosting)")]
    public ConnectionGhostingConfiguration ConnectionGhosting { get; init; } = new();
}

[UsedImplicitly(ImplicitUseKindFlags.Assign, ImplicitUseTargetFlags.WithMembers)]
public class ConnectionGhostingConfiguration
{
    [YamlMember(Description = "Enable ghosting of players with a bad connection. Requires CSP 0.2.8 (3424) or later as minimum CSP version and EnableClientMessages, otherwise this is ignored with a warning")]
    public bool Enabled { get; init; } = true;

    [YamlMember(Description = "A player becomes a ghost when no position update arrived for this long, in milliseconds")]
    public int UpdateTimeoutMs { get; init; } = 1000;

    [YamlMember(Description = "A player becomes a ghost when the ping (median of the last 3 measurements, see PingIntervalMs) stays above this value for HighPingGraceMs, in milliseconds. 0 = disable")]
    public int MaxPingMs { get; init; } = 350;

    [YamlMember(Description = "How long the ping has to stay above MaxPingMs before the player becomes a ghost, in milliseconds. A changed ping is noticed after two measurements, which adds up to about 2 seconds with the default PingIntervalMs")]
    public int HighPingGraceMs { get; init; } = 3000;

    [YamlMember(Description = "A player becomes a ghost when more than this share of the position updates was lost (gaps in the sequence ids) in the last PacketLossWindowMs, for PacketLossGraceMs, in percent. Ping does not show packet loss. 0 = disable")]
    public float MaxPacketLossPercent { get; init; } = 20;

    [YamlMember(Description = "A player becomes a ghost when fewer position updates than this share of CLIENT_SEND_INTERVAL_HZ arrived in the last PacketLossWindowMs, for PacketLossGraceMs, in percent. 0 = disable")]
    public float MinUpdateRatePercent { get; init; } = 50;

    [YamlMember(Description = "Window over which packet loss and update rate are measured, in milliseconds")]
    public int PacketLossWindowMs { get; init; } = 2000;

    [YamlMember(Description = "How long the packet loss has to stay above MaxPacketLossPercent, or the update rate below MinUpdateRatePercent, before the player becomes a ghost, in milliseconds. Must be at least PacketLossWindowMs, so a single short dropout (whose lost updates stay in the window for less than PacketLossWindowMs) never makes a ghost, only repeated or lasting loss does")]
    public int PacketLossGraceMs { get; init; } = 2000;

    [YamlMember(Description = "How long the connection has to be stable again before collisions are switched back on, in milliseconds")]
    public int RecoveryStableMs { get; init; } = 3000;

    [YamlMember(Description = "Collisions are only switched back on when no other car is closer than this, in meters (center to center), so a ghost can never re-materialise inside another car. ReenableClearanceSeconds adds to it for cars that move at a different speed")]
    public float ReenableClearanceMeters { get; init; } = 5;

    [YamlMember(Description = "Extra clearance per m/s of speed difference to the other car, in seconds. With 0.5, a car 20 km/h faster needs about 2.8 m more. Covers the gap that closes before both players see collisions again")]
    public float ReenableClearanceSeconds { get; init; } = 0.5f;

    [YamlMember(Description = "Players who become a ghost more often than this within one session are disconnected, so ghosting cannot be used as a tool. A phase caused by high ping only counts once the high ping lasts (median of ClockSyncWindowSize samples). Not counted when more than half of at least 3 players on track have a bad connection at the same time, the cause is the server's side then. 0 = never disconnect")]
    public int MaxGhostEventsPerSession { get; init; } = 5;
}
