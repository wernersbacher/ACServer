using FluentValidation;

using AssettoServer.Server.Configuration.Extra;
using AssettoServer.Shared.Model;

namespace AssettoServer.Server.Configuration;

public class ACServerConfigurationValidator : AbstractValidator<ACServerConfiguration>
{
    public ACServerConfigurationValidator()
    {
        RuleFor(cfg => cfg.Extra).ChildRules(extra =>
        {
            extra.RuleFor(x => x.UseSteamAuth)
                .NotEqual(true)
                .When(x => x.EnableACProSupport)
                .WithMessage("Can't use SteamAuth with ACPro support enabled");
            extra.RuleFor(x => x.ValidateDlcOwnership).NotNull();
            extra.RuleFor(x => x.ServerDescription).NotNull();
            extra.RuleFor(x => x.RainTrackGripReductionPercent).InclusiveBetween(0, 0.5);
            extra.RuleFor(x => x.IgnoreConfigurationErrors).NotNull();
            extra.RuleFor(x => x.UserGroups).NotNull();
            extra.RuleFor(x => x.BlacklistUserGroup).NotEmpty();
            extra.RuleFor(x => x.WhitelistUserGroup).NotEmpty();
            extra.RuleFor(x => x.AdminUserGroup).NotEmpty();
            extra.RuleFor(x => x.VoteKickMinimumConnectedPlayers).GreaterThanOrEqualTo((ushort)3);
            extra.RuleFor(x => x.Mode).IsInEnum();
            extra.RuleFor(x => x.NetworkBubbleDistance).GreaterThanOrEqualTo(0);
            extra.RuleFor(x => x.OutsideNetworkBubbleRefreshRateHz).GreaterThan(0);
            extra.RuleFor(x => x.SoloSessions).NotNull();
            extra.RuleForEach(x => x.SoloSessions)
                .Must(t => t is SessionType.Practice or SessionType.Qualifying or SessionType.Race)
                .WithMessage("SoloSessions can only contain Practice, Qualifying or Race");
            extra.RuleFor(x => x.Network).NotNull().ChildRules(network =>
            {
                network.RuleFor(n => n.ServerTickRateHz).InclusiveBetween(1, 120).When(n => n.ServerTickRateHz.HasValue);
                network.RuleFor(n => n.PingIntervalMs).InclusiveBetween(100, 5000);
                network.RuleFor(n => n.SessionStartPingIntervalMs).InclusiveBetween(50, 5000);
                network.RuleFor(n => n.ClockSyncWindowSize).InclusiveBetween(1, 128);
                network.RuleFor(n => n.ClockSyncMaxSlewMs).GreaterThan(0);
                network.RuleFor(n => n.ConnectionGhosting).NotNull().ChildRules(ghosting =>
                {
                    ghosting.RuleFor(g => g.UpdateTimeoutMs).GreaterThanOrEqualTo(200);
                    ghosting.RuleFor(g => g.MaxPingMs).GreaterThanOrEqualTo(0);
                    ghosting.RuleFor(g => g.HighPingGraceMs).GreaterThanOrEqualTo(0);
                    ghosting.RuleFor(g => g.MaxPacketLossPercent).InclusiveBetween(0, 100);
                    ghosting.RuleFor(g => g.MinUpdateRatePercent).InclusiveBetween(0, 100);
                    ghosting.RuleFor(g => g.PacketLossWindowMs).InclusiveBetween(500, 10000);
                    ghosting.RuleFor(g => g.PacketLossGraceMs).GreaterThanOrEqualTo(g => g.PacketLossWindowMs)
                        .WithMessage("PacketLossGraceMs must be at least PacketLossWindowMs, otherwise a single short dropout makes a ghost");
                    ghosting.RuleFor(g => g.RecoveryStableMs).GreaterThanOrEqualTo(0);
                    ghosting.RuleFor(g => g.ReenableClearanceMeters).GreaterThanOrEqualTo(0);
                    ghosting.RuleFor(g => g.ReenableClearanceSeconds).InclusiveBetween(0, 5);
                    ghosting.RuleFor(g => g.MaxGhostEventsPerSession).GreaterThanOrEqualTo(0);
                });
            });

            extra.RuleFor(x => x.AiParams).ChildRules(aiParams =>
            {
                aiParams.RuleFor(ai => ai.MinSpawnDistancePoints).LessThanOrEqualTo(ai => ai.MaxSpawnDistancePoints);
                aiParams.RuleFor(ai => ai.MinAiSafetyDistanceMeters).LessThanOrEqualTo(ai => ai.MaxAiSafetyDistanceMeters);
                aiParams.RuleFor(ai => ai.MinSpawnProtectionTimeSeconds).LessThanOrEqualTo(ai => ai.MaxSpawnProtectionTimeSeconds);
                aiParams.RuleFor(ai => ai.MinCollisionStopTimeSeconds).LessThanOrEqualTo(ai => ai.MaxCollisionStopTimeSeconds);
                aiParams.RuleFor(ai => ai.MaxSpeedVariationPercent).InclusiveBetween(0, 1);
                aiParams.RuleFor(ai => ai.DefaultAcceleration).GreaterThan(0);
                aiParams.RuleFor(ai => ai.DefaultDeceleration).GreaterThan(0);
                aiParams.RuleFor(ai => ai.NamePrefix).NotNull();
                aiParams.RuleFor(ai => ai.IgnoreObstaclesAfterSeconds).GreaterThanOrEqualTo(0);
                aiParams.RuleFor(ai => ai.HourlyTrafficDensity)
                    .Must(htd => htd?.Count == 24)
                    .When(ai => ai.HourlyTrafficDensity != null)
                    .WithMessage("HourlyTrafficDensity must have exactly 24 entries");
                aiParams.RuleFor(ai => ai.CarSpecificOverrides).NotNull();
                aiParams.RuleFor(ai => ai.AiBehaviorUpdateIntervalHz).GreaterThan(0);
                aiParams.RuleFor(ai => ai.UpdateRateHz).InclusiveBetween(1, 120);
                aiParams.RuleFor(ai => ai.SpawnTimeAheadSeconds).InclusiveBetween(1, 120);
                aiParams.RuleFor(ai => ai.MinSpeedSpawnDistanceMeters).GreaterThan(0);
                aiParams.RuleFor(ai => ai.MaxSpeedSpawnDistanceMeters).GreaterThanOrEqualTo(ai => ai.MinSpeedSpawnDistanceMeters)
                    .LessThanOrEqualTo(5000);
                aiParams.RuleFor(ai => ai.MinSpawnSafetyDistanceToPlayerMeters).GreaterThanOrEqualTo(0)
                    .LessThanOrEqualTo(ai => ai.SpawnSafetyDistanceToPlayerMeters);
                aiParams.RuleFor(ai => ai.BehindSpawnShare).InclusiveBetween(0, 1);
                aiParams.RuleFor(ai => ai.BehindSpawnSpeedFactor).InclusiveBetween(0, 1);
                aiParams.RuleFor(ai => ai.BehindSpawnMinDistanceMeters).GreaterThanOrEqualTo(0);
                aiParams.RuleFor(ai => ai.BehindSpawnMinDistanceMeters).LessThan(ai => ai.PlayerRadiusMeters)
                    .When(ai => ai.SpeedDependentSpawning && ai.BehindSpawnShare > 0)
                    .WithMessage("BehindSpawnMinDistanceMeters must be less than PlayerRadiusMeters, otherwise AI cars spawned behind a player despawn at once");
                aiParams.RuleFor(ai => ai.MaxSpeedKph).GreaterThan(0)
                    .When(ai => ai.SpeedDependentSpawning)
                    .WithMessage("SpeedDependentSpawning scales with MaxSpeedKph, which must be positive");
                aiParams.RuleFor(ai => ai.LaneCountSpecificOverrides).NotNull();
                aiParams.RuleForEach(ai => ai.LaneCountSpecificOverrides).ChildRules(overrides =>
                {
                    overrides.RuleFor(o => o.Key).GreaterThan(0);
                    overrides.RuleFor(o => o.Value.MinAiSafetyDistanceMeters).LessThanOrEqualTo(o => o.Value.MaxAiSafetyDistanceMeters);
                });
            });
        });

        RuleFor(cfg => cfg)
            .Must(HasEnoughUpdatesPerPacketLossWindow)
            .OverridePropertyName($"{nameof(ACServerConfiguration.Extra)}.{nameof(ACExtraConfiguration.Network)}.{nameof(NetworkConfiguration.ConnectionGhosting)}.{nameof(ConnectionGhostingConfiguration.PacketLossWindowMs)}")
            .WithMessage(cfg => $"CLIENT_SEND_INTERVAL_HZ ({cfg.Server?.RefreshRateHz}) * PacketLossWindowMs ({cfg.Extra?.Network?.ConnectionGhosting?.PacketLossWindowMs}) / 1000 must be at least {MinUpdatesPerPacketLossWindow}: " +
                                $"with fewer expected position updates per window, packet loss and update rate are too coarse and a perfect connection can look bad. " +
                                $"Increase PacketLossWindowMs or CLIENT_SEND_INTERVAL_HZ, or disable MaxPacketLossPercent and MinUpdateRatePercent");

        RuleFor(cfg => cfg.Server).ChildRules(server =>
        {
            server.RuleFor(s => s.Track).NotEmpty();
            server.RuleFor(s => s.RefreshRateHz).GreaterThan((byte)0);
            server.RuleFor(s => s.MaxClients).InclusiveBetween(1, byte.MaxValue);
            server.RuleFor(s => s.TrackConfig).NotNull();
            server.RuleFor(s => s.FuelConsumptionRate).GreaterThanOrEqualTo(0);
            server.RuleFor(s => s.MechanicalDamageRate).GreaterThanOrEqualTo(0);
            server.RuleFor(s => s.TyreConsumptionRate).GreaterThanOrEqualTo(0);
            server.RuleFor(s => s.InvertedGridPositions).GreaterThanOrEqualTo((short)-1);
            server.RuleFor(s => s.LegalTyres).NotNull();
            server.RuleFor(s => s.WelcomeMessagePath).NotNull();
            server.RuleFor(s => s.TimeOfDayMultiplier).GreaterThanOrEqualTo(0);
            server.RuleFor(s => s.KickQuorum).InclusiveBetween((ushort)0, (ushort)90);
            server.RuleFor(s => s.VotingQuorum).InclusiveBetween((ushort)0, (ushort)100);
            server.RuleFor(s => s.QualifyMaxWait).GreaterThanOrEqualTo((ushort)100);
            server.RuleFor(s => s.RaceOverTime).InclusiveBetween(0, int.MaxValue / 1000);
            server.RuleFor(s => s.ResultScreenTime).InclusiveBetween(1, int.MaxValue / 1000);

            server.RuleForEach(s => s.Weathers).ChildRules(weather =>
            {
                weather.RuleFor(w => w.BaseTemperatureAmbient).GreaterThanOrEqualTo(0);
                weather.RuleFor(w => w.WindBaseSpeedMin).LessThanOrEqualTo(w => w.WindBaseSpeedMax);
            });

            server.RuleFor(s => s.DynamicTrack).NotNull().ChildRules(dynTrack =>
            {
                dynTrack.RuleFor(d => d.StartGrip).InclusiveBetween(0, 1);
                dynTrack.RuleFor(d => d.SessionTransfer).InclusiveBetween(0, 1);
                dynTrack.RuleFor(d => d.LapGain).GreaterThanOrEqualTo(0);
            });
        });

        RuleFor(cfg => cfg.Sessions).NotEmpty().WithMessage("Configure at least one [PRACTICE], [QUALIFY] or [RACE] session.");
        RuleForEach(cfg => cfg.Sessions).ChildRules(session =>
        {
            session.RuleFor(s => s.Time).InclusiveBetween(0, ushort.MaxValue);
            session.RuleFor(s => s.Laps).InclusiveBetween(0, ushort.MaxValue);
            session.RuleFor(s => s.WaitTime).LessThanOrEqualTo((uint)ushort.MaxValue);
            session.RuleFor(s => s.IsOpen).IsInEnum();
            session.RuleFor(s => s.Laps).GreaterThan(0)
                .When(s => s.Type == SessionType.Race && s.Time == 0)
                .WithMessage("A race needs a positive TIME or LAPS value.");
        });

        RuleFor(cfg => cfg.EntryList).ChildRules(entryList =>
        {
            entryList.RuleForEach(el => el.Cars).ChildRules(car =>
            {
                car.RuleFor(c => c.Model).NotNull();
                car.RuleFor(c => c.Guid).NotNull();
                car.RuleFor(c => c.Restrictor).InclusiveBetween(0, 400);
                car.RuleFor(c => c.Ballast).GreaterThanOrEqualTo(0);
            });
        });
    }

    /// <summary>Expected position updates per PacketLossWindowMs needed for meaningful packet loss and update rate.</summary>
    internal const int MinUpdatesPerPacketLossWindow = 10;

    private static bool HasEnoughUpdatesPerPacketLossWindow(ACServerConfiguration cfg)
    {
        var ghosting = cfg.Extra?.Network?.ConnectionGhosting;
        if (cfg.Server == null || ghosting is not { Enabled: true }) return true;
        if (ghosting.MaxPacketLossPercent <= 0 && ghosting.MinUpdateRatePercent <= 0) return true;

        return (long)cfg.Server.RefreshRateHz * ghosting.PacketLossWindowMs >= MinUpdatesPerPacketLossWindow * 1000L;
    }
}
