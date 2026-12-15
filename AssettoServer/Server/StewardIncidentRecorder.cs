using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;

namespace AssettoServer.Server;

/// <summary>
/// One position sample of a car in <see cref="StewardIncidentRecorder"/>: the sample time on the server clock, world
/// position, velocity (m/s), heading (the yaw of the position update's rotation, radians) and normalised spline
/// position. 40 bytes.
/// </summary>
internal struct StewardClipSample
{
    public long TimeMs;
    public Vector3 Position;
    public Vector3 Velocity;
    public float Heading;
    public float Spline;
}

/// <summary>A collision report in an incident: when the server received it, the reporting car, the other car (null: the environment), the relative speed and where.</summary>
internal readonly record struct StewardIncidentContact(long TimeMs, int CarId, int? OtherCarId, float SpeedKmh, Vector3 Position);

/// <summary>The movement of one car in an incident: the driver at the time of the collision, whether the driver left (or the car changed hands) before the clip ended, and the samples, oldest first.</summary>
internal sealed record StewardIncidentTrack(int CarId, ulong Guid, bool Left, StewardClipSample[] Samples);

/// <summary>
/// A closed incident of <see cref="StewardIncidentRecorder"/>: the car that reported the first collision (with its
/// driver, bridge session and session index at that moment), the time of the first collision (server ms), the clip
/// window (server ms), the collisions, the movement of the involved cars and that of the cars around them (nearest
/// first).
/// </summary>
internal sealed record StewardIncidentClip(int CarId, ulong Guid, int Session, int SessionIndex, long TimeMs, long FromMs, long ToMs,
    StewardIncidentContact[] Contacts, StewardIncidentTrack[] Cars, StewardIncidentTrack[] Nearby);

/// <summary>Takes the incidents of <see cref="StewardIncidentRecorder"/>. Called without the recorder's lock held, only when an incident closed.</summary>
internal interface IStewardIncidentSink
{
    void Incident(StewardIncidentClip clip);
}

