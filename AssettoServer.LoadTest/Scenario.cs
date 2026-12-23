using System.Text.Json;
using System.Text.Json.Serialization;
using AssettoServer.Shared.Model;

namespace AssettoServer.LoadTest;

/// <summary>What the drivers of a scenario file do (see "Scenario files" in docs/scripted-bots.md).</summary>
internal sealed record Scenario
{
    public required List<ScenarioDriver> Drivers { get; init; }
    /// <summary>The lap on a track without an AI line, e.g. of ACPitwall's test content: a circle around the origin.</summary>
    public float CircleRadiusM { get; init; } = 300;

    private const ulong MinSteamId = 76561197960265729;
    private const ulong MaxSteamId = 76561202255233023;
    // Longest chat message, frame and name the protocol and the server take
    private const int MaxChat = 255;
    private const int MaxName = 25;
    private const int MaxSectors = 8;
    // Shorter laps leave the server too few position updates to follow the car
    private const int MinDriveMs = 500;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        AllowOutOfOrderMetadataProperties = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
    };

    /// <exception cref="ScenarioException">The scenario is not valid; the message lists every problem found.</exception>
    public static Scenario Parse(string json)
    {
        Scenario scenario;
        try
        {
            scenario = JsonSerializer.Deserialize<Scenario>(json, JsonOptions) ?? throw new ScenarioException("The scenario is empty.");
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            throw new ScenarioException(ex.Message);
        }

        var errors = new List<string>();
        scenario.Validate(errors);
        if (errors.Count > 0)
            throw new ScenarioException(string.Join(Environment.NewLine, errors));
        return scenario;
    }

    private void Validate(List<string> errors)
    {
        if (Drivers.Count is < 1 or > 63)
            errors.Add("drivers: a scenario needs 1 to 63 drivers.");
        if (!(CircleRadiusM is >= 50 and <= 5000))
            errors.Add("circleRadiusM must be 50 to 5000.");
        if (Drivers.Contains(null!))
        {
            errors.Add("drivers: null is no driver.");
            return;
        }

        foreach (var name in Drivers.GroupBy(d => d.Name).Where(g => g.Count() > 1))
            errors.Add($"drivers: the name '{name.Key}' is used {name.Count()} times.");
        foreach (var guid in Drivers.GroupBy(d => d.Guid).Where(g => g.Count() > 1))
            errors.Add($"drivers: the guid {guid.Key} is used {guid.Count()} times.");

        foreach (var driver in Drivers)
            ValidateDriver(driver, errors);
    }

    private void ValidateDriver(ScenarioDriver driver, List<string> errors)
    {
        string where = $"driver '{driver.Name}'";
        if (driver.Name.Trim() != driver.Name || driver.Name.Length is 0 or > MaxName || driver.Name == CollisionStep.Environment)
            errors.Add($"{where}: a name has 1 to {MaxName} characters, no spaces around it and is not '{CollisionStep.Environment}'.");
        if (!ulong.TryParse(driver.Guid, out ulong guid) || guid is < MinSteamId or > MaxSteamId || guid.ToString() != driver.Guid)
            errors.Add($"{where}: guid must be a SteamID64 ({MinSteamId} to {MaxSteamId}).");
        if (!LocalContent.IsFileName(driver.Car) || driver.Car.Length > 100)
            errors.Add($"{where}: car must be the folder name of a car.");
        if (driver.Team.Length > 100 || driver.Nation.Length > 3)
            errors.Add($"{where}: team has at most 100 characters, nation at most 3.");

        bool connected = driver.Steps.FirstOrDefault() is not JoinStep;
        for (int i = 0; i < driver.Steps.Count; i++)
        {
            if (driver.Steps[i] is not { } step)
            {
                errors.Add($"{where}, step {i + 1}: null is no step.");
                continue;
            }

            string at = $"{where}, step {i + 1} ({step.Name})";
            ValidateStep(step, at, errors);
            if (step is JoinStep == connected)
                errors.Add(connected ? $"{at}: the driver is already connected." : $"{at}: the driver is not connected, a join is missing.");
            // Checked above; after an error go on as if it were right
            connected = !EndsConnection(step);
        }
    }

    private static bool EndsConnection(ScenarioStep step) => step switch
    {
        LeaveStep or DropStep or WaitStep { For: WaitFor.Disconnect } => true,
        LapsStep laps => laps.During.Any(EndsConnection),
        _ => false
    };

    private void ValidateStep(ScenarioStep step, string at, List<string> errors)
    {
        if (step.AtMs is < 0 or > 86_400_000)
            errors.Add($"{at}: atMs must be 0 to 86400000.");
        if (step.TimeoutMs < 1)
            errors.Add($"{at}: timeoutMs must be positive.");
        if (step.AfterLap is { } afterLap)
        {
            if (step.From != StepStart.Previous)
                errors.Add($"{at}: use either from or afterLap.");
            if (afterLap.Lap < 1)
                errors.Add($"{at}: afterLap.lap counts from 1.");
            if (afterLap.Driver != null && Drivers.All(d => d.Name != afterLap.Driver))
                errors.Add($"{at}: afterLap names the unknown driver '{afterLap.Driver}'.");
        }

        if (step is JoinStep && step.From != StepStart.Previous)
            errors.Add($"{at}: a join has no session to refer to, only atMs and afterLap.");

        switch (step)
        {
            case LapsStep laps:
                ValidateLaps(laps, at, errors);
                break;
            case ChatStep { Text: var text } when text.Length is 0 or > MaxChat || string.IsNullOrWhiteSpace(text):
                errors.Add($"{at}: text must have 1 to {MaxChat} characters.");
                break;
            case AppStep app when app.Text.Length > AppMessageFrames.MaxMessage || !AppMessageFrames.IsText(app.Text):
                errors.Add($"{at}: text must be printable ASCII, at most {AppMessageFrames.MaxMessage} characters.");
                break;
            case TyreStep tyre when tyre.Compound.Length is 0 or > 100:
                errors.Add($"{at}: compound must have 1 to 100 characters.");
                break;
            case CollisionStep collision:
                if (collision.With != CollisionStep.Environment && Drivers.All(d => d.Name != collision.With))
                    errors.Add($"{at}: with must be '{CollisionStep.Environment}' or a driver of the scenario, not '{collision.With}'.");
                if (!float.IsFinite(collision.SpeedKmh) || collision.SpeedKmh is < 0 or > 1000)
                    errors.Add($"{at}: speedKmh must be 0 to 1000.");
                if (collision.StopMs < 0)
                    errors.Add($"{at}: stopMs must not be negative.");
                break;
            case WaitStep wait:
                if (wait.For == WaitFor.Session != wait.Session.HasValue)
                    errors.Add($"{at}: session is needed for 'session' and only allowed there.");
                if (wait.Text != null && wait.For is WaitFor.Session or WaitFor.Results)
                    errors.Add($"{at}: text is for 'chat', 'app' and 'disconnect'.");
                break;
            case OutageStep { Ms: < 1 or > 60_000 }:
                errors.Add($"{at}: ms must be 1 to 60000.");
                break;
            case WrongWayStep { Ms: < 1 or > 60_000 }:
                errors.Add($"{at}: ms must be 1 to 60000.");
                break;
            case JumpStep { Spline: < 0 or >= 1 or float.NaN }:
                errors.Add($"{at}: spline must be from 0 to below 1.");
                break;
        }
    }

    private void ValidateLaps(LapsStep laps, string at, List<string> errors)
    {
        if (laps.Count is < 1 or > 1000)
            errors.Add($"{at}: count must be 1 to 1000.");
        if (laps.Count.HasValue == laps.Until.HasValue)
            errors.Add($"{at}: give either count or until.");
        if (laps.TimeMs < 1 || laps.TimeMs >= EntryCarResult.NoLapTime)
            errors.Add($"{at}: timeMs must be positive and below {EntryCarResult.NoLapTime}.");
        if (laps.Cuts is < 0 or > 255)
            errors.Add($"{at}: cuts must be 0 to 255.");
        if (laps.Pit != null && laps.Count != 1)
            errors.Add($"{at}: a lap with a pit stop needs count 1.");
        if (laps.Pit is { StopMs: < 1 })
            errors.Add($"{at}: pit.stopMs must be positive.");
        if (laps.Pit is { Tyre.Length: 0 or > 100 })
            errors.Add($"{at}: pit.tyre must have 1 to 100 characters.");
        if (laps.SectorsMs is { } sectors)
        {
            if (sectors.Count is < 1 or > MaxSectors || sectors.Any(s => s < 1))
                errors.Add($"{at}: sectorsMs needs 1 to {MaxSectors} positive times.");
            if (sectors.Sum(s => (long)s) != laps.TimeMs)
                errors.Add($"{at}: the sectorsMs add up to {sectors.Sum(s => (long)s)}, timeMs is {laps.TimeMs}.");
        }

        if (laps.DriveTimeMs is < MinDriveMs or > 3_600_000)
            errors.Add($"{at}: a lap takes {MinDriveMs} to 3600000 ms to drive (driveMs, without it timeMs).");

        for (int i = 0; i < laps.During.Count; i++)
        {
            if (laps.During[i] is not { } step)
            {
                errors.Add($"{at}, during {i + 1}: null is no step.");
                continue;
            }

            string during = $"{at}, during {i + 1} ({step.Name})";
            if (step is not (CollisionStep or ChatStep or AppStep or TyreStep or OutageStep or LeaveStep or DropStep))
                errors.Add($"{during}: only collision, chat, app, tyre, outage, leave and drop are possible while driving.");
            else
                ValidateStep(step, during, errors);
            if (step.From != StepStart.Previous || step.AfterLap != null)
                errors.Add($"{during}: atMs counts from the start of the laps, from and afterLap are not possible.");
            if (EndsConnection(step) && i < laps.During.Count - 1)
                errors.Add($"{during}: must be the last one.");
            if (i > 0 && laps.During[i - 1] is { } previous && previous.AtMs > step.AtMs)
                errors.Add($"{during}: the steps must be in the order of their atMs.");
            if (laps.Count is { } count && step.AtMs >= (long)count * laps.DriveTimeMs)
                errors.Add($"{during}: atMs is after the end of the laps.");
        }

        if (errors.Count > 0)
            return;

        if (laps.Pit != null && laps.During.OfType<CollisionStep>().Any(c => c.StopMs > 0))
            errors.Add($"{at}: a collision with stopMs and a pit stop do not fit into one lap.");
        else if (!laps.TimingIsPossible())
            errors.Add($"{at}: the car stands too long (pit.stopMs, stopMs) to finish the sector or the lap in time.");
    }
}

