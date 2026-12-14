using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.RegularExpressions;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Serilog;

namespace AssettoServer.Server;

/// <summary>
/// A live command of ACPitwall (docs/acpitwall-bridge.md). Every command but "broadcast" and the session commands names a car
/// by its session car id and the SteamID of the driver ACPitwall means; a car driven by someone else by now refuses it ("stale_car").
/// </summary>
/// <param name="Id">ACPitwall's idempotency key: a command whose id was seen is answered with the first result, not run again.</param>
/// <param name="Guid">SteamID64 as a string (JSON numbers lose precision above 2^53).</param>
/// <param name="SessionIndex">set_session: index of the session in the configuration.</param>
/// <param name="ReplayId">save_replay: 32 lowercase hex characters.</param>
/// <param name="BeforeMs">save_replay: milliseconds before <paramref name="AtMs"/> that are saved.</param>
/// <param name="AfterMs">save_replay: milliseconds after <paramref name="AtMs"/> that are saved.</param>
/// <param name="AtMs">save_replay: server time of the event, null: now.</param>
/// <param name="Names">save_replay: short driver names by car id (as a string).</param>
internal sealed record StewardCommand(
    string? Id,
    string? Type,
    int? CarId = null,
    string? Guid = null,
    float? BallastKg = null,
    int? Restrictor = null,
    bool? Collisions = null,
    string? Message = null,
    string? Reason = null,
    bool Kick = false,
    string? Payload = null,
    int? SessionIndex = null,
    string? ReplayId = null,
    int? BeforeMs = null,
    int? AfterMs = null,
    long? AtMs = null,
    Dictionary<string, string>? Names = null);

/// <param name="Error">One of <see cref="StewardCommandErrors"/>, null when Ok.</param>
/// <param name="Detail">English text for logs and admins.</param>
internal sealed record StewardCommandResult(string Id, bool Ok, string? Error = null, string? Detail = null);

internal static class StewardCommandTypes
{
    public const string Pit = "pit";
    public const string Disqualify = "disqualify";
    public const string Ballast = "ballast";
    public const string Message = "message";
    public const string Broadcast = "broadcast";
    public const string Collisions = "collisions";
    public const string Kick = "kick";
    public const string Ban = "ban";
    public const string NextSession = "next_session";
    public const string RestartSession = "restart_session";
    public const string SetSession = "set_session";

    /// <summary>What this build runs, sent with every poll so ACPitwall offers only these.</summary>
    public static readonly IReadOnlyList<string> All = [Pit, Disqualify, Ballast, Message, Broadcast, Collisions, Kick, Ban,
        NextSession, RestartSession, SetSession];

    /// <summary>
    /// app_message: a message to the driver's Steward app (StewardAppMessages), field payload. Offered only while the app
    /// messages are on, so it is not in <see cref="All"/>.
    /// </summary>
    public const string AppMessage = "app_message";

    /// <summary>
    /// save_replay: saves a window of the replay buffer (IStewardReplaySaver). Offered only while a replay plugin is
    /// loaded, so it is not in <see cref="All"/>.
    /// </summary>
    public const string SaveReplay = "save_replay";

    /// <summary>What this build runs now: <see cref="All"/>, plus app_message while the app messages are on and save_replay with a replay plugin.</summary>
    public static IReadOnlyList<string> Offered(bool appMessages, bool replays = false)
    {
        if (!appMessages && !replays)
            return All;
        var offered = new List<string>(All);
        if (appMessages)
            offered.Add(AppMessage);
        if (replays)
            offered.Add(SaveReplay);
        return offered;
    }
}

internal static class StewardCommandErrors
{
    /// <summary>The command is malformed (no id, missing or out of range values).</summary>
    public const string Invalid = "invalid";
    /// <summary>This build does not know the type.</summary>
    public const string UnknownType = "unknown_type";
    /// <summary>No car with that id in the entry list.</summary>
    public const string InvalidCar = "invalid_car";
    /// <summary>Nobody drives the car.</summary>
    public const string NotConnected = "not_connected";
    /// <summary>The car is driven by another SteamID than the command names.</summary>
    public const string StaleCar = "stale_car";
    /// <summary>The server cannot do it (collisions need a minimum CSP version of 0.2.8).</summary>
    public const string Unsupported = "unsupported";
    /// <summary>The command failed while it ran.</summary>
    public const string Failed = "failed";
    /// <summary>
    /// app_message: the client's outgoing queue has no room for the frames now (a slow connection); nothing was sent and the
    /// client stays connected. ACPitwall treats it like a failed send. save_replay: too many replays wait to be saved.
    /// </summary>
    public const string Busy = "busy";
}