/// <summary>
/// Records short clips of collisions for ACPitwall's Steward (docs/acpitwall-bridge.md, "Incidents"). While enabled it
/// keeps the last <see cref="RingMs"/> of position samples of every connected car in a ring buffer per car, enough for
/// the longest clip. An incident is only metadata (its collisions, its cars and which samples of a ring are theirs);
/// the samples are read from the rings when it closes. So a car can be in any number of open incidents, and they never
/// affect each other.
///
/// A collision goes into the open incident one of its two cars is involved in if that began at most <see cref="JoinMs"/>
/// ago (repeated contacts, a pile-up); one connecting two such incidents merges them into the older one. Otherwise it
/// opens an incident, whatever older ones its cars are in. The mirrored report of the other client (within
/// <see cref="MirrorMs"/>, each report matches one) always goes where the first report went. An incident is recorded
/// until <see cref="PostMs"/> after its latest collision but at most <see cref="MaxIncidentMs"/> after its first, and
/// closes <see cref="LateMs"/> later, when the updates of its last moment have arrived. Only a new session ends it earlier.
///
/// Every collision also adds the cars with a connected driver within <see cref="NearbyRadius"/> of an involved car at
/// that moment, for the whole window. One that then collides with an involved car becomes involved itself.
///
/// The samples of a car are numbered; a driver change, a clock jump or a new session begins a new part, and an incident
/// keeps the part it recorded: leaving ends it for the open incidents, but what they need stays in the ring and the
/// next driver's samples are never mixed in.
///
/// Memory is fixed and allocated once, when the recorder is first enabled; an update allocates nothing. The spacing of
/// the samples kept is at least <see cref="MinSpacingMs"/> (three quarters of the configured client send interval, at
/// most <see cref="MaxRateHz"/>), so a client that sends faster than configured cannot shorten its history:
/// <list type="bullet">
/// <item>ring per car: <see cref="RingCapacity"/> = ceil(<see cref="RingMs"/> / spacing) + 1 samples of 40 bytes
/// (30 Hz: 641 samples, 26 KB; at most 1281 samples, 51 KB at 60 Hz and more);</item>
/// <item>incidents: <see cref="MaxOpenIncidents"/> of 5.3 KB (0.34 MB);</item>
/// <item>in all: 24 cars at 30 Hz 1.0 MB, 64 cars at 30 Hz 2.0 MB, worst case 255 cars at 60 Hz 13.4 MB.</item>
/// </list>
///
/// Samples are taken only from accepted position updates (the caller hands in the applied ones), with a sample time
/// that never runs backwards; one more than <see cref="ClockJumpMs"/> behind the latest one is a clock discontinuity
/// and begins a new part. Limits: <see cref="MaxOpenIncidents"/> open incidents, <see cref="MaxInvolved"/> involved and
/// <see cref="MaxNearby"/> surrounding cars (the nearest) and <see cref="MaxContacts"/> collisions listed per incident,
/// <see cref="MaxSamplesPerClip"/> samples per clip, and a car opens at most <see cref="OpenBurst"/> incidents at once and
/// one more every <see cref="OpenRefillMs"/>. A driver opens at most one incident per <see cref="JoinMs"/> anyway, so that
/// token bucket only stops a client that reconnects. Thread safe (one lock).
/// </summary>
internal sealed class StewardIncidentRecorder
{
    /// <summary>How much history before its first collision a clip has (ms).</summary>
    public const long HistoryMs = 5000;
    /// <summary>How long after its latest collision an incident is recorded (ms) ...</summary>
    public const long PostMs = 8000;
    /// <summary>... but at most this long after its first (ms): a clip spans at most <see cref="HistoryMs"/> + this. ACPitwall refuses a clip that ends later than 10 s after its first collision.</summary>
    public const long MaxIncidentMs = 10_000;
    /// <summary>A collision goes into an incident that began at most this long ago (ms), so it has at least <see cref="MaxIncidentMs"/> - this of aftermath.</summary>
    public const long JoinMs = 5000;
    /// <summary>The report of the other client of the same contact arrives within this time (ms).</summary>
    public const long MirrorMs = 500;
    /// <summary>An incident closes this long after its end (ms): the updates of its last moment are still on their way.</summary>
    public const long LateMs = 500;
    /// <summary>The span of the ring buffer of a car (ms): the longest clip, the late updates and 500 ms for the poll.</summary>
    public const long RingMs = HistoryMs + MaxIncidentMs + LateMs + 500;
    /// <summary>Cars within this horizontal distance (m) of an involved car at a collision are recorded as well.</summary>
    public const float NearbyRadius = 300;
    /// <summary>The highest client send rate recorded at full rate (Hz); faster updates are thinned.</summary>
    public const int MaxRateHz = 60;
    /// <summary>The spacing kept is this share of the send interval, so jitter and a slightly faster client lose nothing.</summary>
    public const double SpacingShare = 0.75;
    /// <summary>
    /// Open incidents. A pair in constant contact has two open at any time (briefly three), so this is enough for a first
    /// lap with 64 cars all in pairs; all of them fit into the event queue
    /// (<see cref="StewardEventQueue.MaxQueuedIncidents"/>) when a new session closes them at once.
    /// </summary>
    public const int MaxOpenIncidents = 64;
    /// <summary>Involved cars per incident (a car whose driver changed counts twice); ACPitwall refuses a clip with more.</summary>
    public const int MaxInvolved = 16;
    public const int MaxNearby = 40;
    public const int MaxContacts = 64;
    /// <summary>The most samples of an involved car in a clip; more are thinned evenly (over the longest clip one every 38 ms). ACPitwall refuses more.</summary>
    public const int MaxSamplesPerCar = 400;
    /// <summary>Surrounding cars are thinned to this spacing (ms) ...</summary>
    public const long NearbySpacingMs = 100;
    /// <summary>... and further, down to this many samples (5 Hz over the longest clip), where the clip would get too large.</summary>
    public const int MinNearbySamples = 75;
    /// <summary>The most samples in a clip. One takes at most 74 bytes of JSON, so the event fits into a batch (<see cref="StewardEventStream.MaxBatchBytes"/>).</summary>
    public const int MaxSamplesPerClip = 6800;
    /// <summary>Incidents a car can open at once ...</summary>
    public const double OpenBurst = 3;
    /// <summary>... and one more every this long (ms).</summary>
    public const long OpenRefillMs = JoinMs;
    /// <summary>A sample this far (ms) behind the car's latest one is a clock discontinuity.</summary>
    public const long ClockJumpMs = 2000;

    private const long StillOpen = long.MaxValue;

    private struct CarState
    {
        /// <summary>The number of samples ever taken; sample n is at n % RingCapacity.</summary>
        public long Next;
        /// <summary>The first sample of the running part (this driver, this clock, this session).</summary>
        public long Start;
        public long LastTime;
        public double Tokens;
        public long RefilledAt;
    }

    /// <summary>A car in an incident: the samples Start to End (exclusive) of its ring, as far as they lie in the window.</summary>
    private struct Part
    {
        public ulong Guid;
        public long Start;
        public long End;
        public int Car;
        /// <summary>The least distance to an involved car at a collision (surrounding cars).</summary>
        public float Distance;
        public bool Left;
    }

