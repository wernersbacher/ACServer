using System;
using System.Collections.Generic;
using System.Numerics;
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

/// <summary>The movement of one involved car in an incident: the driver at the time of the collision, whether the driver left (or the car changed hands) before the clip ended, and the samples, oldest first.</summary>
internal sealed record StewardIncidentTrack(int CarId, ulong Guid, bool Left, StewardClipSample[] Samples);

/// <summary>
/// A closed incident of <see cref="StewardIncidentRecorder"/>: the car that reported the first collision (with its
/// driver, bridge session and session index at that moment), the time of the first collision (server ms), the clip
/// window (server ms), the collisions and the movement of the involved cars.
/// </summary>
internal sealed record StewardIncidentClip(int CarId, ulong Guid, int Session, int SessionIndex, long TimeMs, long FromMs, long ToMs,
    StewardIncidentContact[] Contacts, StewardIncidentTrack[] Cars);

/// <summary>Takes the incidents of <see cref="StewardIncidentRecorder"/>. Called without the recorder's lock held, only when an incident closed.</summary>
internal interface IStewardIncidentSink
{
    void Incident(StewardIncidentClip clip);
}

/// <summary>
/// Records short clips of collisions for ACPitwall's Steward (docs/acpitwall-bridge.md, "Incidents"). While enabled it
/// keeps the last <see cref="HistoryMs"/> of position samples of every connected car in a ring buffer per car. A
/// collision opens an incident with the reporting car and the other car (if any, and only with a connected driver):
/// their history is copied into a participant slot and their samples are appended until the incident closes,
/// <see cref="PostMs"/> after its latest collision but at most <see cref="MaxIncidentMs"/> after its first. A collision
/// of a car already in an open incident (the mirrored report of the other client, repeated contacts, a pile-up) goes
/// into that incident; one connecting two open incidents merges them into the older one.
///
/// A collision that comes more than <see cref="SplitAfterMs"/> after the first one of an open incident would have too
/// little time left in it to show its aftermath. It closes the open incidents of its two cars that are that old (their
/// clips end now and are emitted before the new one's) and goes into the younger open incident of the other car if there
/// is one, else into a new incident. A new one takes a token of the reporting car as always; without one the collision stays
/// in the old incident (two old ones merge), so it is never lost. Room is no reason to stay: closing frees an incident
/// and the slot of a car in it. So every collision in an incident has its aftermath for at least
/// <see cref="MaxIncidentMs"/> - <see cref="SplitAfterMs"/>, unless the incident is closed early or no token is left.
///
/// Memory is fixed and allocated once, when the recorder is first enabled; an update allocates nothing. The spacing of
/// the samples kept is at least <see cref="MinSpacingMs"/> (three quarters of the configured client send interval, at
/// most <see cref="MaxRateHz"/>), so a client that sends faster than configured cannot shorten its history:
/// <list type="bullet">
/// <item>ring per car: <see cref="RingCapacity"/> = ceil(<see cref="HistoryMs"/> / spacing) + 1 samples of 40 bytes
/// (30 Hz: 201 samples, 8 KB; at most 401 samples, 16 KB at 60 Hz and more);</item>
/// <item>participant slots: <see cref="MaxSlots"/> of <see cref="SlotCapacity"/> = <see cref="RingCapacity"/> +
/// ceil(<see cref="MaxIncidentMs"/> / spacing) + 1 samples (30 Hz: 48 × 602 × 40 B = 1.2 MB; at most 48 × 1202 × 40 B =
/// 2.3 MB);</item>
/// <item>worst case: 255 cars at 60 Hz: 4.1 MB + 2.3 MB; 24 cars at 30 Hz: 193 KB + 1.2 MB.</item>
/// </list>
///
/// Samples are taken only from accepted position updates (the caller hands in the applied ones), with a sample time
/// that never runs backwards; one more than <see cref="ClockJumpMs"/> behind the latest one is a clock discontinuity
/// and drops the car's history (and ends its part of an open incident). Limits: <see cref="MaxOpenIncidents"/> open
/// incidents, <see cref="MaxParticipants"/> cars per incident (<see cref="MaxSlots"/> in all), <see cref="MaxContacts"/>
/// collisions listed per incident, and a car opens at most <see cref="OpenBurst"/> incidents at once and one more every
/// <see cref="OpenRefillMs"/> (a token bucket; joining an open incident is free). Thread safe (one lock).
/// </summary>
internal sealed class StewardIncidentRecorder
{
    /// <summary>How much history before a collision a clip has (ms), the span of the ring buffer of a car.</summary>
    public const long HistoryMs = 5000;
    /// <summary>How long after its latest collision an incident is recorded (ms) ...</summary>
    public const long PostMs = 8000;
    /// <summary>... but at most this long after its first (ms): a clip spans at most <see cref="HistoryMs"/> + this. ACPitwall refuses a clip that ends later than 10 s after its first collision.</summary>
    public const long MaxIncidentMs = 10_000;
    /// <summary>A collision later than this after the first one of an open incident (ms) closes it and goes into another.</summary>
    public const long SplitAfterMs = 5000;
    /// <summary>The highest client send rate recorded at full rate (Hz); faster updates are thinned.</summary>
    public const int MaxRateHz = 60;
    /// <summary>The spacing kept is this share of the send interval, so jitter and a slightly faster client lose nothing.</summary>
    public const double SpacingShare = 0.75;
    /// <summary>Open incidents. One stays open for 8 to 10 s, so this allows about two new ones per second; all of them fit into the event queue (<see cref="StewardEventQueue.MaxQueuedIncidents"/>) when a new session closes them at once.</summary>
    public const int MaxOpenIncidents = 16;
    public const int MaxParticipants = 8;
    /// <summary>Recorded cars in all open incidents (three per incident on average).</summary>
    public const int MaxSlots = 48;
    public const int MaxContacts = 64;
    /// <summary>
    /// The most samples per car in an emitted clip (more are thinned evenly), so the event stays far below the body limit.
    /// Over the longest clip (15 s) that is one every 38 ms on average and never a gap above 75 ms for a steady sender.
    /// </summary>
    public const int MaxSamplesPerCar = 400;
    /// <summary>Incidents a car can open at once ...</summary>
    public const double OpenBurst = 3;
    /// <summary>... and one more every this long (ms).</summary>
    public const long OpenRefillMs = 20_000;
    /// <summary>A sample this far (ms) behind the car's latest one is a clock discontinuity.</summary>
    public const long ClockJumpMs = 2000;