/// <summary>The JSON of the bridge (POST /commands and /events).</summary>
internal static class StewardCommandJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        // The default encoder escapes " & ' + < > ` (and all non-ASCII) as \u00XX, six bytes each, to keep JSON safe to
        // embed in HTML. This JSON only ever goes to ACPitwall over loopback as an application/json body and is never put
        // into a page, so that escaping buys nothing; app messages (form bodies full of & and +) would grow up to six-fold
        // and batches could pass ACPitwall's body limit. The relaxed encoder still escapes what JSON requires (quote,
        // backslash, control characters).
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
}

/// <summary>What the commands act on: the running server (<see cref="ServerStewardCommandTarget"/>) or a test double.</summary>
internal interface IStewardCommandTarget
{
    int CarCount { get; }

    /// <summary>The SteamID of the driver of the car, null if nobody drives it.</summary>
    ulong? DriverGuid(int carId);

    /// <summary>Collisions can be switched per car (minimum CSP version 0.2.8 or newer).</summary>
    bool CollisionsSupported { get; }

    // Each action re-checks the driver and returns false if the car is no longer driven by guid.
    bool TeleportToPits(int carId, ulong guid);
    bool SetBallast(int carId, ulong guid, float? ballastKg, int? restrictor);
    bool SendChat(int carId, ulong guid, string message);
    void Broadcast(string message);
    bool SetCollisions(int carId, ulong guid, bool enabled);
    Task<bool> KickAsync(int carId, ulong guid, string? reason);
    Task<bool> BanAsync(int carId, ulong guid, string? reason);

    /// <summary>The number of sessions in the configuration (set_session's sessionIndex is below it).</summary>
    int SessionCount { get; }

    // The session changes, as the admin commands /next_session and /restart_session (SessionManager).
    StewardSessionChange NextSession();
    StewardSessionChange RestartSession();
    StewardSessionChange SetSession(int sessionIndex);

    /// <summary>The app messages are on (StewardAppMessages.Enabled): app_message is offered.</summary>
    bool AppMessagesSupported => false;

    /// <summary>Sends the message to the Steward app of the car.</summary>
    StewardAppSendResult SendAppMessage(int carId, ulong guid, string payload) => StewardAppSendResult.Stale;

    /// <summary>A replay plugin is loaded (an <see cref="IStewardReplaySaver"/> exists): save_replay is offered.</summary>
    bool ReplaySaveSupported => false;

    /// <summary>The replay buffer's length in milliseconds (the longest window save_replay accepts).</summary>
    int ReplayBufferMilliseconds => 0;

    /// <summary>Queues the replay: answers at once, saves later.</summary>
    StewardReplayResponse SaveReplay(StewardReplayRequest request) => new(StewardReplayStatus.Invalid, "no replay plugin");
}

/// <summary>What became of a session command.</summary>
internal enum StewardSessionChange
{
    /// <summary>The session changed.</summary>
    Changed,
    /// <summary>Nothing changed: a client is still loading or the result of the session is being finalized.</summary>
    Blocked,
    /// <summary>next_session on the last session without LOOP_MODE: no session follows; nothing changed, the server keeps running.</summary>
    NoNextSession
}

/// <summary>What became of an app message to a car.</summary>
internal enum StewardAppSendResult
{
    /// <summary>The frames are queued for the client.</summary>
    Sent,
    /// <summary>The car is no longer driven by the guid (or the message cannot be sent).</summary>
    Stale,
    /// <summary>The client's outgoing queue has no room for the frames now: nothing was sent.</summary>
    Busy
}

/// <summary>
/// Validates and runs ACPitwall's commands on the target, at most once per id (the results of the last
/// <see cref="RememberedResults"/> ids are kept, so a command ACPitwall delivers again is answered, not repeated).
/// </summary>
internal sealed class StewardCommandExecutor
{
    internal const int RememberedResults = 512;
    internal const int MaxMessageLength = 255;
    internal const int MaxRestrictor = 400;
    internal const float MaxBallastKg = 1000;