    private struct Contact
    {
        public StewardIncidentContact Report;
        /// <summary>The report of the other client came (or this is it).</summary>
        public bool Paired;
    }

    private sealed class Incident
    {
        public bool Open;
        public int Car;
        public ulong Guid;
        public int Session;
        public int SessionIndex;
        public long First;
        public long Deadline;
        public readonly Part[] Involved = new Part[MaxInvolved];
        public int InvolvedCount;
        public readonly Part[] Nearby = new Part[MaxNearby];
        public int NearbyCount;
        public readonly Contact[] Contacts = new Contact[MaxContacts];
        public int ContactCount;

        public void Clear()
        {
            Open = false;
            InvolvedCount = 0;
            NearbyCount = 0;
            ContactCount = 0;
        }
    }

    private readonly Lock _lock = new();
    private readonly int _carCount;
    private readonly Func<long> _clock;
    private readonly IStewardIncidentSink _sink;
    // the driver of each car, kept also while disabled, so recording starts at once when enabled
    private readonly ulong[] _guids;
    private CarState[] _cars = [];
    private StewardClipSample[] _ring = [];
    private Incident[] _incidents = [];
    private volatile bool _enabled;
    private volatile int _open;

    /// <param name="carCount">The number of entry cars.</param>
    /// <param name="sendRateHz">The configured client send rate (CLIENT_SEND_INTERVAL_HZ).</param>
    /// <param name="clock">Server time in ms (collisions and deadlines).</param>
    /// <param name="sink">Takes the closed incidents.</param>
    public StewardIncidentRecorder(int carCount, int sendRateHz, Func<long> clock, IStewardIncidentSink sink)
    {
        _carCount = Math.Max(0, carCount);
        _clock = clock;
        _sink = sink;
        _guids = new ulong[_carCount];
        MinSpacingMs = SpacingShare * 1000.0 / Math.Clamp(sendRateHz, 1, MaxRateHz);
        RingCapacity = (int)Math.Ceiling(RingMs / MinSpacingMs) + 1;
    }

    /// <summary>The least time between two samples kept of a car (ms).</summary>
    public double MinSpacingMs { get; }
    /// <summary>Samples in the ring buffer of a car.</summary>
    public int RingCapacity { get; }
    /// <summary>The bytes the recorder holds once enabled (rings and incidents).</summary>
    public long FixedBytes => (long)_carCount * RingCapacity * Unsafe.SizeOf<StewardClipSample>()
                              + MaxOpenIncidents * ((MaxInvolved + MaxNearby) * Unsafe.SizeOf<Part>() + MaxContacts * Unsafe.SizeOf<Contact>());
    /// <summary>Whether the memory is allocated (only once the recorder was enabled).</summary>
    public bool Allocated => _incidents.Length > 0;
    /// <summary>Collisions that went into no incident since the start (car limit, all incidents in use).</summary>
    public long Refused { get; private set; }
    /// <summary>Open incidents.</summary>
    public int OpenIncidents => _open;

    /// <summary>
    /// Whether ACPitwall wants incidents. Off: nothing is recorded and open incidents are dropped. The memory is allocated
    /// when first switched on and kept.
    /// </summary>
    public bool Enabled
    {
        get => _enabled;
        set
        {
            lock (_lock)
            {
                if (value == _enabled)
                    return;
                if (value && !Allocated)
                {
                    _cars = new CarState[_carCount];
                    _ring = new StewardClipSample[_carCount * RingCapacity];
                    _incidents = new Incident[MaxOpenIncidents];
                    for (var i = 0; i < _incidents.Length; i++)
                        _incidents[i] = new Incident();
                    for (var i = 0; i < _cars.Length; i++)
                        _cars[i].Tokens = OpenBurst;
                }

                // either way nothing carries over: off drops what was open, on starts with empty histories
                foreach (var inc in _incidents)
                    inc.Clear();
                _open = 0;
                DropHistories();
                _enabled = value;
            }
        }
    }

    /// <summary>A driver connected (guid) or left (0): the car's history ends there, also for the open incidents it is in.</summary>
    public void ResetCar(int car, ulong guid)
    {
        if ((uint)car >= (uint)_carCount)
            return;
        lock (_lock)
        {
            _guids[car] = guid;
            // the token bucket stays with the car: reconnecting must not refill the incidents a client may open
            if (_cars.Length > 0)
                BeginPart(car);
        }
    }