internal sealed class ScenarioException(string message) : Exception(message);

internal sealed record ScenarioDriver
{
    public required string Name { get; init; }
    /// <summary>A string: a SteamID64 is too large for the numbers of many JSON writers.</summary>
    public required string Guid { get; init; }
    public required string Car { get; init; }
    /// <summary>Take a free slot with this skin; without it the server chooses the slot.</summary>
    public string? Skin { get; init; }
    public string Team { get; init; } = "";
    public string Nation { get; init; } = "";
    /// <summary>Answer the chat handshake of ACPitwall's Steward and send its heartbeats, like the client app.</summary>
    public bool StewardApp { get; init; } = true;
    public required List<ScenarioStep> Steps { get; init; }
}

internal enum StepStart { Previous, Join, Session, Green }

internal sealed record AfterLap
{
    /// <summary>Null: the driver itself.</summary>
    public string? Driver { get; init; }
    public required int Lap { get; init; }
}

[JsonPolymorphic(TypeDiscriminatorPropertyName = "do")]
[JsonDerivedType(typeof(JoinStep), "join")]
[JsonDerivedType(typeof(LapsStep), "laps")]
[JsonDerivedType(typeof(CollisionStep), "collision")]
[JsonDerivedType(typeof(JumpStartStep), "jumpStart")]
[JsonDerivedType(typeof(TyreStep), "tyre")]
[JsonDerivedType(typeof(ChatStep), "chat")]
[JsonDerivedType(typeof(AppStep), "app")]
[JsonDerivedType(typeof(WaitStep), "wait")]
[JsonDerivedType(typeof(OutageStep), "outage")]
[JsonDerivedType(typeof(WrongWayStep), "wrongWay")]
[JsonDerivedType(typeof(JumpStep), "jump")]
[JsonDerivedType(typeof(LeaveStep), "leave")]
[JsonDerivedType(typeof(DropStep), "drop")]
internal abstract record ScenarioStep
{
    /// <summary>What <see cref="AtMs"/> counts from.</summary>
    public StepStart From { get; init; }
    public AfterLap? AfterLap { get; init; }
    public int AtMs { get; init; }
    /// <summary>How long a wait, a join or <see cref="AfterLap"/> may take.</summary>
    public int TimeoutMs { get; init; } = 60_000;