    private readonly IStewardCommandTarget _target;
    private readonly Dictionary<string, StewardCommandResult> _results = new(StringComparer.Ordinal);
    private readonly Queue<string> _order = new();

    public StewardCommandExecutor(IStewardCommandTarget target)
    {
        _target = target;
    }

    /// <summary>The app messages are on: app_message is offered as command and as server event.</summary>
    public bool AppMessages => _target.AppMessagesSupported;

    /// <summary>A replay plugin is loaded: save_replay is offered as command and replay_saved as server event.</summary>
    public bool Replays => _target.ReplaySaveSupported;

    public async Task<StewardCommandResult> ExecuteAsync(StewardCommand command)
    {
        if (string.IsNullOrWhiteSpace(command.Id) || command.Id.Length > 64)
            return new StewardCommandResult(command.Id ?? "", false, StewardCommandErrors.Invalid, "command without a valid id");

        if (_results.TryGetValue(command.Id, out var known))
            return known;

        StewardCommandResult result;
        try
        {
            result = await RunAsync(command);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "ACPitwall command {Id} ({Type}) failed", command.Id, command.Type);
            result = new StewardCommandResult(command.Id, false, StewardCommandErrors.Failed, ex.GetType().Name);
        }

        Remember(result);
        if (result.Ok && command.Type == StewardCommandTypes.AppMessage)
            // every answer to an app goes this way: not worth a line each
            Log.Debug("ACPitwall command {Id}: {Type} car {CarId}", command.Id, command.Type, command.CarId);
        else if (result.Ok)
            Log.Information("ACPitwall command {Id}: {Type} car {CarId}", command.Id, command.Type, command.CarId);
        else
            Log.Warning("ACPitwall command {Id}: {Type} car {CarId} refused: {Error} {Detail}", command.Id, command.Type, command.CarId, result.Error, result.Detail);
        return result;
    }

    private void Remember(StewardCommandResult result)
    {
        _results[result.Id] = result;
        _order.Enqueue(result.Id);
        while (_order.Count > RememberedResults)
            _results.Remove(_order.Dequeue());
    }

    private async Task<StewardCommandResult> RunAsync(StewardCommand command)
    {
        var id = command.Id!;
        StewardCommandResult Error(string error, string detail) => new(id, false, error, detail);
        StewardCommandResult Ok(string? detail = null) => new(id, true, Detail: detail);

        if (command.Type == StewardCommandTypes.Broadcast)
        {
            if (!ValidMessage(command.Message))
                return Error(StewardCommandErrors.Invalid, $"message must have 1 to {MaxMessageLength} characters");
            _target.Broadcast(command.Message!);
            return Ok();
        }

        // The session commands name no car: carId and guid are ignored, as with broadcast.
        switch (command.Type)
        {
            case StewardCommandTypes.NextSession:
                return Session(id, _target.NextSession());
            case StewardCommandTypes.RestartSession:
                return Session(id, _target.RestartSession());
            case StewardCommandTypes.SetSession:
                if (command.SessionIndex is not { } index || index < 0 || index >= _target.SessionCount)
                    return Error(StewardCommandErrors.Invalid, $"sessionIndex must be 0 to {_target.SessionCount - 1}");
                return Session(id, _target.SetSession(index));
        }

        if (command.Type == StewardCommandTypes.SaveReplay)
            return SaveReplay(id, command);

        var appMessage = command.Type == StewardCommandTypes.AppMessage && _target.AppMessagesSupported;
        if (!appMessage && !StewardCommandTypes.All.Contains(command.Type ?? ""))
            return Error(StewardCommandErrors.UnknownType, $"unknown command type \"{command.Type}\"");

        if (command.CarId is not { } carId || carId < 0 || carId >= _target.CarCount)
            return Error(StewardCommandErrors.InvalidCar, $"no car {command.CarId}");
        if (!ulong.TryParse(command.Guid, NumberStyles.None, CultureInfo.InvariantCulture, out var guid))
            return Error(StewardCommandErrors.Invalid, "guid must be a SteamID64");

        if (_target.DriverGuid(carId) is not { } driver)
            return Error(StewardCommandErrors.NotConnected, $"nobody drives car {carId}");
        if (driver != guid)
            return Error(StewardCommandErrors.StaleCar, $"car {carId} is driven by someone else");

        StewardCommandResult Acted(bool done, string? detail = null) =>
            done ? Ok(detail) : Error(StewardCommandErrors.StaleCar, $"car {carId} changed its driver");

        switch (command.Type)
        {
            case StewardCommandTypes.Pit:
                if (command.Message != null && !ValidMessage(command.Message))
                    return Error(StewardCommandErrors.Invalid, $"message must have 1 to {MaxMessageLength} characters");
                if (!_target.TeleportToPits(carId, guid))
                    return Acted(false);
                return Acted(_target.SendChat(carId, guid, command.Message ?? "You have been sent to the pits."));

            case StewardCommandTypes.Ballast:
                if (command.BallastKg == null && command.Restrictor == null)
                    return Error(StewardCommandErrors.Invalid, "ballastKg or restrictor is needed");
                if (command.BallastKg is { } kg && (float.IsNaN(kg) || kg < 0 || kg > MaxBallastKg))
                    return Error(StewardCommandErrors.Invalid, $"ballastKg must be 0 to {MaxBallastKg}");
                if (command.Restrictor is < 0 or > MaxRestrictor)
                    return Error(StewardCommandErrors.Invalid, $"restrictor must be 0 to {MaxRestrictor}");
                return Acted(_target.SetBallast(carId, guid, command.BallastKg, command.Restrictor));

            case StewardCommandTypes.Message:
                if (!ValidMessage(command.Message))
                    return Error(StewardCommandErrors.Invalid, $"message must have 1 to {MaxMessageLength} characters");
                return Acted(_target.SendChat(carId, guid, command.Message!));

            case StewardCommandTypes.Collisions:
                if (command.Collisions is not { } enabled)
                    return Error(StewardCommandErrors.Invalid, "collisions (true or false) is needed");
                if (!_target.CollisionsSupported)
                    return Error(StewardCommandErrors.Unsupported, "collisions per car need a minimum CSP version of 0.2.8");
                return Acted(_target.SetCollisions(carId, guid, enabled));

            case StewardCommandTypes.Kick:
                return Acted(await _target.KickAsync(carId, guid, Trim(command.Reason)));

            case StewardCommandTypes.Ban:
                return Acted(await _target.BanAsync(carId, guid, Trim(command.Reason)));

            case StewardCommandTypes.Disqualify:
                return await DisqualifyAsync(command, carId, guid, Acted, Error);

            case StewardCommandTypes.AppMessage:
                if (string.IsNullOrEmpty(command.Payload) || command.Payload.Length > StewardAppMessages.MaxOutgoing || !StewardAppFrames.IsText(command.Payload))
                    return Error(StewardCommandErrors.Invalid, $"payload must have 1 to {StewardAppMessages.MaxOutgoing} printable ASCII characters");
                return _target.SendAppMessage(carId, guid, command.Payload) switch
                {
                    StewardAppSendResult.Sent => Ok(),
                    StewardAppSendResult.Busy => Error(StewardCommandErrors.Busy, $"the outgoing queue of car {carId} is full, nothing was sent"),
                    _ => Acted(false)
                };
        }

        return Error(StewardCommandErrors.UnknownType, $"unknown command type \"{command.Type}\"");
    }

    /// <summary>
    /// A disqualification without the client app: the car goes to the pits, its collisions go off (so it cannot affect the
    /// race if it drives on; only with CSP 0.2.8 or newer), the driver is told, and with kick it is kicked. The result file
    /// gets the disqualification from ACPitwall at the end of the session (POST /finish), not from this command.
    /// </summary>
    private async Task<StewardCommandResult> DisqualifyAsync(StewardCommand command, int carId, ulong guid,
        Func<bool, string?, StewardCommandResult> acted, Func<string, string, StewardCommandResult> error)
    {
        if (command.Message != null && !ValidMessage(command.Message))
            return error(StewardCommandErrors.Invalid, $"message must have 1 to {MaxMessageLength} characters");

        var reason = Trim(command.Reason);
        var message = command.Message ?? (reason != null ? $"You are disqualified: {reason}" : "You are disqualified.");
        if (message.Length > MaxMessageLength)
            message = message[..MaxMessageLength];

        if (!_target.SendChat(carId, guid, message))
            return acted(false, null);

        if (command.Kick)
            return acted(await _target.KickAsync(carId, guid, reason ?? "disqualified"), "kicked");

        if (!_target.TeleportToPits(carId, guid))
            return acted(false, null);

        if (!_target.CollisionsSupported)
            return acted(true, "sent to the pits; collisions stay on (minimum CSP version below 0.2.8)");

        return acted(_target.SetCollisions(carId, guid, false), "sent to the pits, collisions off");
    }

    internal const int MaxReplayNameLength = 32;
    private static readonly Regex ReplayIdPattern = new("^[0-9a-f]{32}$", RegexOptions.CultureInvariant);

    /// <summary>save_replay names no driver (carId is the camera target): guid is not checked against a driver.</summary>
    private StewardCommandResult SaveReplay(string id, StewardCommand command)
    {
        StewardCommandResult Error(string error, string detail) => new(id, false, error, detail);

        if (!_target.ReplaySaveSupported)
            return Error(StewardCommandErrors.Unsupported, "this build has no replay plugin loaded");
        if (command.ReplayId is not { } replayId || !ReplayIdPattern.IsMatch(replayId))
            return Error(StewardCommandErrors.Invalid, "replayId must be 32 lowercase hexadecimal characters");
        if (command.CarId is not { } carId || carId < 0 || carId >= _target.CarCount)
            return Error(StewardCommandErrors.Invalid, $"carId must be 0 to {_target.CarCount - 1}");
        if (command.BeforeMs is not { } before || before <= 0 || command.AfterMs is not { } after || after <= 0)
            return Error(StewardCommandErrors.Invalid, "beforeMs and afterMs must be greater than 0");
        var buffer = _target.ReplayBufferMilliseconds;
        if ((long)before + after > buffer)
            return Error(StewardCommandErrors.Invalid, $"beforeMs + afterMs may not be more than the replay buffer ({buffer} ms)");
        if (command.AtMs is < 0)
            return Error(StewardCommandErrors.Invalid, "atMs must be a server time (0 or more) or null");

        var names = new Dictionary<int, string>();
        if (command.Names is { } given)
        {
            if (given.Count > _target.CarCount)
                return Error(StewardCommandErrors.Invalid, $"names may have at most {_target.CarCount} entries");
            foreach (var (key, value) in given)
            {
                if (!int.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out var nameCar) || nameCar >= _target.CarCount)
                    return Error(StewardCommandErrors.Invalid, "names: every key must be a car id");
                if (value is null || value.Length > MaxReplayNameLength || value.Any(char.IsControl))
                    return Error(StewardCommandErrors.Invalid, $"names: the name of car {nameCar} must have at most {MaxReplayNameLength} printable characters");
                if (value.Length > 0)
                    names[nameCar] = value;
            }
        }

        var response = _target.SaveReplay(new StewardReplayRequest(replayId, carId, before, after, command.AtMs, names));
        return response.Status switch
        {
            StewardReplayStatus.Accepted => new(id, true, Detail: response.Detail),
            StewardReplayStatus.Busy => Error(StewardCommandErrors.Busy, response.Detail ?? "too many replays wait to be saved"),
            StewardReplayStatus.Failed => Error(StewardCommandErrors.Failed, response.Detail ?? "the replay could not be saved"),
            _ => Error(StewardCommandErrors.Invalid, response.Detail ?? "invalid replay request")
        };
    }

    private static StewardCommandResult Session(string id, StewardSessionChange change) => change switch
    {
        StewardSessionChange.Changed => new(id, true),
        StewardSessionChange.NoNextSession => new(id, false, StewardCommandErrors.Failed, "no session follows the last one (LOOP_MODE off): nothing changed, the server keeps running"),
        _ => new(id, false, StewardCommandErrors.Failed, "a client is still loading or the session result is being finalized: nothing changed")
    };

    private static bool ValidMessage(string? message) => !string.IsNullOrWhiteSpace(message) && message.Length <= MaxMessageLength;

    private static string? Trim(string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason))
            return null;
        reason = reason.Trim();
        return reason.Length > MaxMessageLength ? reason[..MaxMessageLength] : reason;
    }
}