    /// <summary>A new session: open incidents close now (with the session they started in), the histories are dropped.</summary>
    public void ResetSession()
    {
        List<StewardIncidentClip>? closed;
        lock (_lock)
        {
            if (!_enabled)
                return;
            closed = CloseWhere(_clock(), all: true);
            DropHistories();
        }
        Emit(closed);
    }

    /// <summary>Takes an accepted position update of a car (sample time in server ms). Allocates nothing.</summary>
    public void Update(int car, Vector3 position, Vector3 velocity, float heading, float spline, long timeMs)
    {
        if (!_enabled || (uint)car >= (uint)_carCount || !Finite(position) || !Finite(velocity))
            return;

        lock (_lock)
        {
            if (!_enabled || _guids[car] == 0)
                return;
            ref var c = ref _cars[car];

            if (c.Next > c.Start)
            {
                var step = timeMs - c.LastTime;
                if (step < -ClockJumpMs)
                    BeginPart(car); // the car's clock jumped back: its history does not line up with what comes
                else if (step < MinSpacingMs)
                    return; // the same moment, older, or faster than the spacing kept
            }

            _ring[At(car, c.Next++)] = new StewardClipSample { TimeMs = timeMs, Position = position, Velocity = velocity, Heading = heading, Spline = spline };
            c.LastTime = timeMs;
        }
    }

    /// <summary>
    /// A collision the car's client reported (otherCar null or otherGuid 0: the environment or a car without a connected
    /// driver, which is listed but not recorded). Returns whether it went into an incident.
    /// </summary>
    public bool Collision(int car, ulong guid, int? otherCar, ulong otherGuid, float speedKmh, Vector3 position, int session, int sessionIndex)
    {
        if (!_enabled || (uint)car >= (uint)_carCount || guid == 0)
            return false;

        List<StewardIncidentClip>? closed;
        bool taken;
        lock (_lock)
        {
            if (!_enabled)
                return false;
            var now = _clock();
            closed = CloseWhere(now, all: false);
            taken = Take(car, guid, otherCar, otherGuid, speedKmh, position, session, sessionIndex, now);
        }
        Emit(closed);
        return taken;
    }

    /// <summary>Closes the incidents whose time is up; call it regularly (also when no updates come).</summary>
    public void Poll()
    {
        if (_open == 0)
            return;
        List<StewardIncidentClip>? closed;
        lock (_lock)
            closed = CloseWhere(_clock(), all: false);
        Emit(closed);
    }

    private bool Take(int car, ulong guid, int? otherCar, ulong otherGuid, float speedKmh, Vector3 position, int session, int sessionIndex, long now)
    {
        if (_guids[car] != guid)
            return false; // a report of a driver the recorder does not know (yet)

        var other = otherCar is { } o && (uint)o < (uint)_carCount && o != car && otherGuid != 0 && _guids[o] == otherGuid ? o : -1;
        var incident = other >= 0 ? TakeMirrored(car, other, now) : null;
        var mirrored = incident != null;
        if (incident == null)
        {
            incident = JoinableOf(car, now);
            var second = other >= 0 ? JoinableOf(other, now) : null;
            if (incident != null && second != null && incident != second)
            {
                var (older, newer) = incident.First <= second.First ? (incident, second) : (second, incident);
                Merge(newer, older);
                incident = older;
            }
            incident ??= second;
        }

        if (incident == null)
        {
            incident = Array.Find(_incidents, i => !i.Open);
            if (incident == null || !TakeToken(ref _cars[car], now))
            {
                Refused++;
                return false;
            }

            incident.Open = true;
            incident.Car = car;
            incident.Guid = guid;
            incident.Session = session;
            incident.SessionIndex = sessionIndex;
            incident.First = now;
            incident.Deadline = now;
            _open++;
        }

        Involve(incident, car);
        if (other >= 0)
            Involve(incident, other);
        AddSurrounding(incident, position, now);
        if (incident.ContactCount < MaxContacts)
        {
            incident.Contacts[incident.ContactCount++] = new Contact
            {
                Report = new StewardIncidentContact(now, car, otherCar, speedKmh, position),
                Paired = mirrored,
            };
        }
        incident.Deadline = Math.Min(Math.Max(incident.Deadline, now + PostMs), incident.First + MaxIncidentMs);
        return true;
    }

