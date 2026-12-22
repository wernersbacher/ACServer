using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using AssettoServer.Shared.Model;
using AssettoServer.Shared.Network.Packets.Outgoing;
using ReplayPlugin.Utils;

namespace ReplayPlugin.Data;

public struct ReplayCarFrame
{
    public Vector3 WorldTranslation;
    public Vector3h WorldOrientation;
    public ushort Status;
    public Vector3h Velocity;
    public Half EngineRpm;
    public HalfArray4 WheelAngularSpeed;
    public Half Steer;
    public byte Gear;
    public byte Gas;
    public byte Brake;
    public byte SessionId;
    public short AiMappingStartIndex;
    /// <summary>How long before the server time of the frame the car was in this state (ms); <see cref="NoSample"/> without a position update yet.</summary>
    public short SampleAgeMs;
    /// <summary>Frames with the same id show one uninterrupted drive (<see cref="ReplayMotionIds"/>).</summary>
    public ushort MotionId;

    public const short NoSample = short.MinValue;
    private const int MaxCopyAttempts = 20;

    private static float DecodeAngularSpeed(float speed)
    {
        speed -= 100;
        if (speed == 0) return 0; // a standing wheel, not 0 / 0
        var sign = Math.Sign(speed);
        return (MathF.Pow(10.0f, speed / sign / 20.0f) - 1.0f) * sign;
    }
    
    /// <summary>Copies the state of a car for the frame of <paramref name="serverTime"/>, without mixing two position updates.</summary>
    public void FromCarStatus(byte sessionId, ushort motionId, CarStatus status, long serverTime)
    {
        SpinWait spin = default;
        for (var i = 0; i < MaxCopyAttempts; i++)
        {
            var version = status.GetVersion();
            Copy(sessionId, motionId, status, serverTime);
            if (status.IsUnchangedSince(version)) return;
            spin.SpinOnce(-1); // never sleeps: this runs in the main loop
        }
    }

    private void Copy(byte sessionId, ushort motionId, CarStatus status, long serverTime)
    {
        var angularSpeeds = new HalfArray4();
        for (int i = 0; i < 4; i++)
        {
            angularSpeeds[i] = (Half)DecodeAngularSpeed(status.TyreAngularSpeed[i]);
        }

        SessionId = sessionId;
        WorldTranslation = status.Position;
        WorldOrientation = new Vector3h(status.Rotation);
        EngineRpm = (Half)status.EngineRpm;
        Gas = status.Gas;
        Brake = (byte)(status.StatusFlag.HasFlag(CarStatusFlags.BrakeLightsOn) ? byte.MaxValue : 0);
        Gear = status.Gear;
        Velocity = new Vector3h(status.Velocity);
        WheelAngularSpeed = angularSpeeds;
        Steer = (Half)(status.SteerAngle - 127);
        AiMappingStartIndex = -1;
        MotionId = motionId;
        // An update can be applied after the server time of the frame was read, so the age can be negative
        var timestamp = status.Timestamp;
        SampleAgeMs = timestamp == 0 ? NoSample : (short)Math.Clamp(serverTime - timestamp, -short.MaxValue, short.MaxValue);
    }
    
    public void ToWriter(BinaryWriter writer, bool connected, EntryCarExtraData extra)
    {
        var frame = new KunosReplayCarFrame
        {
            WorldTranslation = WorldTranslation,
            WorldOrientation = WorldOrientation,
            Velocity = Velocity,
            EngineRpm = EngineRpm,
            WheelAngularSpeed = WheelAngularSpeed,
            Steer = Steer,
            Gear = Gear,
            Gas = Gas,
            Brake = Brake,
            Connected = connected,
            EngineLife = byte.MaxValue,
            Fuel = 1
        };

        var rotationMatrix = Matrix4x4.CreateFromYawPitchRoll((float)-WorldOrientation.X, (float)-WorldOrientation.Y, (float)-WorldOrientation.Z);
        var translationMatrix = Matrix4x4.CreateTranslation(WorldTranslation);
        var transformationMatrix = rotationMatrix * translationMatrix;

        for (int i = 0; i < 4; i++)
        {
            var translation = Vector3.Transform(extra.WheelPositions[i], transformationMatrix);
            frame.SusTranslation[i] = translation;
            frame.TyreTranslation[i] = translation;

            frame.SusOrientation[i] = WorldOrientation;
            frame.TyreOrientation[i] = WorldOrientation;
        }

        writer.WriteStruct(in frame);
    }
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct Vector3h
{
    public Half X;
    public Half Y;
    public Half Z;

    public Vector3h(Vector3 vec)
    {
        X = (Half)vec.X;
        Y = (Half)vec.Y;
        Z = (Half)vec.Z;
    }
}

[InlineArray(4)]
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct HalfArray4
{
    private Half _element;
}
