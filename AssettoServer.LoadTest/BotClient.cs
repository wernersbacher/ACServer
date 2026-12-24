using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Numerics;
using System.Text;
using System.Text.Json;
using AssettoServer.Shared.Network.Packets;
using AssettoServer.Shared.Network.Packets.Incoming;
using AssettoServer.Shared.Network.Packets.Outgoing;
using AssettoServer.Shared.Network.Packets.Outgoing.Handshake;
using AssettoServer.Shared.Network.Packets.Shared;

namespace AssettoServer.LoadTest;

/// <summary>The driver a scenario gives a bot, and who gets the packets the server sends it (on the receiving task).</summary>
internal sealed record BotDriver(string Name, ulong Guid, string Team, string Nation, bool StewardApp, Action<string> Log,
    Action<ACServerProtocol, PacketReader> Received);

internal sealed class BotClient(int number, CollisionLog collisions, ForwardLatency latency, GhostScenario? fault, BotDriver? scripted = null) : IDisposable
{
    internal const uint CspVersion = 4293;
    // Hashes of the online event structures AS_CollisionUpdate and AS_LuaReady, logged by a debug build of the server
    private const uint CollisionUpdateEvent = 0x6386E4DD;
    private const uint LuaReadyEvent = 0x46A6F13C;
    private Vector3 _position = new(1 + (number - 1) * 5, 0, 1);
    private Vector3 _stationaryRotation;
    private IDrivePath? _path;
    private double _pathDistance;
    private readonly string _name = scripted?.Name ?? $"Load Test {number:D2}";
    // A fresh GUID per run: a Steward-enabled server shuts a GUID out for the rest of the session after repeated failed app
    // handshakes, so reusing fixed IDs would keep every later test run out.
    private readonly ulong _guid = scripted?.Guid ?? (ulong)Random.Shared.NextInt64(1, long.MaxValue);
    private readonly Action<string> _log = scripted?.Log ?? Console.WriteLine;
    // The read loop answers handshakes while a scenario sends its own packets
    private readonly SemaphoreSlim _tcpSendLock = new(1, 1);
    private readonly TcpClient _tcp = new(AddressFamily.InterNetwork) { NoDelay = true };
    private readonly Socket _udp = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10) };
    private CancellationTokenSource? _heartbeatStop;
    private int _stewardHeartbeats;
    private readonly byte[] _tcpReceiveBuffer = new byte[ushort.MaxValue + 2];
    private readonly byte[] _tcpSendBuffer = new byte[ushort.MaxValue + 2];
    private int _tcpPackets;
    private int _udpPackets;
    private int _peerPositionPackets;
    private readonly int[] _positionsFrom = new int[256];
    private int _weatherPackets;
    private int _pongs;
    private int _positionsSent;
    private int _positionTick;
    private int _sequenceId;
    private (double Time, Vector3 Position)? _move;
    private int _observedPositions;
    private bool _cspHandshakeAnswered;
    private long _lastObservedPositionMs;
    private bool _welcomed;
    private HandshakeResponse _handshake = null!;

    public int Number => number;
    public byte SessionId => _handshake.SessionId;
    public Vector3 Position => _position;
    /// <summary>When the server kicked this driver, in seconds since the drivers started sending.</summary>
    public double? KickedAt { get; private set; }
    /// <summary>The text that came with a kick.</summary>
    public string? KickMessage { get; private set; }
    public HandshakeResponse Handshake => _handshake;
    /// <summary>How many position updates of another car arrived.</summary>
    public int PositionsFrom(byte car) => Volatile.Read(ref _positionsFrom[car]);
    public string TrackName => _handshake.TrackName;
    public string TrackConfig => _handshake.TrackConfig;

    public void UsePath(IDrivePath path, double startDistance)
    {
        _path = path;
        _pathDistance = Math.Max(0d, startDistance);
    }

    public void UseSpawn(SpawnPose spawn)
    {
        _position = spawn.Position;
        _stationaryRotation = spawn.Rotation;
    }

    /// <summary>Stands at one place, then at another one from <paramref name="time"/> on (seconds since the start).</summary>
    public void UseStops(Vector3 first, double time, Vector3 second)
    {
        _position = first;
        _move = (time, second);
    }

    public async Task ConnectAsync(IPAddress address, ushort tcpPort, ushort udpPort, string car, LocalContent content,
        string password, string features, bool useAdvertisedUdpPort, CancellationToken cancellationToken)
    {
        using var setup = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        setup.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            await _tcp.ConnectAsync(address, tcpPort, setup.Token);
            _handshake = await HandshakeAsync(_tcp.GetStream(), content, car, password, features, setup.Token);
            if (useAdvertisedUdpPort && _handshake.UdpPort != udpPort)
                throw new IOException("The handshake UDP port differs from /INFO. Set --udp-port explicitly.");

            await ConnectUdpAsync(address, udpPort, _handshake.SessionId, setup.Token);
            _log($"{_name}: slot {_handshake.SessionId}, {_handshake.CarModel}, {_handshake.RefreshRateHz} Hz.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new IOException($"{_name} timed out connecting to TCP {address}:{tcpPort} or UDP {address}:{udpPort}.");
        }
    }

    private async Task<HandshakeResponse> HandshakeAsync(NetworkStream stream, LocalContent content, string car, string password, string features,
        CancellationToken token)
    {
        await SendTcpAsync(stream, new HandshakeRequest
        {
            ClientVersion = 202,
            Guid = _guid,
            Name = _name,
            Team = scripted?.Team ?? "",
            Nation = scripted?.Nation ?? "",
            RequestedCar = car,
            Password = password,
            Features = features
        }, token);

        var reader = await ReadTcpAsync(stream, token);
        var id = reader.Read<ACServerProtocol>();
        if (id == ACServerProtocol.AuthFailed)
            throw new IOException($"{_name}: {reader.ReadUTF32String()}");
        if (id != ACServerProtocol.NewCarConnection)
            throw new JoinRejectedException($"{_name}: server rejected the join ({id}).", id);

        var handshake = reader.ReadPacket<HandshakeResponse>();
        if (handshake.RefreshRateHz == 0 || handshake.CarModel != car.Split(':')[0])
            throw new IOException($"{_name}: invalid refresh rate or unexpected car in the server handshake.");

        await SendTcpAsync(stream, content.BuildChecksums(handshake), token);
        return handshake;
    }

    private async Task ConnectUdpAsync(IPAddress address, ushort port, byte sessionId, CancellationToken token)
    {
        if (IPAddress.IsLoopback(address))
            _udp.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        _udp.Connect(address, port);
        byte[] request = [(byte)ACServerProtocol.CarConnect, sessionId];
        byte[] response = new byte[32];
        for (int attempt = 0; attempt < 3; attempt++)
        {
            await _udp.SendAsync(request, SocketFlags.None, token);
            using var reply = CancellationTokenSource.CreateLinkedTokenSource(token);
            reply.CancelAfter(TimeSpan.FromSeconds(1));
            try
            {
                int length = await _udp.ReceiveAsync(response, SocketFlags.None, reply.Token);
                if (length == 1 && response[0] == (byte)ACServerProtocol.CarConnect)
                    return;
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
        }

        throw new IOException($"{_name}: no UDP car connection acknowledgement from {address}:{port}.");
    }

    public async Task DriveAsync(TimeSpan duration, int driverCount, UdpClient? observer, CancellationToken cancellationToken)
    {
        NetworkStream stream = _tcp.GetStream();
        var handshake = _handshake;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var started = Stopwatch.GetTimestamp();
        var phase = TimeSpan.FromSeconds((number - 1d) / driverCount / handshake.RefreshRateHz);
        Task drive = SendPositionsAsync(_udp, handshake.RefreshRateHz, started, duration, phase, stop.Token);
        Task[] tasks = observer == null
            ? [drive, ReadServerTcpAsync(stream, handshake.SessionId, stop.Token), ReadServerUdpAsync(_udp, stop.Token)]
            : [drive, ReadServerTcpAsync(stream, handshake.SessionId, stop.Token), ReadServerUdpAsync(_udp, stop.Token), ObservePositionsAsync(observer, handshake.SessionId, stop.Token)];

        await Task.WhenAny(tasks);
        await stop.CancelAsync();
        try
        {
            await Task.WhenAll(tasks);
        }
        catch (OperationCanceledException) when (drive.IsCompletedSuccessfully)
        {
            cancellationToken.ThrowIfCancellationRequested();
        }

        var elapsed = Stopwatch.GetElapsedTime(started);
        if (!_welcomed || _pongs == 0)
            throw new IOException("The server did not complete the first update or confirm activity with a ping.");
        if (observer != null && (_observedPositions == 0 || _clock.ElapsedMilliseconds - _lastObservedPositionMs > 3000))
            throw new IOException("The local UDP plugin listener did not receive a recent position for the bot.");

        var exit = new PacketWriter(stream, _tcpSendBuffer);
        exit.Write(ACServerProtocol.CleanExitDrive);
        using var disconnect = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        disconnect.CancelAfter(TimeSpan.FromSeconds(3));
        await exit.SendAsync(disconnect.Token);
        Console.WriteLine($"{_name}: {elapsed.TotalSeconds:F1} s, {_positionsSent} positions sent ({_positionsSent / elapsed.TotalSeconds:F2} Hz), {_tcpPackets} TCP and {_udpPackets} UDP packets received ({_peerPositionPackets} position, {_weatherPackets} WeatherFX), {_pongs} pongs.");
        if (_cspHandshakeAnswered)
            Console.WriteLine($"{_name}: CSP handshake answered with version {CspVersion}.");
        if (_stewardHeartbeats > 0)
            Console.WriteLine($"{_name}: {_stewardHeartbeats} steward heartbeats sent.");
        if (observer != null)
            Console.WriteLine($"Positions verified on local UDP plugin feed: {_observedPositions}.");
    }

    /// <summary>
    /// Sends what <paramref name="pose"/> returns at the server's rate (nothing for null) and answers the server, until the
    /// connection ends. Returns why it ended.
    /// </summary>
    public async Task<string> RunAsync(Func<CarPose?> pose, CancellationToken cancellationToken)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task tcp = ReadServerTcpAsync(_tcp.GetStream(), SessionId, stop.Token);
        Task[] tasks = [tcp, ReadServerUdpAsync(_udp, stop.Token), SendPosesAsync(pose, stop.Token)];
        var ended = await Task.WhenAny(tasks);
        // The UDP socket can notice the end first, but only the TCP connection knows the reason
        await Task.WhenAny(tcp, Task.Delay(1000, stop.Token));
        if (tcp.IsCompleted)
            ended = tcp;

        await stop.CancelAsync();
        try
        {
            await Task.WhenAll(tasks);
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException)
        {
            // Reported below
        }

        cancellationToken.ThrowIfCancellationRequested();
        return ended.Exception?.InnerException?.Message ?? "The connection ended.";
    }

    private async Task SendPosesAsync(Func<CarPose?> pose, CancellationToken token)
    {
        var buffer = new byte[64];
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1d / _handshake.RefreshRateHz));
        do
        {
            if (pose() is { } current)
                await SendPositionAsync(_udp, buffer, BuildUpdate(current.Sample, current.Ahead, current.SpeedMs), token);
        } while (await timer.WaitForNextTickAsync(token));
    }

    public ValueTask SendAsync<T>(T packet, CancellationToken token) where T : IOutgoingNetworkPacket =>
        SendTcpAsync(_tcp.GetStream(), packet, token);

    public ValueTask SendCleanExitAsync(CancellationToken token) => SendAsync(new CleanExit(), token);

    /// <summary>Drops the connection like a crashed game: a TCP reset, no clean exit.</summary>
    public void Abort()
    {
        _tcp.LingerState = new LingerOption(true, 0);
        Dispose();
    }

    private Task SendPositionsAsync(Socket socket, byte rate, long started, TimeSpan duration, TimeSpan phase, CancellationToken token)
    {
        return _path is { } path
            ? SendPathPositionsAsync(socket, rate, started, duration, phase, path, token)
            : SendStationaryPositionsAsync(socket, rate, started, duration, phase, token);
    }

    private async Task SendStationaryPositionsAsync(Socket socket, byte rate, long started, TimeSpan duration, TimeSpan phase, CancellationToken token)
    {
        await Task.Delay(phase, token);
        var buffer = new byte[64];
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1d / rate));
        do
        {
            if (_move is { } move && collisions.Now >= move.Time)
            {
                _position = move.Position;
                _move = null;
            }

            var position = new PositionUpdateIn(unchecked((byte)_sequenceId), unchecked((uint)_clock.ElapsedMilliseconds),
                _position, _stationaryRotation, Vector3.Zero, 0, 0, 0, 0, 127, 127, 0, 0, default, 0, 0, 0);
            await SendPositionAsync(socket, buffer, position, token);
            await timer.WaitForNextTickAsync(token);
        } while (Stopwatch.GetElapsedTime(started) < duration);
    }

    private async Task SendPathPositionsAsync(Socket socket, byte rate, long started, TimeSpan duration, TimeSpan phase, IDrivePath path,
        CancellationToken token)
    {
        await Task.Delay(phase, token);
        var buffer = new byte[64];
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1d / rate));
        float speed = path.Sample(_pathDistance).SpeedMs;
        double previous = 0;
        do
        {
            double now = Stopwatch.GetElapsedTime(started).TotalSeconds;
            float dt = (float)Math.Max(0d, now - previous);
            previous = now;

            var sample = path.Sample(_pathDistance);
            float maxChange = (sample.SpeedMs > speed ? 3f : 8.5f) * dt;
            speed = MathF.Abs(sample.SpeedMs - speed) <= maxChange
                ? sample.SpeedMs
                : speed + MathF.Sign(sample.SpeedMs - speed) * maxChange;
            _pathDistance += speed * dt;

            var ahead = path.Sample(_pathDistance + 5d);
            _position = sample.Position;
            await SendPositionAsync(socket, buffer, BuildUpdate(sample, ahead, speed), token);
            await timer.WaitForNextTickAsync(token);
        } while (Stopwatch.GetElapsedTime(started) < duration);
    }

    private PositionUpdateIn BuildUpdate(LapSample sample, LapSample ahead, float speed)
    {
        float turn = MathF.Atan2(ahead.Tangent.X * sample.Tangent.Z - ahead.Tangent.Z * sample.Tangent.X,
            Vector3.Dot(ahead.Tangent, sample.Tangent));
        var rotation = new Vector3(
            MathF.Atan2(sample.Tangent.Z, sample.Tangent.X) - MathF.PI / 2f,
            (MathF.Atan2(new Vector2(sample.Tangent.Z, sample.Tangent.X).Length(), sample.Tangent.Y) - MathF.PI / 2f) * -1f,
            sample.Camber);
        byte tyreSpeed = EncodeTyreAngularSpeed(speed);
        var flags = sample.Brake > 0.05f || sample.SpeedMs < speed ? CarStatusFlags.BrakeLightsOn : 0;
        // Degrees of the steering wheel, right positive: a wheelbase of 2.6 m on the arc to the point 5 m ahead, 17:1. turn is positive to the left
        byte steerAngle = (byte)Math.Clamp(MathF.Round(127f - turn * (2.6f / 5f * 17f * 180f / MathF.PI)), 0f, 254f);

        return new PositionUpdateIn(unchecked((byte)_sequenceId), unchecked((uint)_clock.ElapsedMilliseconds),
            sample.Position, rotation, sample.Tangent * speed,
            tyreSpeed, tyreSpeed, tyreSpeed, tyreSpeed, steerAngle, steerAngle, EngineRpm(speed), Gear(speed), flags, 0,
            (byte)Math.Clamp(MathF.Round(sample.Gas * 255f), 0f, 255f), sample.Normalized);
    }

    private async ValueTask SendPositionAsync(Socket socket, byte[] buffer, PositionUpdateIn position, CancellationToken token)
    {
        var fate = fault?.Fate(collisions.Now, _positionTick++) ?? PositionFate.Send;
        if (fate == PositionFate.Skip) return;

        _sequenceId++;
        if (fate == PositionFate.Lose) return;

        latency.Sent(SessionId, position.PakSequenceId);
        await SendUdpAsync(socket, buffer, position, token);
        _positionsSent++;
    }

    private static byte EncodeTyreAngularSpeed(float speedMs)
    {
        float tyreAngularSpeed = speedMs / (MathF.PI * 0.66f) * 6f;
        return (byte)(Math.Clamp(MathF.Round(MathF.Log10(MathF.Abs(tyreAngularSpeed) + 1f) * 20f) * Math.Sign(tyreAngularSpeed), -100f, 154f) + 100f);
    }

    // As the game sends it: 0 reverse, 1 neutral, 2 the first gear
    private static byte Gear(float speedMs) => speedMs switch
    {
        < 0f => 0,
        0f => 1,
        < 15f => 2,
        < 30f => 3,
        < 50f => 4,
        < 70f => 5,
        < 90f => 6,
        _ => 7
    };

    private static ushort EngineRpm(float speedMs) => (ushort)Math.Clamp(1000f + MathF.Abs(speedMs) * 3.6f * 35f, 1000f, 8500f);

    private async Task ReadServerTcpAsync(NetworkStream stream, byte sessionId, CancellationToken token)
    {
        while (true)
        {
            var reader = await ReadTcpAsync(stream, token);
            _tcpPackets++;
            var id = reader.Read<ACServerProtocol>();
            scripted?.Received(id, reader);
            if (id == ACServerProtocol.KickCar && reader.Read<byte>() == sessionId)
            {
                KickedAt = collisions.Now;
                throw new IOException(
                    $"The server kicked the bot ({reader.Read<KickReason>()}) after {_clock.Elapsed.TotalSeconds:F0} s.");
            }

            if (id == ACServerProtocol.CarDisconnected && reader.Read<byte>() == sessionId)
                throw new IOException("The server disconnected the bot.");

            if (id == ACServerProtocol.WelcomeMessage)
                _welcomed = true;

            if (id == ACServerProtocol.Chat)
            {
                var chat = reader.ReadPacket<ChatMessage>();
                if (scripted is { StewardApp: false })
                    continue;
                if (chat.Message.StartsWith("ACPW-STEWARD ", StringComparison.Ordinal))
                {
                    await AnswerStewardHandshakeAsync(chat.Message, token);
                }
                else if (scripted == null)
                {
                    Console.WriteLine($"{_name}: chat from slot {chat.SessionId}: {chat.Message}");
                }
            }
            else if (id == ACServerProtocol.Extended)
            {
                var messageType = reader.Read<CSPMessageTypeTcp>();
                if (messageType == CSPMessageTypeTcp.KickBanMessage)
                {
                    uint length = reader.Read<uint>();
                    int available = Math.Min((int)length, reader.Buffer.Length - reader.ReadPosition);
                    string message = Encoding.UTF8.GetString(reader.Buffer.Slice(reader.ReadPosition, available).Span);
                    KickMessage = message;
                    _log($"{_name}: server kick message: {message}");
                }
                else if (messageType == CSPMessageTypeTcp.ClientMessage)
                {
                    byte sender = reader.Read<byte>(); // Session ID of the car the message is about
                    var clientMessageType = reader.Read<CSPClientMessageType>();
                    if (clientMessageType == CSPClientMessageType.LuaMessage && reader.Read<uint>() == CollisionUpdateEvent)
                        collisions.Add(number, sender, reader.Read<bool>());
                    if (clientMessageType != CSPClientMessageType.HandshakeIn)
                        continue;

                    uint minimumVersion = reader.Read<uint>();
                    bool requiresWeatherFx = reader.Read<bool>();
                    if (minimumVersion > CspVersion)
                        throw new IOException($"{_name}: the test client supports CSP handshake version {CspVersion}, server requires {minimumVersion}.");

                    await SendTcpAsync(stream, new CSPHandshakeOut { Version = CspVersion, IsWeatherFxActive = requiresWeatherFx }, token);
                    _cspHandshakeAnswered = true;
                    // Like the server's Lua script once it runs: the server answers with the cars that have collisions off
                    await SendTcpAsync(stream, new LuaReady(), token);
                }
            }
        }
    }

    private async Task AnswerStewardHandshakeAsync(string message, CancellationToken token)
    {
        string[] parts = message.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        const string helloPath = "/api/steward/hello";
        if (parts.Length < 4 || parts[0] != "ACPW-STEWARD" || parts[1] != "1"
            || !Uri.TryCreate(parts[2], UriKind.Absolute, out var helloUrl)
            || !helloUrl.AbsolutePath.EndsWith(helloPath, StringComparison.Ordinal)
            || (scripted != null && !helloUrl.IsLoopback))
        {
            _log($"{_name}: ignored an invalid steward handshake: {message}");
            return;
        }

        try
        {
            using var response = await Http.PostAsync(helloUrl, StewardForm("nonce", parts[3]), token);
            string body = await response.Content.ReadAsStringAsync(token);
            if (!response.IsSuccessStatusCode)
            {
                _log($"{_name}: steward hello failed (HTTP {(int)response.StatusCode}): {body}");
                return;
            }

            string? stewardToken = null;
            int heartbeatSeconds = 10;
            try
            {
                using var json = JsonDocument.Parse(body);
                if (json.RootElement.TryGetProperty("token", out var tokenElement))
                    stewardToken = tokenElement.GetString();
                if (json.RootElement.TryGetProperty("heartbeatSeconds", out var secondsElement)
                    && secondsElement.TryGetInt32(out int seconds) && seconds > 0)
                    heartbeatSeconds = seconds;
            }
            catch (JsonException)
            {
                _log($"{_name}: steward hello returned an unexpected answer: {body}");
                return;
            }

            if (string.IsNullOrEmpty(stewardToken))
            {
                _log($"{_name}: steward hello returned no token: {body}");
                return;
            }

            _heartbeatStop?.Cancel();
            _heartbeatStop?.Dispose();
            _heartbeatStop = CancellationTokenSource.CreateLinkedTokenSource(token);
            string heartbeatUrl = parts[2][..^helloPath.Length] + "/api/steward/heartbeat";
            _ = SendStewardHeartbeatsAsync(stewardToken, heartbeatUrl, heartbeatSeconds, _heartbeatStop.Token);
            _log($"{_name}: steward app handshake accepted, heartbeat every {heartbeatSeconds} s.");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log($"{_name}: steward hello failed: {ex.Message}");
        }
    }

    private static FormUrlEncodedContent StewardForm(string name, string value) =>
        new(new Dictionary<string, string>
        {
            [name] = value,
            ["cutReports"] = "0",
            ["driveThrough"] = "1"
        });

    private async Task SendStewardHeartbeatsAsync(string stewardToken, string url, int heartbeatSeconds, CancellationToken token)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Max(2d, heartbeatSeconds / 2d)));
            while (await timer.WaitForNextTickAsync(token))
            {
                using var response = await Http.PostAsync(url, StewardForm("token", stewardToken), token);
                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    _log($"{_name}: the steward token expired; waiting for a new handshake.");
                    return;
                }

                if (!response.IsSuccessStatusCode)
                {
                    _log($"{_name}: steward heartbeat failed (HTTP {(int)response.StatusCode}).");
                    continue;
                }

                _stewardHeartbeats++;
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _log($"{_name}: steward heartbeat failed: {ex.Message}");
        }
    }

    private async Task ReadServerUdpAsync(Socket socket, CancellationToken token)
    {
        var receiveBuffer = new byte[ushort.MaxValue];
        var sendBuffer = new byte[16];
        while (true)
        {
            int length = await socket.ReceiveAsync(receiveBuffer, SocketFlags.None, token);
            _udpPackets++;
            if (length == 0)
                continue;

            var id = (ACServerProtocol)receiveBuffer[0];
            if (id == ACServerProtocol.RaceStart && scripted != null)
            {
                var start = new PacketReader(null, receiveBuffer.AsMemory(0, length));
                start.Read<ACServerProtocol>();
                scripted.Received(id, start);
            }
            if (id == ACServerProtocol.PingUpdate && length == 7)
            {
                var reader = new PacketReader(null, receiveBuffer.AsMemory(0, length));
                reader.Read<ACServerProtocol>();
                var ping = reader.ReadPacket<PingRequest>();
                int delay = fault?.PongDelay(collisions.Now) ?? 0;
                if (delay > 0)
                    _ = SendDelayedPongAsync(socket, ping.Time, delay, token);
                else
                    await SendPongAsync(socket, sendBuffer, ping.Time, unchecked((int)_clock.ElapsedMilliseconds), token);
            }
            else if (id is ACServerProtocol.PositionUpdate or ACServerProtocol.MegaPacket
                     || (length >= 3 && id == ACServerProtocol.Extended && receiveBuffer[1] == (byte)CSPMessageTypeUdp.CustomUpdate))
            {
                _peerPositionPackets++;
                if (id == ACServerProtocol.Extended)
                {
                    latency.Received(receiveBuffer.AsSpan(0, length));
                    // Packet id, message type and count, then the cars in groups of equal size
                    int count = receiveBuffer[2];
                    for (int i = 0; i < count; i++)
                        _positionsFrom[receiveBuffer[3 + i * ((length - 3) / count)]]++;
                }
                else if (id == ACServerProtocol.PositionUpdate)
                    _positionsFrom[receiveBuffer[1]]++;
            }
            else if (length >= 2 && id == ACServerProtocol.Extended && receiveBuffer[1] == (byte)CSPMessageTypeUdp.WeatherUpdate)
            {
                _weatherPackets++;
            }
        }
    }

    private async Task SendPongAsync(Socket socket, byte[] buffer, uint pingTime, int clientTime, CancellationToken token)
    {
        await SendUdpAsync(socket, buffer, new PingResponse { Time = unchecked((int)pingTime), ClientTime = clientTime }, token);
        Interlocked.Increment(ref _pongs);
    }

    /// <summary>A slow connection in both directions: the client reads its clock in the middle of the round trip.</summary>
    private async Task SendDelayedPongAsync(Socket socket, uint pingTime, int delayMs, CancellationToken token)
    {
        try
        {
            await Task.Delay(delayMs / 2, token);
            int clientTime = unchecked((int)_clock.ElapsedMilliseconds);
            await Task.Delay(delayMs - delayMs / 2, token);
            await SendPongAsync(socket, new byte[16], pingTime, clientTime, token);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            // The run ended while the pong was on its way
        }
    }

    private readonly struct CleanExit : IOutgoingNetworkPacket
    {
        public void ToWriter(ref PacketWriter writer) => writer.Write(ACServerProtocol.CleanExitDrive);
    }

    private readonly struct LuaReady : IOutgoingNetworkPacket
    {
        public void ToWriter(ref PacketWriter writer)
        {
            writer.Write(ACServerProtocol.Extended);
            writer.Write((byte)CSPMessageTypeTcp.ClientMessage);
            writer.Write((ushort)CSPClientMessageType.LuaMessage);
            writer.Write(LuaReadyEvent);
            writer.Write((byte)0);
        }
    }

    private async Task ObservePositionsAsync(UdpClient observer, byte sessionId, CancellationToken token)
    {
        while (true)
        {
            var datagram = await observer.ReceiveAsync(token);
            var reader = new PacketReader(null, datagram.Buffer);
            if (datagram.Buffer.Length >= 14 && reader.Read<UdpPluginProtocol>() == UdpPluginProtocol.CarUpdate
                && reader.Read<byte>() == sessionId && reader.Read<Vector3>() == _position)
            {
                _observedPositions++;
                _lastObservedPositionMs = _clock.ElapsedMilliseconds;
            }
        }
    }

    private async ValueTask<PacketReader> ReadTcpAsync(NetworkStream stream, CancellationToken token)
    {
        var reader = new PacketReader(stream, _tcpReceiveBuffer);
        int size = await reader.ReadPacketAsync(token);
        if (size == 0)
            throw new IOException("The server closed the TCP connection.");

        reader.SliceBuffer(size);
        return reader;
    }

    private async ValueTask SendTcpAsync<T>(NetworkStream stream, T packet, CancellationToken token) where T : IOutgoingNetworkPacket
    {
        await _tcpSendLock.WaitAsync(token);
        try
        {
            var writer = new PacketWriter(stream, _tcpSendBuffer);
            writer.WritePacket(in packet);
            await writer.SendAsync(token);
        }
        finally
        {
            _tcpSendLock.Release();
        }
    }

    private static ValueTask<int> SendUdpAsync<T>(Socket socket, byte[] buffer, T packet, CancellationToken token)
        where T : IOutgoingNetworkPacket
    {
        var writer = new PacketWriter(buffer);
        int length = writer.WritePacket(in packet);
        return socket.SendAsync(buffer.AsMemory(0, length), SocketFlags.None, token);
    }

    public void Dispose()
    {
        _heartbeatStop?.Cancel();
        _heartbeatStop?.Dispose();
        _udp.Dispose();
        _tcp.Dispose();
    }
}

/// <summary>The server answered the join with something other than a slot.</summary>
internal sealed class JoinRejectedException(string message, ACServerProtocol answer) : IOException(message)
{
    public ACServerProtocol Answer => answer;
}

/// <summary>Where a scripted car is. A negative speed drives backwards.</summary>
internal readonly record struct CarPose(LapSample Sample, LapSample Ahead, float SpeedMs);