    /// <summary>
    /// The incident with the report of the same contact by the other car, if this is the mirrored one. Each report has one
    /// counterpart, so cars that keep touching do not stay in an incident beyond <see cref="JoinMs"/>.
    /// </summary>
    private Incident? TakeMirrored(int car, int other, long now)
    {
        Incident? found = null;
        var at = -1;
        foreach (var inc in _incidents)
        {
            if (!inc.Open)
                continue;
            for (var k = 0; k < inc.ContactCount; k++)
            {
                ref var contact = ref inc.Contacts[k];
                if (contact.Paired || contact.Report.CarId != other || contact.Report.OtherCarId != car || now - contact.Report.TimeMs > MirrorMs)
                    continue;
                if (found == null || contact.Report.TimeMs < found.Contacts[at].Report.TimeMs)
                    (found, at) = (inc, k);
                break; // in time order: the first is the oldest
            }
        }

        if (found != null)
            found.Contacts[at].Paired = true;
        return found;
    }

    private static bool TakeToken(ref CarState c, long now)
    {
        c.Tokens = Math.Min(OpenBurst, c.Tokens + Math.Max(0, now - c.RefilledAt) / (double)OpenRefillMs);
        c.RefilledAt = now;
        if (c.Tokens < 1)
            return false;
        c.Tokens -= 1;
        return true;
    }

    /// <summary>The incident a collision of the car (its current driver) goes into: one it is involved in and that began at most <see cref="JoinMs"/> ago.</summary>
    private Incident? JoinableOf(int car, long now)
    {
        foreach (var inc in _incidents)
        {
            if (inc.Open && now - inc.First <= JoinMs && IsInvolved(inc, car))
                return inc;
        }
        return null;
    }

    /// <summary>Whether the car is recorded as an involved one with its current driver (and clock).</summary>
    private static bool IsInvolved(Incident inc, int car)
    {
        for (var k = 0; k < inc.InvolvedCount; k++)
        {
            if (inc.Involved[k].Car == car && inc.Involved[k].End == StillOpen)
                return true;
        }
        return false;
    }

    private Part RunningPart(int car, float distance) =>
        new() { Car = car, Guid = _guids[car], Start = _cars[car].Start, End = StillOpen, Distance = distance };

    /// <summary>Makes the car an involved one (with no room left it is recorded as a surrounding car).</summary>
    private void Involve(Incident inc, int car)
    {
        if (!IsInvolved(inc, car))
            AddInvolved(inc, RunningPart(car, 0));
    }

    private static void AddInvolved(Incident inc, Part part)
    {
        for (var k = 0; k < inc.InvolvedCount; k++)
        {
            if (SamePart(inc.Involved[k], part))
                return;
        }
        if (inc.InvolvedCount >= MaxInvolved)
        {
            part.Distance = 0;
            AddNearby(inc, part);
            return;
        }

        inc.Involved[inc.InvolvedCount++] = part;
        // a driver is never both: what was recorded of him as a surrounding car moves over
        for (var k = inc.NearbyCount - 1; k >= 0; k--)
        {
            var near = inc.Nearby[k];
            if (near.Car != part.Car || near.Guid != part.Guid)
                continue;
            inc.Nearby[k] = inc.Nearby[--inc.NearbyCount];
            if (!SamePart(near, part) && inc.InvolvedCount < MaxInvolved)
                inc.Involved[inc.InvolvedCount++] = near;
        }
    }

    /// <summary>Adds a surrounding car unless its driver is involved; with no room left the farthest one goes.</summary>
    private static void AddNearby(Incident inc, in Part part)
    {
        for (var k = 0; k < inc.InvolvedCount; k++)
        {
            if (inc.Involved[k].Car == part.Car && inc.Involved[k].Guid == part.Guid)
                return;
        }

        var farthest = -1;
        for (var k = 0; k < inc.NearbyCount; k++)
        {
            ref var near = ref inc.Nearby[k];
            if (SamePart(near, part))
            {
                near.Distance = Math.Min(near.Distance, part.Distance);
                return;
            }
            if (farthest < 0 || near.Distance > inc.Nearby[farthest].Distance)
                farthest = k;
        }

        if (inc.NearbyCount < MaxNearby)
            inc.Nearby[inc.NearbyCount++] = part;
        else if (part.Distance < inc.Nearby[farthest].Distance)
            inc.Nearby[farthest] = part;
    }

    private static bool SamePart(in Part a, in Part b) => a.Car == b.Car && a.Guid == b.Guid && a.Start == b.Start && a.End == b.End;