    [JsonIgnore]
    public string Name => char.ToLowerInvariant(GetType().Name[0]) + GetType().Name[1..^"Step".Length];
}

/// <summary>Joins again after leave or drop. As the first step: the driver joins later than the others.</summary>
internal sealed record JoinStep : ScenarioStep;

internal enum LapsUntil { SessionEnd }

internal sealed record LapsStep : ScenarioStep
{
    public int? Count { get; init; }
    public LapsUntil? Until { get; init; }
    /// <summary>The lap time the car reports.</summary>
    public required int TimeMs { get; init; }
    public List<int>? SectorsMs { get; init; }
    /// <summary>How long the lap really takes (without it <see cref="TimeMs"/>): long laps in a short test.</summary>
    public int? DriveMs { get; init; }
    public int Cuts { get; init; }
    public PitStop? Pit { get; init; }
    public List<ScenarioStep> During { get; init; } = [];

    [JsonIgnore]
    public int DriveTimeMs => DriveMs ?? TimeMs;

    /// <summary>The sector times to report: those given, else three equal ones.</summary>
    [JsonIgnore]
    public int[] Sectors => SectorsMs?.ToArray() ?? [TimeMs / 3, TimeMs / 3, TimeMs - TimeMs / 3 * 2];

    /// <summary>The timing of the n-th lap (from 0) of the step.</summary>
    /// <param name="pitBox">Where the car stops for <see cref="Pit"/>, as a share of the lap.</param>
    /// <returns>Null if the car would stand too long.</returns>
    public LapTiming? Timing(int lap, double pitBox)
    {
        double scale = (double)DriveTimeMs / TimeMs;
        double[] sectors = Sectors.Select(s => s * scale).ToArray();
        double lapStart = (double)lap * DriveTimeMs;
        var stops = During.OfType<CollisionStep>().Where(c => c.StopMs > 0 && c.AtMs >= lapStart && c.AtMs < lapStart + DriveTimeMs)
            .Select(c => new Standstill(c.AtMs - lapStart, c.StopMs)).ToArray();
        return Pit == null ? LapTiming.Create(sectors, stops) : LapTiming.CreateWithStopAt(sectors, pitBox, Pit.StopMs);
    }

