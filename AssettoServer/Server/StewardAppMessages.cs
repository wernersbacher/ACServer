using System;
using System.Collections.Generic;
using System.Globalization;
using AssettoServer.Network.ClientMessages;
using AssettoServer.Network.Tcp;
using AssettoServer.Server.Configuration;
using Serilog;

namespace AssettoServer.Server;

/// <summary>
/// The CSP online event that carries the messages between ACPitwall's Steward app and ACPitwall
/// (docs/acpitwall-bridge.md, "App messages"). One field only, so the layout CSP builds from the app's
/// <c>ac.OnlineEvent({ ac.StructItem.key('ACPitwall_steward'), frame = ac.StructItem.string(1000) })</c> is the same as
/// this one without depending on how CSP orders fields. A message longer than one frame is split into frames
/// (<see cref="StewardAppFrames"/>).
/// </summary>
[OnlineEvent(Key = StewardAppFrames.Key)]
public class StewardAppPacket : OnlineEvent<StewardAppPacket>
{
    [OnlineEventField(Name = "frame", Size = StewardAppFrames.FrameCapacity)]
    public string Frame = "";
}

/// <summary>
/// The frames of an app message: <c>&lt;msg&gt;.&lt;part&gt;.&lt;parts&gt;:&lt;data&gt;</c>, decimal numbers, msg the
/// sender's message number (0 to 65535, wraps), part 0 to parts - 1, parts 1 to <see cref="MaxParts"/>, data at most
/// <see cref="MaxChunk"/> characters of the message. Messages are printable ASCII (0x20 to 0x7E): a frame boundary can
/// never cut a character in two, and nothing in a message can end the C string of the frame early.
/// </summary>
internal static class StewardAppFrames
{
    public const string Key = "ACPitwall_steward";
    /// <summary>Capacity of the frame string of the online event (bytes, with room for the C string's NUL).</summary>
    public const int FrameCapacity = 1000;
    /// <summary>Characters of the message in one frame: the capacity less the longest header ("65535.255.255:") and the NUL.</summary>
    public const int MaxChunk = 960;
    public const int MaxParts = 255;

    public static bool IsText(string text)
    {
        foreach (var c in text)
        {
            if (c is < ' ' or > '~')
                return false;
        }

        return true;
    }

    /// <summary>The frames of a message (at least one, also for an empty message).</summary>
    public static List<string> Split(ushort msg, string message)
    {
        var parts = Math.Max(1, (message.Length + MaxChunk - 1) / MaxChunk);
        if (parts > MaxParts)
            throw new ArgumentException($"message too long for {MaxParts} frames", nameof(message));

        var frames = new List<string>(parts);
        for (var part = 0; part < parts; part++)
        {
            var start = part * MaxChunk;
            var data = message.Substring(start, Math.Min(MaxChunk, message.Length - start));
            frames.Add(string.Create(CultureInfo.InvariantCulture, $"{msg}.{part}.{parts}:{data}"));
        }

        return frames;
    }