    /// <summary>Adds the cars within <see cref="NearbyRadius"/> of an involved car now (by their latest samples; the place of the collision counts when no involved car has any).</summary>
    private void AddSurrounding(Incident inc, Vector3 collision, long now)
    {
        Span<Vector2> centres = stackalloc Vector2[MaxInvolved];
        var count = 0;
        for (var k = 0; k < inc.InvolvedCount; k++)
        {
            if (inc.Involved[k].End == StillOpen && Position(inc.Involved[k].Car, now) is { } centre)
                centres[count++] = centre;
        }
        if (count == 0 && Finite(collision))
            centres[count++] = new Vector2(collision.X, collision.Z);

        for (var car = 0; car < _carCount; car++)
        {
            if (_guids[car] == 0 || Position(car, now) is not { } at)
                continue;
            var nearest = float.PositiveInfinity;
            for (var k = 0; k < count; k++)
                nearest = Math.Min(nearest, Vector2.Distance(centres[k], at));
            if (nearest <= NearbyRadius)
                AddNearby(inc, RunningPart(car, nearest));
        }
    }

    /// <summary>Where the car is (horizontally), null without a sample in the last <see cref="HistoryMs"/>.</summary>
    private Vector2? Position(int car, long now)
    {
        ref var c = ref _cars[car];
        if (c.Next == c.Start || c.LastTime < now - HistoryMs)
            return null;
        var position = _ring[At(car, c.Next - 1)].Position;
        return new Vector2(position.X, position.Z);
    }

    /// <summary>Moves the cars and collisions of incident src into dst (the older one), which keeps its first collision.</summary>
    private void Merge(Incident src, Incident dst)
    {
        for (var k = 0; k < src.InvolvedCount; k++)
            AddInvolved(dst, src.Involved[k]);
        for (var k = 0; k < src.NearbyCount; k++)
            AddNearby(dst, src.Nearby[k]);
        for (var k = 0; k < src.ContactCount && dst.ContactCount < MaxContacts; k++)
        {
            // in time order, stable: the first collision of the older incident stays first
            var contact = src.Contacts[k];
            var at = dst.ContactCount++;
            while (at > 0 && dst.Contacts[at - 1].Report.TimeMs > contact.Report.TimeMs)
            {
                dst.Contacts[at] = dst.Contacts[at - 1];
                at--;
            }
            dst.Contacts[at] = contact;
        }
        dst.Deadline = Math.Min(Math.Max(dst.Deadline, src.Deadline), dst.First + MaxIncidentMs);

        src.Clear();
        _open--;
    }

    /// <summary>The car's samples from now on are another part (other driver, other clock); the running one ends in the open incidents.</summary>
    private void BeginPart(int car)
    {
        ref var c = ref _cars[car];
        if (_open > 0)
        {
            var now = _clock();
            foreach (var inc in _incidents)
            {
                if (!inc.Open)
                    continue;
                // an incident that only waits for late updates is complete: the driver did not leave it early
                EndPart(inc.Involved.AsSpan(0, inc.InvolvedCount), car, c.Next, now < inc.Deadline);
                EndPart(inc.Nearby.AsSpan(0, inc.NearbyCount), car, c.Next, now < inc.Deadline);
            }
        }
        c.Start = c.Next;
    }

    private static void EndPart(Span<Part> parts, int car, long end, bool left)
    {
        foreach (ref var part in parts)
        {
            if (part.Car != car || part.End != StillOpen)
                continue;
            part.End = end;
            part.Left = left;
        }
    }

    private void DropHistories()
    {
        for (var i = 0; i < _cars.Length; i++)
            _cars[i].Start = _cars[i].Next;
    }

    /// <summary>Closes the incidents that are over (all: every open one, ending now at the latest), the oldest first.</summary>
    private List<StewardIncidentClip>? CloseWhere(long now, bool all)
    {
        List<StewardIncidentClip>? closed = null;
        if (_open == 0)
            return null;
        foreach (var inc in _incidents)
        {
            if (inc.Open && (all || inc.Deadline + LateMs <= now))
                (closed ??= []).Add(Close(inc, Math.Min(now, inc.Deadline)));
        }
        closed?.Sort((a, b) => a.TimeMs.CompareTo(b.TimeMs));
        return closed;
    }