    private struct CarState
    {
        public int Next;
        public int Count;
        public long LastTime;
        public int Slot;
        public double Tokens;
        public long RefilledAt;
    }

    private struct Slot
    {
        public bool Used;
        public int Car;
        public ulong Guid;
        public int Count;
        public bool Ended;
        public bool Left;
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
        public readonly int[] Slots = new int[MaxParticipants];
        public int SlotCount;
        public readonly StewardIncidentContact[] Contacts = new StewardIncidentContact[MaxContacts];
        public int ContactCount;
    }

    private readonly Lock _lock = new();
    private readonly int _carCount;
    private readonly Func<long> _clock;
    private readonly IStewardIncidentSink _sink;
    // the driver of each car, kept also while disabled, so recording starts at once when enabled
    private readonly ulong[] _guids;
    private CarState[] _cars = [];
    private StewardClipSample[] _ring = [];
    private Slot[] _slots = [];
    private StewardClipSample[] _slotSamples = [];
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
        RingCapacity = (int)Math.Ceiling(HistoryMs / MinSpacingMs) + 1;
        SlotCapacity = RingCapacity + (int)Math.Ceiling(MaxIncidentMs / MinSpacingMs) + 1;
    }

    /// <summary>The least time between two samples kept of a car (ms).</summary>
    public double MinSpacingMs { get; }
    /// <summary>Samples in the ring buffer of a car.</summary>
    public int RingCapacity { get; }
    /// <summary>Samples in a participant slot.</summary>
    public int SlotCapacity { get; }
    /// <summary>The bytes the recorder holds once enabled (rings and slots).</summary>
    public long FixedBytes => (long)(_carCount * RingCapacity + MaxSlots * SlotCapacity) * System.Runtime.CompilerServices.Unsafe.SizeOf<StewardClipSample>();
    /// <summary>Whether the rings and slots are allocated (only once the recorder was enabled).</summary>
    public bool Allocated => _incidents.Length > 0;
    /// <summary>Collisions that went into no incident since the start (car limit, all incidents or slots in use).</summary>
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
                    _slots = new Slot[MaxSlots];
                    _slotSamples = new StewardClipSample[MaxSlots * SlotCapacity];
                    _incidents = new Incident[MaxOpenIncidents];
                    for (var i = 0; i < _incidents.Length; i++)
                        _incidents[i] = new Incident();
                    for (var i = 0; i < _cars.Length; i++)
                        _cars[i] = new CarState { Slot = -1, Tokens = OpenBurst };
                }

                // either way nothing carries over: off drops what was open, on starts with empty histories
                for (var i = 0; i < _incidents.Length; i++)
                    Free(i);
                for (var i = 0; i < _cars.Length; i++)
                {
                    _cars[i].Count = 0;
                    _cars[i].Next = 0;
                    _cars[i].Slot = -1;
                }
                _enabled = value;
            }
        }
    }

    /// <summary>A driver connected (guid) or left (0): the car's history is dropped, its part of an open incident ends there.</summary>
    public void ResetCar(int car, ulong guid)
    {
        if ((uint)car >= (uint)_carCount)
            return;
        lock (_lock)
        {
            _guids[car] = guid;
            if (_cars.Length == 0)
                return;
            ref var c = ref _cars[car];
            EndSlot(ref c, left: true);
            // the token bucket stays with the car: reconnecting must not refill the incidents a client may open
            c = new CarState { Slot = -1, Tokens = c.Tokens, RefilledAt = c.RefilledAt };
        }
    }

    /// <summary>A new session: open incidents close now (with the session they started in), the histories are dropped.</summary>
    public void ResetSession()
    {
        List<StewardIncidentClip>? closed = null;
        lock (_lock)
        {
            if (!_enabled)
                return;
            var now = _clock();
            for (var i = 0; i < _incidents.Length; i++)
            {
                if (_incidents[i].Open)
                    (closed ??= []).Add(Close(i, Math.Min(now, _incidents[i].Deadline)));
            }
            for (var i = 0; i < _cars.Length; i++)
            {
                _cars[i].Count = 0;
                _cars[i].Next = 0;
            }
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
            if (!_enabled)
                return;
            if (_guids[car] == 0)
                return;
            ref var c = ref _cars[car];

            if (c.Count > 0)
            {
                var step = timeMs - c.LastTime;
                if (step < -ClockJumpMs)
                {
                    // the car's clock jumped back: its history does not line up with what comes
                    c.Count = 0;
                    c.Next = 0;
                    EndSlot(ref c, left: true);
                }
                else if (step < MinSpacingMs)
                    return; // the same moment, older, or faster than the spacing kept
            }

            var sample = new StewardClipSample { TimeMs = timeMs, Position = position, Velocity = velocity, Heading = heading, Spline = spline };
            _ring[car * RingCapacity + c.Next] = sample;
            c.Next = (c.Next + 1) % RingCapacity;
            if (c.Count < RingCapacity)
                c.Count++;
            c.LastTime = timeMs;

            if (c.Slot >= 0)
            {
                ref var s = ref _slots[c.Slot];
                if (s.Count < SlotCapacity)
                    _slotSamples[c.Slot * SlotCapacity + s.Count++] = sample;
            }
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

        List<StewardIncidentClip>? closed = null;
        bool taken;
        lock (_lock)
        {
            if (!_enabled)
                return false;
            var now = _clock();
            closed = Expire(now);
            taken = Take(car, guid, otherCar, otherGuid, speedKmh, position, session, sessionIndex, now, ref closed);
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
            closed = Expire(_clock());
        Emit(closed);
    }

    private bool Take(int car, ulong guid, int? otherCar, ulong otherGuid, float speedKmh, Vector3 position, int session, int sessionIndex, long now,
        ref List<StewardIncidentClip>? closed)
    {
        if (_guids[car] != guid)
            return false; // a report of a driver the recorder does not know (yet)

        var other = otherCar is { } o && (uint)o < (uint)_carCount && o != car && otherGuid != 0 && _guids[o] == otherGuid ? o : -1;
        var a = IncidentOf(car);
        var b = other >= 0 ? IncidentOf(other) : -1;

        var paid = false;
        if (TooOld(a, now) || TooOld(b, now))
        {
            // too little time is left in an old incident: the collision goes into the young one of the other car or a new one
            var young = (a >= 0 && !TooOld(a, now)) || (b >= 0 && !TooOld(b, now));
            if (young || (paid = TakeToken(ref _cars[car], now)))
            {
                CloseTooOld(a, b, now, ref closed);
                a = IncidentOf(car);
                b = other >= 0 ? IncidentOf(other) : -1;
            }
        }

        int target;
        if (a < 0 && b < 0)
        {
            target = Array.FindIndex(_incidents, i => !i.Open);
            if (target < 0 || FreeSlot() < 0 || !(paid || TakeToken(ref _cars[car], now)))
            {
                Refused++;
                return false;
            }

            var inc = _incidents[target];
            inc.Open = true;
            inc.Car = car;
            inc.Guid = guid;
            inc.Session = session;
            inc.SessionIndex = sessionIndex;
            inc.First = now;
            inc.Deadline = now;
            inc.SlotCount = 0;
            inc.ContactCount = 0;
            _open++;
        }
        else if (a >= 0 && b >= 0 && a != b)
        {
            var (older, newer) = _incidents[a].First <= _incidents[b].First ? (a, b) : (b, a);
            Merge(newer, older);
            target = older;
        }
        else
            target = a >= 0 ? a : b;

        var incident = _incidents[target];
        if (IncidentOf(car) != target)
            Join(target, car);
        if (other >= 0 && IncidentOf(other) != target)
            Join(target, other);
        if (incident.ContactCount < MaxContacts)
            incident.Contacts[incident.ContactCount++] = new StewardIncidentContact(now, car, otherCar, speedKmh, position);
        incident.Deadline = Math.Min(Math.Max(incident.Deadline, now + PostMs), incident.First + MaxIncidentMs);
        return true;
    }

    /// <summary>Whether the incident (-1: none) started too long ago to take another collision.</summary>
    private bool TooOld(int incident, long now) => incident >= 0 && now - _incidents[incident].First > SplitAfterMs;

    /// <summary>Closes those of the incidents a and b that are too old, the older one first; their clips end now.</summary>
    private void CloseTooOld(int a, int b, long now, ref List<StewardIncidentClip>? closed)
    {
        if (a >= 0 && b >= 0 && _incidents[b].First < _incidents[a].First)
            (a, b) = (b, a);
        if (TooOld(a, now))
            (closed ??= []).Add(Close(a, now));
        if (b != a && TooOld(b, now))
            (closed ??= []).Add(Close(b, now));
    }

    private bool TakeToken(ref CarState c, long now)
    {
        c.Tokens = Math.Min(OpenBurst, c.Tokens + Math.Max(0, now - c.RefilledAt) / (double)OpenRefillMs);
        c.RefilledAt = now;
        if (c.Tokens < 1)
            return false;
        c.Tokens -= 1;
        return true;
    }

    /// <summary>The open incident the car (its current driver) is recorded in, -1: none.</summary>
    private int IncidentOf(int car)
    {
        var slot = _cars[car].Slot;
        if (slot < 0)
            return -1;
        for (var i = 0; i < _incidents.Length; i++)
        {
            var inc = _incidents[i];
            if (!inc.Open)
                continue;
            for (var k = 0; k < inc.SlotCount; k++)
            {
                if (inc.Slots[k] == slot)
                    return i;
            }
        }
        return -1;
    }

    private int FreeSlot()
    {
        for (var i = 0; i < _slots.Length; i++)
        {
            if (!_slots[i].Used)
                return i;
        }
        return -1;
    }

    /// <summary>Adds the car to the incident with its history since <see cref="HistoryMs"/> before the first collision (no room: it is not recorded).</summary>
    private void Join(int incident, int car)
    {
        var inc = _incidents[incident];
        var slot = FreeSlot();
        if (inc.SlotCount >= MaxParticipants || slot < 0)
            return;

        ref var c = ref _cars[car];
        ref var s = ref _slots[slot];
        s = new Slot { Used = true, Car = car, Guid = _guids[car] };
        var from = inc.First - HistoryMs;
        var oldest = (c.Next - c.Count + RingCapacity) % RingCapacity;
        for (var k = 0; k < c.Count; k++)
        {
            ref var sample = ref _ring[car * RingCapacity + (oldest + k) % RingCapacity];
            if (sample.TimeMs >= from)
                _slotSamples[slot * SlotCapacity + s.Count++] = sample;
        }

        c.Slot = slot;
        inc.Slots[inc.SlotCount++] = slot;
    }

    /// <summary>Moves the cars and collisions of incident from into incident into (the older one), which keeps its first collision.</summary>
    private void Merge(int from, int into)
    {
        var src = _incidents[from];
        var dst = _incidents[into];
        for (var k = 0; k < src.SlotCount; k++)
        {
            var slot = src.Slots[k];
            if (dst.SlotCount < MaxParticipants)
                dst.Slots[dst.SlotCount++] = slot;
            else
                FreeSlotOf(slot);
        }
        for (var k = 0; k < src.ContactCount && dst.ContactCount < MaxContacts; k++)
        {
            // in time order, stable: the first collision of the older incident stays first
            var contact = src.Contacts[k];
            var at = dst.ContactCount++;
            while (at > 0 && dst.Contacts[at - 1].TimeMs > contact.TimeMs)
            {
                dst.Contacts[at] = dst.Contacts[at - 1];
                at--;
            }
            dst.Contacts[at] = contact;
        }
        dst.Deadline = Math.Min(Math.Max(dst.Deadline, src.Deadline), dst.First + MaxIncidentMs);

        src.SlotCount = 0;
        src.ContactCount = 0;
        src.Open = false;
        _open--;
    }

    private void FreeSlotOf(int slot)
    {
        ref var s = ref _slots[slot];
        if (s.Used && !s.Ended && _cars[s.Car].Slot == slot)
            _cars[s.Car].Slot = -1;
        s = default;
    }

    /// <summary>The car's part of its open incident ends (its driver left, or its clock jumped).</summary>
    private void EndSlot(ref CarState c, bool left)
    {
        if (c.Slot < 0)
            return;
        _slots[c.Slot].Ended = true;
        _slots[c.Slot].Left = left;
        c.Slot = -1;
    }

    private List<StewardIncidentClip>? Expire(long now)
    {
        List<StewardIncidentClip>? closed = null;
        if (_open == 0)
            return null;
        for (var i = 0; i < _incidents.Length; i++)
        {
            if (_incidents[i].Open && _incidents[i].Deadline <= now)
                (closed ??= []).Add(Close(i, _incidents[i].Deadline));
        }
        return closed;
    }

    /// <summary>Builds the clip of the incident, ending at end, and frees it.</summary>
    private StewardIncidentClip Close(int incident, long end)
    {
        var inc = _incidents[incident];
        var from = inc.First - HistoryMs;
        var cars = new StewardIncidentTrack[inc.SlotCount];
        for (var k = 0; k < inc.SlotCount; k++)
        {
            var slot = inc.Slots[k];
            ref var s = ref _slots[slot];
            var span = new ReadOnlySpan<StewardClipSample>(_slotSamples, slot * SlotCapacity, s.Count);
            var first = 0;
            while (first < span.Length && span[first].TimeMs < from)
                first++;
            var last = span.Length;
            while (last > first && span[last - 1].TimeMs > end)
                last--;
            cars[k] = new StewardIncidentTrack(s.Car, s.Guid, s.Left, Thin(span[first..last], MaxSamplesPerCar));
        }

        var clip = new StewardIncidentClip(inc.Car, inc.Guid, inc.Session, inc.SessionIndex, inc.First, from, end,
            inc.Contacts.AsSpan(0, inc.ContactCount).ToArray(), cars);
        Free(incident);
        return clip;
    }

    private void Free(int incident)
    {
        var inc = _incidents[incident];
        for (var k = 0; k < inc.SlotCount; k++)
            FreeSlotOf(inc.Slots[k]);
        inc.SlotCount = 0;
        inc.ContactCount = 0;
        if (inc.Open)
        {
            inc.Open = false;
            _open--;
        }
    }

    /// <summary>At most max samples, picked evenly (the first and the last always).</summary>
    internal static StewardClipSample[] Thin(ReadOnlySpan<StewardClipSample> samples, int max)
    {
        if (samples.Length <= max)
            return samples.ToArray();
        var thinned = new StewardClipSample[max];
        for (var k = 0; k < max; k++)
            thinned[k] = samples[(int)Math.Round(k * (samples.Length - 1) / (double)(max - 1))];
        return thinned;
    }

    private void Emit(List<StewardIncidentClip>? closed)
    {
        if (closed == null)
            return;
        foreach (var clip in closed)
            _sink.Incident(clip);
    }

    private static bool Finite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
}

/// <summary>An involved car of the server event incident: the driver at the time of the collision and its movement.</summary>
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