    internal bool TimingIsPossible()
    {
        int laps = Count ?? (During.Count == 0 ? 1 : During.Max(d => d.AtMs) / DriveTimeMs + 1);
        return Enumerable.Range(0, laps).All(lap => Timing(lap, 1 - DrivingLine.LastPitBox) != null);
    }
}

internal sealed record PitStop
{
    public required int StopMs { get; init; }
    /// <summary>The compound to leave on.</summary>
    public string? Tyre { get; init; }
}

internal sealed record CollisionStep : ScenarioStep
{
    public const string Environment = "environment";

    public required string With { get; init; }
    public required float SpeedKmh { get; init; }
    /// <summary>While driving laps: how long the car stands afterwards. The lap still takes its time.</summary>
    public int StopMs { get; init; }
}

internal sealed record JumpStartStep : ScenarioStep;

internal sealed record TyreStep : ScenarioStep
{
    public required string Compound { get; init; }
}

internal sealed record ChatStep : ScenarioStep
{
    public required string Text { get; init; }
}

/// <summary>A message of the Steward app to ACPitwall (docs/acpitwall-bridge.md, "App messages").</summary>
internal sealed record AppStep : ScenarioStep
{
    public required string Text { get; init; }
}

internal enum WaitFor { Session, Results, Chat, App, Disconnect }

internal sealed record WaitStep : ScenarioStep
{
    public required WaitFor For { get; init; }
    public SessionType? Session { get; init; }
    /// <summary>Text the message or the reason of the disconnect contains.</summary>
    public string? Text { get; init; }
}

/// <summary>No position updates for a while; pings are still answered.</summary>
internal sealed record OutageStep : ScenarioStep
{
    public required int Ms { get; init; }
}

internal sealed record WrongWayStep : ScenarioStep
{
    public required int Ms { get; init; }
}

/// <summary>Moves the car at once to a place on the track, or without one to its pit box.</summary>
internal sealed record JumpStep : ScenarioStep
{
    public float? Spline { get; init; }
}

internal sealed record LeaveStep : ScenarioStep;

internal sealed record DropStep : ScenarioStep;