    /// <summary>Builds the clip of the incident, ending at end, and frees it.</summary>
    private StewardIncidentClip Close(Incident inc, long end)
    {
        var from = inc.First - HistoryMs;
        var involved = inc.Involved.AsSpan(0, inc.InvolvedCount);
        var nearby = inc.Nearby.AsSpan(0, inc.NearbyCount);
        nearby.Sort((a, b) => a.Distance.CompareTo(b.Distance));

        var involvedSamples = 0;
        foreach (ref var part in involved)
            involvedSamples += Math.Min(Window(part, from, end).Count, MaxSamplesPerCar);
        var (perInvolved, perNearby) = SampleShares(involved.Length, involvedSamples, nearby.Length);

        var cars = new StewardIncidentTrack[involved.Length];
        for (var k = 0; k < cars.Length; k++)
            cars[k] = Track(involved[k], from, end, 0, perInvolved);
        var around = new StewardIncidentTrack[nearby.Length];
        for (var k = 0; k < around.Length; k++)
            around[k] = Track(nearby[k], from, end, NearbySpacingMs, perNearby);

        var contacts = new StewardIncidentContact[inc.ContactCount];
        for (var k = 0; k < contacts.Length; k++)
            contacts[k] = inc.Contacts[k].Report;

        var clip = new StewardIncidentClip(inc.Car, inc.Guid, inc.Session, inc.SessionIndex, inc.First, from, end, contacts, cars, around);
        inc.Clear();
        _open--;
        return clip;
    }

    /// <summary>
    /// The most samples per involved and per surrounding car, so that a clip has at most <see cref="MaxSamplesPerClip"/>:
    /// first the surrounding cars are thinned down to <see cref="MinNearbySamples"/>, then the involved ones.
    /// </summary>
    internal static (int Involved, int Nearby) SampleShares(int involved, int involvedSamples, int nearby)
    {
        const int full = (int)((HistoryMs + MaxIncidentMs) / NearbySpacingMs) + 1;
        var perNearby = nearby == 0 ? full : Math.Clamp((MaxSamplesPerClip - involvedSamples) / nearby, MinNearbySamples, full);
        var rest = MaxSamplesPerClip - nearby * perNearby;
        return (involvedSamples <= rest ? MaxSamplesPerCar : rest / involved, perNearby);
    }

    private StewardIncidentTrack Track(in Part part, long from, long end, long spacingMs, int max)
    {
        var (first, count) = Window(part, from, end);
        if (spacingMs > 0 && count > 1)
        {
            var span = _ring[At(part.Car, first + count - 1)].TimeMs - _ring[At(part.Car, first)].TimeMs;
            max = (int)Math.Min(max, span / spacingMs + 1);
        }

        // evenly, the first and the last always
        var samples = new StewardClipSample[Math.Min(count, Math.Max(max, 2))];
        for (var k = 0; k < samples.Length; k++)
            samples[k] = _ring[At(part.Car, first + Thinned(k, count, samples.Length))];
        return new StewardIncidentTrack(part.Car, part.Guid, part.Left, samples);
    }

    /// <summary>Which of count samples is number k of kept, picked evenly with the first and the last.</summary>
    internal static int Thinned(int k, int count, int kept) =>
        kept >= count ? k : (int)Math.Round(k * (count - 1) / (double)(kept - 1));

    /// <summary>The samples of the part that are still in the ring and lie within from and end (the times of a part ascend).</summary>
    private (long First, int Count) Window(in Part part, long from, long end)
    {
        var next = _cars[part.Car].Next;
        var hi = Math.Min(part.End, next);
        var lo = Math.Min(Math.Max(part.Start, next - RingCapacity), hi);
        var first = FirstAfter(part.Car, lo, hi, from - 1);
        return (first, (int)(FirstAfter(part.Car, first, hi, end) - first));
    }

    /// <summary>The first sample from lo to hi (exclusive) later than timeMs, hi if there is none.</summary>
    private long FirstAfter(int car, long lo, long hi, long timeMs)
    {
        while (lo < hi)
        {
            var mid = lo + (hi - lo) / 2;
            if (_ring[At(car, mid)].TimeMs > timeMs)
                hi = mid;
            else
                lo = mid + 1;
        }
        return lo;
    }

    /// <summary>Where sample number n of the car is in the ring buffers.</summary>
    private int At(int car, long n) => car * RingCapacity + (int)(n % RingCapacity);

    private void Emit(List<StewardIncidentClip>? closed)
    {
        if (closed == null)
            return;
        foreach (var clip in closed)
            _sink.Incident(clip);
    }

    private static bool Finite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
}

/// <summary>A car of the server event incident: the driver at the time of the collision and its movement.</summary>
internal sealed record StewardIncidentCar(int CarId, string Guid, StewardClipSamples Samples)
{
    /// <summary>True: the driver left (or the car changed hands, or its clock jumped) before the clip ended; its samples end there.</summary>
    public bool? Left { get; init; }
}

