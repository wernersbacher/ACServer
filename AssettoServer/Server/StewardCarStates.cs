using System;
using System.Buffers.Binary;
using System.Numerics;
using System.Threading;
using AssettoServer.Shared.Model;
using AssettoServer.Shared.Network.Packets.Outgoing;

namespace AssettoServer.Server;

/// <summary>One position update of a car for ACPitwall's 3D view, with the precision it is sent in (docs/acpitwall-bridge.md, "Car states").</summary>
internal struct StewardCarState
{
    public const byte BrakeLights = 1;
    public const byte HeadLights = 2;

    /// <summary>When the car was in this state (server ms) and when the update was taken.</summary>
    public long TimeMs;
    public long TakenMs;
    public Vector3 Position;
    public Half Heading, Pitch, Roll;
    public Half VelocityX, VelocityY, VelocityZ;
    public float Spline;
    public ushort EngineRpm;
    public ushort MotionId;
    public byte Car;
    public byte Flags;
    public byte WheelFL, WheelFR, WheelRL, WheelRR;
    public byte Steer;
    public byte Gear;
    public byte Gas;

    public readonly float Speed => new Vector3((float)VelocityX, (float)VelocityY, (float)VelocityZ).Length();

    /// <summary>
    /// The state after a position update was applied; false if there is nothing to send: no position yet (a status without
    /// an update, the car still at the origin) or a value that is not finite (also only as f16).
    /// </summary>
    public static bool TryCreate(byte car, CarStatus status, bool forceLights, long serverTimeMs, out StewardCarState state)
    {
        var position = status.Position;
        var rotation = status.Rotation;
        var velocity = status.Velocity;
        var time = status.Timestamp;
        state = new StewardCarState
        {
            TimeMs = serverTimeMs - time > CarMotion.MaxSampleAgeMs ? serverTimeMs : time,
            TakenMs = serverTimeMs,
            Position = position,
            Heading = (Half)rotation.X,
            Pitch = (Half)rotation.Y,
            Roll = (Half)rotation.Z,
            VelocityX = (Half)velocity.X,
            VelocityY = (Half)velocity.Y,
            VelocityZ = (Half)velocity.Z,
            Spline = status.NormalizedPosition,
            EngineRpm = status.EngineRpm,
            Car = car,
            Flags = (byte)(((status.StatusFlag & CarStatusFlags.BrakeLightsOn) != 0 ? BrakeLights : 0) |
                           (forceLights || (status.StatusFlag & CarStatusFlags.LightsOn) != 0 ? HeadLights : 0)),
            WheelFL = status.TyreAngularSpeed[0],
            WheelFR = status.TyreAngularSpeed[1],
            WheelRL = status.TyreAngularSpeed[2],
            WheelRR = status.TyreAngularSpeed[3],
            Steer = status.SteerAngle,
            Gear = status.Gear,
            Gas = status.Gas,
        };
        return time != 0 && (position.X != 0 || position.Z != 0)
            && float.IsFinite(position.X) && float.IsFinite(position.Y) && float.IsFinite(position.Z) && float.IsFinite(state.Spline)
            && Half.IsFinite(state.Heading) && Half.IsFinite(state.Pitch) && Half.IsFinite(state.Roll)
            && Half.IsFinite(state.VelocityX) && Half.IsFinite(state.VelocityY) && Half.IsFinite(state.VelocityZ);
    }
}

/// <summary>The body of POST /positions, version 1 (little endian).</summary>
internal static class StewardCarStateBatch
{
    public const byte Version = 1;
    public const int HeaderBytes = 24;
    public const int EntryBytes = 44;

    public static byte[] Encode(ReadOnlySpan<StewardCarState> states, int session, long serverTimeMs, long wallTimeMs)
    {
        var body = new byte[HeaderBytes + states.Length * EntryBytes];
        var header = body.AsSpan(0, HeaderBytes);
        header[0] = Version;
        BinaryPrimitives.WriteUInt16LittleEndian(header[2..], (ushort)states.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(header[4..], (uint)session);
        BinaryPrimitives.WriteInt64LittleEndian(header[8..], serverTimeMs);
        BinaryPrimitives.WriteInt64LittleEndian(header[16..], wallTimeMs);
        for (var i = 0; i < states.Length; i++)
            Encode(body.AsSpan(HeaderBytes + i * EntryBytes, EntryBytes), in states[i], serverTimeMs);
        return body;
    }

    private static void Encode(Span<byte> entry, in StewardCarState state, long serverTimeMs)
    {
        entry[0] = state.Car;
        entry[1] = state.Flags;
        BinaryPrimitives.WriteUInt16LittleEndian(entry[2..], state.MotionId);
        BinaryPrimitives.WriteInt16LittleEndian(entry[4..], (short)Math.Clamp(state.TimeMs - serverTimeMs, short.MinValue, short.MaxValue));
        BinaryPrimitives.WriteSingleLittleEndian(entry[6..], state.Position.X);
        BinaryPrimitives.WriteSingleLittleEndian(entry[10..], state.Position.Y);
        BinaryPrimitives.WriteSingleLittleEndian(entry[14..], state.Position.Z);
        BinaryPrimitives.WriteHalfLittleEndian(entry[18..], state.Heading);
        BinaryPrimitives.WriteHalfLittleEndian(entry[20..], state.Pitch);
        BinaryPrimitives.WriteHalfLittleEndian(entry[22..], state.Roll);
        BinaryPrimitives.WriteHalfLittleEndian(entry[24..], state.VelocityX);
        BinaryPrimitives.WriteHalfLittleEndian(entry[26..], state.VelocityY);
        BinaryPrimitives.WriteHalfLittleEndian(entry[28..], state.VelocityZ);
        entry[30] = state.WheelFL;
        entry[31] = state.WheelFR;
        entry[32] = state.WheelRL;
        entry[33] = state.WheelRR;
        entry[34] = state.Steer;
        entry[35] = state.Gear;
        entry[36] = state.Gas;
        BinaryPrimitives.WriteUInt16LittleEndian(entry[38..], state.EngineRpm);
        BinaryPrimitives.WriteSingleLittleEndian(entry[40..], state.Spline);
    }
}

/// <summary>
/// Collects the car states between two batches. It holds at most <see cref="Capacity"/> (one batch): with more the oldest
/// go, so a slow receiver costs old samples and nothing else. An update allocates nothing and holds the lock only for a
/// copy; the memory is allocated when the states are first asked for.
/// </summary>
internal sealed class StewardCarStateRecorder
{
    /// <summary>The most samples of a batch; the protocol allows no more.</summary>
    public const int Capacity = 1024;
    /// <summary>The least average time between two samples of a car (20 Hz).</summary>
    public const int IntervalMs = 50;