    public static bool TryParse(string frame, out ushort msg, out int part, out int parts, out string data)
    {
        msg = 0;
        part = parts = 0;
        data = "";

        var colon = frame.IndexOf(':');
        if (colon < 5 || colon > 14)
            return false;

        var header = frame.AsSpan(0, colon);
        var first = header.IndexOf('.');
        if (first <= 0)
            return false;
        var rest = header[(first + 1)..];
        var second = rest.IndexOf('.');
        if (second <= 0)
            return false;

        if (!ushort.TryParse(header[..first], NumberStyles.None, CultureInfo.InvariantCulture, out msg) ||
            !int.TryParse(rest[..second], NumberStyles.None, CultureInfo.InvariantCulture, out part) ||
            !int.TryParse(rest[(second + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out parts))
            return false;

        if (parts is < 1 or > MaxParts || part < 0 || part >= parts)
            return false;

        data = frame[(colon + 1)..];
        return data.Length <= MaxChunk && IsText(data);
    }
}

/// <summary>
/// Puts the frames the apps send back together, one message at a time per car, with a rate limit per car (a token
/// bucket of frames) and a size limit per message. Frames of one car arrive in order (TCP); a frame that does not
/// continue the message being put together drops it. Safe for concurrent use (every client has its own receive loop).
/// </summary>
internal sealed class StewardAppInbox
{
    /// <summary>The largest message an app may send (characters).</summary>
    internal const int MaxMessage = 16 * 1024;
    /// <summary>Frames a car may send at once, and how many more per second.</summary>
    internal const double BurstFrames = 64;
    internal const double FramesPerSecond = 16;

    private readonly object _lock = new();
    private readonly Dictionary<(int CarId, ulong Guid), State> _cars = new();
    private readonly Func<long> _clockMs;

    public StewardAppInbox(Func<long> clockMs)
    {
        _clockMs = clockMs;
    }

    private sealed class State
    {
        public double Tokens = BurstFrames;
        public long RefilledAt;
        public bool Building;
        public ushort Msg;
        public int Parts;
        public int Next;
        public readonly System.Text.StringBuilder Text = new();
        public long Dropped;
    }

    /// <summary>Counts the frames refused since the start (rate limit, malformed, too long).</summary>
    public long Refused { get; private set; }

    /// <summary>Takes a frame of the car's driver and returns the message once it is complete, else null.</summary>
    public string? Add(int carId, ulong guid, string frame)
    {
        lock (_lock)
        {
            var key = (carId, guid);
            var now = _clockMs();
            if (!_cars.TryGetValue(key, out var state))
            {
                state = new State { RefilledAt = now };
                _cars[key] = state;
            }

            state.Tokens = Math.Min(BurstFrames, state.Tokens + (now - state.RefilledAt) * FramesPerSecond / 1000.0);
            state.RefilledAt = now;
            if (state.Tokens < 1)
                return Refuse(state, "rate limit");
            state.Tokens -= 1;

            if (!StewardAppFrames.TryParse(frame, out var msg, out var part, out var parts, out var data))
                return Refuse(state, "malformed frame");

            if (part == 0)
            {
                state.Building = true;
                state.Msg = msg;
                state.Parts = parts;
                state.Next = 0;
                state.Text.Clear();
            }
            else if (!state.Building || state.Msg != msg || state.Parts != parts || state.Next != part)
            {
                state.Building = false;
                return Refuse(state, "frame out of order");
            }

            if (state.Text.Length + data.Length > MaxMessage)
            {
                state.Building = false;
                return Refuse(state, "message too long");
            }

            state.Text.Append(data);
            state.Next++;
            if (state.Next < state.Parts)
                return null;

            state.Building = false;
            var message = state.Text.ToString();
            state.Text.Clear();
            return message;
        }
    }

    private string? Refuse(State state, string why)
    {
        Refused++;
        // log the first refusals of a car and then every hundredth, so a flooding client cannot flood the log
        if (state.Dropped++ % 100 == 0)
            Log.Debug("ACPitwall app message frame refused: {Reason}", why);
        return null;
    }

    /// <summary>Forgets the car's state (its driver left).</summary>
    public void Forget(int carId, ulong guid)
    {
        lock (_lock)
            _cars.Remove((carId, guid));
    }
}

/// <summary>
/// The app messages between ACPitwall's Steward app and ACPitwall over AssettoServer (docs/acpitwall-bridge.md, "App
/// messages"): AssettoServer knows which connection sends an online event, so ACPitwall gets every app message with the
/// car and its driver's SteamID from the server session, and the app needs no proof of who it is. Active only while the
/// bridge is enabled and client messages are on (CSP sends online events directly only then); otherwise the online event
/// is not registered and neither the command nor the event kind is offered to ACPitwall.
/// </summary>
internal sealed class StewardAppMessages
{
    /// <summary>The largest message ACPitwall may send to an app (characters).</summary>
    internal const int MaxOutgoing = 64 * 1024;
    /// <summary>
    /// How full the client's outgoing queue (<see cref="ACTcpClient.OutgoingPacketCapacity"/> packets) may be with the
    /// frames of a message: half of it, the other half stays for the game. The largest message (69 frames) fits into an
    /// idle queue.
    /// </summary>
    internal const int MaxQueuedWithFrames = ACTcpClient.OutgoingPacketCapacity / 2;

    private readonly StewardEventQueue _queue;
    private readonly SessionManager? _sessionManager;
    private readonly StewardAppInbox _inbox;
    private readonly Func<long> _wallClock;
    private readonly object _sendLock = new();
    private ushort _nextMsg;

    public bool Enabled { get; }

    public StewardAppMessages(StewardAdjudicationBridge bridge, ACServerConfiguration configuration, CSPClientMessageTypeManager types,
        StewardEventQueue queue, SessionManager sessionManager, EntryCarManager entryCarManager)
        : this(queue, sessionManager, bridge.IsEnabled && configuration.Extra.EnableClientMessages, () => sessionManager.ServerTimeMilliseconds)
    {
        if (!Enabled)
            return;

        types.RegisterOnlineEvent<StewardAppPacket>((sender, packet) => Receive(sender.SessionId, sender.Guid, packet.Frame));
        entryCarManager.ClientDisconnected += (client, _) => _inbox.Forget(client.SessionId, client.Guid);
        Log.Information("ACPitwall app messages are on (online event {Key})", StewardAppFrames.Key);
    }

    internal StewardAppMessages(StewardEventQueue queue, SessionManager? sessionManager, bool enabled, Func<long> clockMs)
    {
        _queue = queue;
        _sessionManager = sessionManager;
        Enabled = enabled;
        _inbox = new StewardAppInbox(clockMs);
        _wallClock = () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    }

    internal StewardAppInbox Inbox => _inbox;

    /// <summary>
    /// Takes a frame an app sent; a complete message goes to ACPitwall as an app_message event (if ACPitwall asked for
    /// them). The car and the SteamID are the sender's connection, never anything in the message. Returns whether a
    /// message was queued.
    /// </summary>
    internal bool Receive(int carId, ulong guid, string? frame)
    {
        if (!Enabled || guid == 0 || frame == null || !_queue.IsWanted(StewardEventKinds.AppMessage))
            return false;

        var message = _inbox.Add(carId, guid, frame);
        if (message == null)
            return false;

        var evt = ServerStewardEventSource.Event(StewardEventKinds.AppMessage, carId, guid, _sessionManager?.StewardSession ?? 0,
            _sessionManager?.CurrentSessionIndex ?? -1, _sessionManager?.ServerTimeMilliseconds ?? 0, _wallClock()) with { Payload = message };
        return _queue.Add(evt);
    }

    /// <summary>The frames of a message to an app, or null if the message is no printable ASCII or too long.</summary>
    internal List<string>? Frames(string message)
    {
        if (message.Length > MaxOutgoing || !StewardAppFrames.IsText(message))
            return null;

        ushort msg;
        lock (_sendLock)
            msg = _nextMsg++;
        return StewardAppFrames.Split(msg, message);
    }

    /// <summary>Sends a message to the app of the client (the frames in order over TCP).</summary>
    public StewardAppSendResult Send(ACTcpClient client, string message) =>
        Send(() => client.QueuedOutgoingPackets, frame => client.SendPacket(new StewardAppPacket { Frame = frame }), message);

    /// <summary>
    /// Sends the frames of a message if the client's outgoing queue (queued: the packets waiting in it) has room for all of
    /// them within <see cref="MaxQueuedWithFrames"/>; otherwise nothing is sent and the result is
    /// <see cref="StewardAppSendResult.Busy"/>. A full queue would disconnect the client, so app frames never take the
    /// room the game's own packets need. Only the command channel sends, one command at a time.
    /// </summary>
    internal StewardAppSendResult Send(Func<int> queued, Action<string> send, string message)
    {
        if (!Enabled || message.Length > MaxOutgoing || !StewardAppFrames.IsText(message))
            return StewardAppSendResult.Stale;

        var parts = Math.Max(1, (message.Length + StewardAppFrames.MaxChunk - 1) / StewardAppFrames.MaxChunk);
        if (queued() + parts > MaxQueuedWithFrames)
            return StewardAppSendResult.Busy;

        foreach (var frame in Frames(message)!)
            send(frame);
        return StewardAppSendResult.Sent;
    }
}
