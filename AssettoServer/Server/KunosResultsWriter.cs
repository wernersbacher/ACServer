using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using AssettoServer.Server.Configuration;
using AssettoServer.Shared.Model;
using Serilog;

namespace AssettoServer.Server;

internal static class KunosResultsWriter
{
    internal static string? Write(ACServerConfiguration configuration, SessionState session, bool incomplete = false) =>
        Write(Path.Combine(Directory.GetCurrentDirectory(), "results"), configuration.CSPTrackOptions.Track,
            configuration.Server.TrackConfig, session.Configuration.Type, session.ResultArchive, session.StewardPreapplied, incomplete);

    internal static string? Write(string directory, string trackName, string trackConfig, SessionType sessionType,
        KunosResultArchive archive, bool stewardPreapplied = false, bool incomplete = false)
    {
        string? type = sessionType switch
        {
            SessionType.Practice => "PRACTICE",
            SessionType.Qualifying => "QUALIFY",
            SessionType.Race => "RACE",
            _ => null
        };
        if (type == null)
            return null;

        var date = DateTimeOffset.Now;
        // ACPitwall parses the first five components as local time and uses the last component as the session type.
        string name = string.Create(CultureInfo.InvariantCulture, $"{date:yyyy_M_d_H_m_ss}_{Guid.NewGuid():N}_{type}.json");
        string temporaryPath = Path.Combine(directory, $".{name}.tmp");
        try
        {
            Directory.CreateDirectory(directory);
            var report = CreateReport(archive, sessionType, type, trackName, trackConfig, date, stewardPreapplied, incomplete);
            using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, report);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporaryPath, Path.Combine(directory, name));
            return name;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Error(ex, "Could not save result file {Name}", name);
            try
            {
                File.Delete(temporaryPath);
            }
            catch (Exception cleanupError) when (cleanupError is IOException or UnauthorizedAccessException)
            {
                Log.Warning(cleanupError, "Could not remove temporary result file {Path}", temporaryPath);
            }
            return null;
        }
    }

    private static Report CreateReport(KunosResultArchive archive, SessionType sessionType, string type, string trackName,
        string trackConfig, DateTimeOffset date, bool stewardPreapplied, bool incomplete)
    {
        var lastLaps = new Dictionary<KunosResultEntrant, KunosResultLap>();
        foreach (var lap in archive.Laps)
            lastLaps[lap.Entrant] = lap;

        var entrants = archive.Entrants.OrderBy(entrant => entrant.CarId).ToArray();
        var standings = entrants.Where(entrant => lastLaps.ContainsKey(entrant) || entrant.Result.Disqualified);
        standings = sessionType == SessionType.Race
            ? standings.OrderBy(entrant => entrant.Result.Disqualified).ThenByDescending(entrant => entrant.Result.NumLaps)
                .ThenBy(entrant => entrant.Result.ClassifiedTime)
            : standings.OrderBy(entrant => entrant.Result.BestLap);

        return new Report(trackName, trackConfig, type, date, incomplete, stewardPreapplied,
            entrants.Select(entrant => new Car(entrant.CarId, entrant.Model, entrant.Skin, entrant.BallastKG, entrant.Restrictor,
                new Driver(entrant.DriverGuid, entrant.Result.Name, entrant.Result.Team, entrant.Result.NationCode))).ToArray(),
            archive.Laps.Select(lap => new Lap(lap.Entrant.CarId, lap.Entrant.DriverGuid, lap.Entrant.Result.Name, lap.Entrant.Model,
                lap.Entrant.BallastKG, lap.Entrant.Restrictor, lap.LapTime, lap.Cuts, lap.Sectors, lap.Timestamp,
                lap.Tyre, lap.VoidedByLateCut)).ToArray(),
            standings.Select(entrant =>
            {
                var result = entrant.Result;
                // TotalTime remains the driven time. ACPitwall adds PenaltyTime when it computes the final classification.
                long totalTime = result.TotalTime != 0 ? result.TotalTime : lastLaps.GetValueOrDefault(entrant)?.Timestamp ?? 0;
                return new Result(entrant.CarId, entrant.DriverGuid, result.Name, entrant.Model, entrant.BallastKG, entrant.Restrictor,
                    result.BestLap, totalTime, result.HasCompletedLastLap, result.Disqualified,
                    !result.Disqualified && result.PenaltyMilliseconds > 0, (long)result.PenaltyMilliseconds * 1_000_000,
                    result.StewardPenalties.Select(penalty => new Penalty(penalty.Id, "steward", penalty.Milliseconds / 1000.0,
                        penalty.Disqualified, penalty.Reason, date)).ToArray());
            }).ToArray());
    }

    private sealed record Report(string TrackName, string TrackConfig, string Type, DateTimeOffset Date,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Incomplete,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool StewardPreapplied,
        Car[] Cars, Lap[] Laps, Result[] Result)
    {
        public object[] Events => [];
    }

    private sealed record Driver(string Guid, string Name, string Team, string Nation);

    private sealed record Car(int CarId, string Model, string Skin, int BallastKG, int Restrictor, Driver Driver);

    private sealed record Lap(int CarId, string DriverGuid, string DriverName, string CarModel, int BallastKG, int Restrictor,
        uint LapTime, int Cuts, uint[] Sectors, long Timestamp, string Tyre,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool VoidedByLateCut);

    private sealed record Result(int CarId, string DriverGuid, string DriverName, string CarModel, int BallastKG, int Restrictor,
        uint BestLap, long TotalTime, bool Finished, bool Disqualified, bool HasPenalty, long PenaltyTime, Penalty[] Penalties);

    private sealed record Penalty(Guid ID, string Source, double Seconds, bool Disqualify, string? Reason, DateTimeOffset Time);
}