    private struct CarState
    {
        /// <summary>A car gets a new status when its driver leaves and when the session changes, as in the replay (ReplayMotionIds).</summary>
        public CarStatus? Status;
        public long TimeMs;
        public long DueMs;
        public Vector3 Position;
        public float Speed;
        public ushort MotionId;
    }

    private readonly Lock _lock = new();
    private readonly int _carCount;
    private CarState[] _cars = [];
    private StewardCarState[] _waiting = [];
    private int _first;
    private int _count;
    private int _session;
    private ushort _lastMotionId; // wraps; never reset, so an id does not come back for another drive soon
    private volatile bool _enabled;

    public StewardCarStateRecorder(int carCount) => _carCount = carCount;

    /// <summary>Samples lost because nobody took them in time.</summary>
    public long Dropped { get; private set; }

    /// <summary>Whether ACPitwall wants the states. Switching starts afresh: nothing waits, every car starts a new drive.</summary>
    public bool Enabled
    {
        get => _enabled;
        set
        {
            lock (_lock)
            {
                if (value == _enabled)
                    return;
                if (value && _waiting.Length == 0)
                {
                    _cars = new CarState[_carCount];
                    _waiting = new StewardCarState[Capacity];
                }
                Array.Clear(_cars);
                _count = 0;
                _enabled = value;
            }
        }
    }

    /// <summary>
    /// Takes the state of a car after a position update, unless the car is ahead of its 20 Hz. The next sample is due 50 ms
    /// after the last one was due, not after it came, so a client at 25 or 30 Hz averages 20 Hz.
    /// </summary>
    public void Add(CarStatus status, in StewardCarState state, int session)
    {
        if (!_enabled || state.Car >= _carCount)
            return;

        lock (_lock)
        {
            if (!_enabled)
                return;
            ref var car = ref _cars[state.Car];
            var newDrive = !ReferenceEquals(car.Status, status);
            var step = state.TimeMs - car.TimeMs;
            if (step < -CarMotion.MaxSampleAgeMs)
                newDrive = true; // the client's clock jumped back
            else if (step <= 0 && car.Status != null)
                return; // the same moment or older

            if (step > 0 && state.TimeMs < car.DueMs)
                return;
            var speed = state.Speed;
            if (newDrive || CarMotion.IsTeleport(car.Position, state.Position, car.Speed, speed, step / 1000f))
                car.MotionId = ++_lastMotionId;
            car.DueMs = step > 0 ? Math.Max(car.DueMs + IntervalMs, state.TimeMs) : state.TimeMs + IntervalMs;
            car.Status = status;
            car.TimeMs = state.TimeMs;
            car.Position = state.Position;
            car.Speed = speed;

            if (session != _session)
            {
                // a batch belongs to one session
                _session = session;
                _count = 0;
            }

            if (_count == Capacity)
            {
                _first = (_first + 1) % Capacity;
                _count--;
                Dropped++;
            }
            ref var slot = ref _waiting[(_first + _count++) % Capacity];
            slot = state;
            slot.MotionId = car.MotionId;
        }
    }

    /// <summary>Takes what waits, oldest first, without samples taken before <paramref name="notBeforeMs"/>; into must hold <see cref="Capacity"/>.</summary>
    public int Take(Span<StewardCarState> into, long notBeforeMs, out int session)
    {
        lock (_lock)
        {
            session = _session;
            var taken = 0;
            for (var i = 0; i < _count; i++)
            {
                ref var state = ref _waiting[(_first + i) % Capacity];
                if (state.TakenMs >= notBeforeMs)
                    into[taken++] = state;
                else
                    Dropped++;
            }
            _count = 0;
            return taken;
        }
    }
}