/// <summary>
/// The samples of a car in the server event incident, written compactly as an array of numeric arrays
/// <c>[t, x, y, z, vx, vy, vz, heading, spline]</c> (docs/acpitwall-bridge.md, "Incidents"): t in ms relative to the
/// event's serverTimeMs, positions rounded to 0.01 m, velocities to 0.1 m/s, heading to 0.001 rad (wrapped into
/// -pi..pi), spline to 0.00001. A value that is not finite or out of range is null.
/// </summary>
[JsonConverter(typeof(StewardClipSamplesConverter))]
internal sealed class StewardClipSamples(StewardClipSample[] samples, long baseMs)
{
    public StewardClipSample[] Samples { get; } = samples;
    public long BaseMs { get; } = baseMs;
}

/// <summary>The collisions of the server event incident, written as <c>[t, carId, otherCarId, speedKmh, x, y, z]</c> each (t relative to serverTimeMs, otherCarId null: the environment).</summary>
[JsonConverter(typeof(StewardIncidentContactsConverter))]
internal sealed class StewardIncidentContacts(StewardIncidentContact[] contacts, long baseMs)
{
    public StewardIncidentContact[] Contacts { get; } = contacts;
    public long BaseMs { get; } = baseMs;
}

internal static class StewardClipJson
{
    /// <summary>Positions beyond this (m) are not plausible (position updates beyond 100 km are refused anyway).</summary>
    public const float MaxPosition = 100_000;
    public const float MaxVelocity = 1000;

    public static void Number(Utf8JsonWriter writer, float value, int decimals, float max)
    {
        if (!float.IsFinite(value) || MathF.Abs(value) > max)
            writer.WriteNullValue();
        else
            writer.WriteNumberValue((float)Math.Round(value, decimals, MidpointRounding.AwayFromZero));
    }

    public static void Heading(Utf8JsonWriter writer, float heading)
    {
        if (!float.IsFinite(heading))
        {
            writer.WriteNullValue();
            return;
        }
        Number(writer, (float)Math.IEEERemainder(heading, 2 * Math.PI), 3, 4);
    }

    public static void Spline(Utf8JsonWriter writer, float spline)
    {
        if (!float.IsFinite(spline) || spline < 0 || spline > 1)
            writer.WriteNullValue();
        else
            writer.WriteNumberValue((float)Math.Round(spline, 5, MidpointRounding.AwayFromZero));
    }
}

internal sealed class StewardClipSamplesConverter : JsonConverter<StewardClipSamples>
{
    public override StewardClipSamples Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        throw new NotSupportedException();

    public override void Write(Utf8JsonWriter writer, StewardClipSamples value, JsonSerializerOptions options)
    {
        writer.WriteStartArray();
        foreach (var s in value.Samples)
        {
            writer.WriteStartArray();
            writer.WriteNumberValue(s.TimeMs - value.BaseMs);
            StewardClipJson.Number(writer, s.Position.X, 2, StewardClipJson.MaxPosition);
            StewardClipJson.Number(writer, s.Position.Y, 2, StewardClipJson.MaxPosition);
            StewardClipJson.Number(writer, s.Position.Z, 2, StewardClipJson.MaxPosition);
            StewardClipJson.Number(writer, s.Velocity.X, 1, StewardClipJson.MaxVelocity);
            StewardClipJson.Number(writer, s.Velocity.Y, 1, StewardClipJson.MaxVelocity);
            StewardClipJson.Number(writer, s.Velocity.Z, 1, StewardClipJson.MaxVelocity);
            StewardClipJson.Heading(writer, s.Heading);
            StewardClipJson.Spline(writer, s.Spline);
            writer.WriteEndArray();
        }
        writer.WriteEndArray();
    }
}

internal sealed class StewardIncidentContactsConverter : JsonConverter<StewardIncidentContacts>
{
    public override StewardIncidentContacts Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        throw new NotSupportedException();

    public override void Write(Utf8JsonWriter writer, StewardIncidentContacts value, JsonSerializerOptions options)
    {
        writer.WriteStartArray();
        foreach (var c in value.Contacts)
        {
            writer.WriteStartArray();
            writer.WriteNumberValue(c.TimeMs - value.BaseMs);
            writer.WriteNumberValue(c.CarId);
            if (c.OtherCarId is { } other)
                writer.WriteNumberValue(other);
            else
                writer.WriteNullValue();
            StewardClipJson.Number(writer, c.SpeedKmh, 1, 10_000);
            StewardClipJson.Number(writer, c.Position.X, 2, StewardClipJson.MaxPosition);
            StewardClipJson.Number(writer, c.Position.Y, 2, StewardClipJson.MaxPosition);
            StewardClipJson.Number(writer, c.Position.Z, 2, StewardClipJson.MaxPosition);
            writer.WriteEndArray();
        }
        writer.WriteEndArray();
    }
}
