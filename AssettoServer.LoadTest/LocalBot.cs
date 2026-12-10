using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Numerics;
using AssettoServer.Shared.Network.Http.Responses;
using AssettoServer.Shared.Network.Packets;
using AssettoServer.Shared.Network.Packets.Incoming;
using AssettoServer.Shared.Network.Packets.Outgoing;
using AssettoServer.Shared.Network.Packets.Outgoing.Handshake;
using AssettoServer.Shared.Network.Packets.Shared;

namespace AssettoServer.LoadTest;

internal sealed class LocalBot
{
    private const uint CspVersion = 3424;
    private static readonly Vector3 Position = new(1, 0, 1);
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly byte[] _tcpReceiveBuffer = new byte[ushort.MaxValue + 2];
    private readonly byte[] _tcpSendBuffer = new byte[ushort.MaxValue + 2];
    private int _tcpPackets;
    private int _udpPackets;
    private int _pongs;
    private int _positionsSent;
    private int _observedPositions;
    private bool _cspHandshakeAnswered;
    private long _lastObservedPositionMs;
    private bool _welcomed;

    public static async Task RunAsync(ushort httpPort, TimeSpan duration, string content, string? car,
        ushort? observePort, CancellationToken cancellationToken)
    {
        using var observer = observePort is ushort port ? new UdpClient(new IPEndPoint(IPAddress.Loopback, port)) : null;
        using var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false });
        using var setup = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        setup.CancelAfter(TimeSpan.FromSeconds(15));
        var info = await http.GetFromJsonAsync<InfoResponse>($"http://127.0.0.1:{httpPort}/INFO", setup.Token)
            ?? throw new IOException("/INFO returned no server information.");
        if (info.TPort == 0 || info.Port == 0 || info.Pass)
            throw new IOException("The test needs a local server with TCP and UDP ports and an empty password.");

        car ??= info.Cars?.FirstOrDefault() ?? throw new IOException("The server advertised no car models.");
        var bot = new LocalBot();
        using var tcp = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
        using var udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        await tcp.ConnectAsync(IPAddress.Loopback, info.TPort, setup.Token);
        var stream = tcp.GetStream();
        var handshake = await bot.HandshakeAsync(stream, content, car, info.Port, setup.Token);
        await bot.ConnectUdpAsync(udp, handshake, setup.Token);
        Console.WriteLine($"Connected to {handshake.ServerName} as slot {handshake.SessionId}, {handshake.CarModel}, {handshake.RefreshRateHz} Hz.");
        await bot.DriveAsync(stream, udp, observer, handshake, duration, cancellationToken);
    }

    private async Task<HandshakeResponse> HandshakeAsync(NetworkStream stream, string content, string car, ushort udpPort,
        CancellationToken token)
    {
        await SendTcpAsync(stream, new HandshakeRequest
        {
            ClientVersion = 202,
            Guid = 76561197960265729UL,
            Name = "Local Load Test",
            Team = "",
            Nation = "",
            RequestedCar = car,
            Password = "",
            Features = $"CLIENT_MESSAGES,CUSTOM_UPDATE,{CspVersion}"
        }, token);

        var reader = await ReadTcpAsync(stream, token);
        var id = reader.Read<ACServerProtocol>();
        if (id != ACServerProtocol.NewCarConnection)
            throw new IOException($"Server rejected the connection ({id}).");

        var handshake = reader.ReadPacket<HandshakeResponse>();
        if (handshake.UdpPort != udpPort || handshake.RefreshRateHz == 0)
            throw new IOException("The handshake UDP port or refresh rate disagrees with the test setup.");

        await SendTcpAsync(stream, LocalContent.BuildChecksums(content, handshake), token);
        return handshake;
    }

    private async Task ConnectUdpAsync(Socket socket, HandshakeResponse handshake, CancellationToken token)
    {
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        socket.Connect(IPAddress.Loopback, handshake.UdpPort);
        byte[] request = [(byte)ACServerProtocol.CarConnect, handshake.SessionId];
        byte[] response = new byte[32];
        await socket.SendAsync(request, SocketFlags.None, token);
        int length = await socket.ReceiveAsync(response, SocketFlags.None, token);
        if (length != 1 || response[0] != (byte)ACServerProtocol.CarConnect)
            throw new IOException("The server did not acknowledge the UDP car connection.");
    }

    private async Task DriveAsync(NetworkStream stream, Socket udp, UdpClient? observer, HandshakeResponse handshake,
        TimeSpan duration, CancellationToken cancellationToken)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var started = Stopwatch.GetTimestamp();
        Task drive = SendPositionsAsync(udp, handshake.RefreshRateHz, started, duration, stop.Token);
        Task[] tasks = observer == null
            ? [drive, ReadServerTcpAsync(stream, handshake.SessionId, stop.Token), ReadServerUdpAsync(udp, stop.Token)]
            : [drive, ReadServerTcpAsync(stream, handshake.SessionId, stop.Token), ReadServerUdpAsync(udp, stop.Token), ObservePositionsAsync(observer, handshake.SessionId, stop.Token)];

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
        Console.WriteLine($"Completed {elapsed.TotalSeconds:F1} s. Positions sent: {_positionsSent} ({_positionsSent / elapsed.TotalSeconds:F2} Hz). TCP received: {_tcpPackets}. UDP received: {_udpPackets}. Pongs sent: {_pongs}.");
        if (_cspHandshakeAnswered)
            Console.WriteLine($"CSP handshake answered with version {CspVersion}.");
        if (observer != null)
            Console.WriteLine($"Positions verified on local UDP plugin feed: {_observedPositions}.");
    }

    private async Task SendPositionsAsync(Socket socket, byte rate, long started, TimeSpan duration, CancellationToken token)
    {
        var buffer = new byte[64];
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1d / rate));
        do
        {
            var position = new PositionUpdateIn(unchecked((byte)_positionsSent), unchecked((uint)_clock.ElapsedMilliseconds),
                Position, Vector3.Zero, Vector3.Zero, 0, 0, 0, 0, 0, 0, 0, 0, default, 0, 0, 0);
            await SendUdpAsync(socket, buffer, position, token);
            _positionsSent++;
            await timer.WaitForNextTickAsync(token);
        } while (Stopwatch.GetElapsedTime(started) < duration);
    }

    private async Task ReadServerTcpAsync(NetworkStream stream, byte sessionId, CancellationToken token)
    {
        while (true)
        {
            var reader = await ReadTcpAsync(stream, token);
            _tcpPackets++;
            var id = reader.Read<ACServerProtocol>();
            if (id == ACServerProtocol.KickCar && reader.Read<byte>() == sessionId)
                throw new IOException($"The server kicked the bot ({reader.Read<KickReason>()}).");
            if (id == ACServerProtocol.CarDisconnected && reader.Read<byte>() == sessionId)
                throw new IOException("The server disconnected the bot.");

            if (id == ACServerProtocol.WelcomeMessage)
                _welcomed = true;

            if (id == ACServerProtocol.Extended && reader.Read<CSPMessageTypeTcp>() == CSPMessageTypeTcp.ClientMessage)
            {
                reader.Read<byte>(); // Sender session ID on server-to-client messages
                if (reader.Read<CSPClientMessageType>() != CSPClientMessageType.HandshakeIn)
                    continue;

                uint minimumVersion = reader.Read<uint>();
                bool requiresWeatherFx = reader.Read<bool>();
                if (minimumVersion > CspVersion || requiresWeatherFx)
                    throw new IOException($"This test profile supports CSP handshake version {CspVersion} without WeatherFX. Server minimum: {minimumVersion}, WeatherFX required: {requiresWeatherFx}.");

                await SendTcpAsync(stream, new CSPHandshakeOut { Version = CspVersion }, token);
                _cspHandshakeAnswered = true;
            }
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
            var reader = new PacketReader(null, receiveBuffer.AsMemory(0, length));
            if (length == 7 && reader.Read<ACServerProtocol>() == ACServerProtocol.PingUpdate)
            {
                var ping = reader.ReadPacket<PingRequest>();
                await SendUdpAsync(socket, sendBuffer, new PingResponse
                {
                    Time = unchecked((int)ping.Time),
                    ClientTime = unchecked((int)_clock.ElapsedMilliseconds)
                }, token);
                _pongs++;
            }
        }
    }

    private async Task ObservePositionsAsync(UdpClient observer, byte sessionId, CancellationToken token)
    {
        while (true)
        {
            var datagram = await observer.ReceiveAsync(token);
            var reader = new PacketReader(null, datagram.Buffer);
            if (datagram.Buffer.Length >= 14 && reader.Read<UdpPluginProtocol>() == UdpPluginProtocol.CarUpdate
                && reader.Read<byte>() == sessionId && reader.Read<Vector3>() == Position)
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

    private ValueTask SendTcpAsync<T>(NetworkStream stream, T packet, CancellationToken token) where T : IOutgoingNetworkPacket
    {
        var writer = new PacketWriter(stream, _tcpSendBuffer);
        writer.WritePacket(in packet);
        return writer.SendAsync(token);
    }

    private static ValueTask<int> SendUdpAsync<T>(Socket socket, byte[] buffer, T packet, CancellationToken token)
        where T : IOutgoingNetworkPacket
    {
        var writer = new PacketWriter(buffer);
        int length = writer.WritePacket(in packet);
        return socket.SendAsync(buffer.AsMemory(0, length), SocketFlags.None, token);
    }
}
