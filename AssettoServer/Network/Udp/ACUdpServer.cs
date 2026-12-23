using System;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using AssettoServer.Network.Tcp;
using AssettoServer.Server;
using AssettoServer.Server.Configuration;
using AssettoServer.Shared.Model;
using AssettoServer.Shared.Network.Packets;
using AssettoServer.Shared.Network.Packets.Incoming;
using AssettoServer.Shared.Utils;
using Microsoft.Extensions.Hosting;
using Serilog;

namespace AssettoServer.Network.Udp;

public class ACUdpServer : BackgroundService
{
    private readonly ACServerConfiguration _configuration;
    private readonly SessionManager _sessionManager;
    private readonly EntryCarManager _entryCarManager;
    private readonly CSPClientMessageHandler _clientMessageHandler;
    private readonly ushort _port;
    private readonly Socket _socket;
    
    private readonly ConcurrentDictionary<SocketAddress, ACTcpClient> _endpointClients = new();
    private static readonly byte[] CarConnectResponse = [(byte)ACServerProtocol.CarConnect];
    private readonly byte[] _lobbyCheckResponse;
    private long _oversizedDatagrams;
    private long _shortDatagrams;

    private static readonly int PositionUpdateDatagramSize = 1 + Marshal.SizeOf<PositionUpdateIn>();
    private const int PingResponseDatagramSize = 1 + sizeof(int) + sizeof(int);

    /// <summary>
    /// Smallest datagram, packet id included, that carries a complete packet of this type. The packet reader pads a
    /// short datagram with zeros, so a truncated position update would otherwise be applied as a real one at the origin.
    /// </summary>
    internal static int MinimumDatagramSize(ACServerProtocol packetId) => packetId switch
    {
        ACServerProtocol.PositionUpdate => PositionUpdateDatagramSize,
        ACServerProtocol.PingPong => PingResponseDatagramSize,
        ACServerProtocol.CarConnect => 2,
        ACServerProtocol.SessionRequest => 2,
        ACServerProtocol.Extended => 2,
        _ => 1
    };

    public ACUdpServer(SessionManager sessionManager,
        ACServerConfiguration configuration,
        EntryCarManager entryCarManager,
        CSPClientMessageHandler clientMessageHandler)
    {
        _sessionManager = sessionManager;
        _configuration = configuration;
        _entryCarManager = entryCarManager;
        _clientMessageHandler = clientMessageHandler;
        _port = _configuration.Server.UdpPort;
        _socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        
        _lobbyCheckResponse = new byte[3];
        _lobbyCheckResponse[0] = (byte)ACServerProtocol.LobbyCheck;
        ushort httpPort = _configuration.Server.HttpPort;
        MemoryMarshal.Write(_lobbyCheckResponse.AsSpan(1), in httpPort);
    }
    
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        Log.Information("Starting UDP server on port {Port}", _port);

        _socket.DisableUdpIcmpExceptions();       
        _socket.ReceiveTimeout = 1000;
        _socket.Bind(new IPEndPoint(_configuration.ListenAddress, _port));
        await Task.Factory.StartNew(() => ReceiveLoop(stoppingToken), TaskCreationOptions.LongRunning);
    }

    private void ReceiveLoop(CancellationToken stoppingToken)
    {
        byte[] buffer = new byte[1500];
        var address = new SocketAddress(AddressFamily.InterNetwork);
        
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var bytesRead = _socket.ReceiveFrom(buffer, SocketFlags.None, address);
                OnReceived(address, buffer, bytesRead);
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.TimedOut) { }
            // A datagram larger than the buffer is no AC packet. Anyone can send one, so it must not flood the error log.
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.MessageSize)
            {
                if (Interlocked.Increment(ref _oversizedDatagrams) == 1)
                    Log.Warning("Dropped a UDP datagram larger than {BufferSize} bytes, further ones are dropped silently", buffer.Length);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Error in UDP receive loop");
            }
        }

        _socket.Dispose();
    }

    public void Send(SocketAddress address, byte[] buffer, int offset, int size)
    {
        _socket.SendTo(buffer.AsSpan(offset, size), SocketFlags.None, address);
    }

    private void OnReceived(SocketAddress address, byte[] buffer, int size)
    {
        try
        {
            if (size == 0)
                return;

            var packetReader = new PacketReader(null, buffer.AsMemory(0, size));

            var packetId = (ACServerProtocol)packetReader.Read<byte>();
            if (size < MinimumDatagramSize(packetId))
            {
                // Once, so a client that really sends shorter packets shows up in the log instead of silently freezing
                if (_endpointClients.ContainsKey(address) && Interlocked.Increment(ref _shortDatagrams) == 1)
                    Log.Warning("Dropped a truncated UDP packet {PacketId} of {Size} bytes (expected at least {MinimumSize}) from a connected client, further ones are dropped silently",
                        packetId, size, MinimumDatagramSize(packetId));
                return;
            }

            if (packetId == ACServerProtocol.CarConnect)
            {
                int sessionId = packetReader.Read<byte>();
                if (_entryCarManager.ConnectedCars.TryGetValue(sessionId, out EntryCar? car) &&
                    car.Client is { IsDisconnectRequested: false } connectingClient)
                {
                    if (_endpointClients.TryGetValue(address, out var associated))
                    {
                        if (associated == connectingClient)
                            Send(address, CarConnectResponse, 0, CarConnectResponse.Length);
                        return;
                    }

                    var endpoint = address.Clone();
                    if (connectingClient.TryAssociateUdp(endpoint))
                    {
                        _endpointClients[endpoint] = connectingClient;
                        connectingClient.Disconnecting += OnClientDisconnecting;
                        if (connectingClient.IsDisconnectRequested)
                        {
                            OnClientDisconnecting(connectingClient, EventArgs.Empty);
                            return;
                        }

                        Send(address, CarConnectResponse, 0, CarConnectResponse.Length);
                    }
                }
            }
            else if (packetId == ACServerProtocol.LobbyCheck)
            {
                Send(address, _lobbyCheckResponse, 0, _lobbyCheckResponse.Length);
            }
            /*else if (packetId == 0xFF)
            {
                if (buffer.Length > 4
                    && packetReader.Read<byte>() == 0xFF
                    && packetReader.Read<byte>() == 0xFF
                    && packetReader.Read<byte>() == 0xFF)
                {
                    Log.Debug("Steam packet received");

                    byte[] data = buffer.AsSpan().ToArray();
                    Server.Steam.HandleIncomingPacket(data, remoteEp);
                }
            }*/
            else if (_endpointClients.TryGetValue(address, out var client) && !client.IsDisconnectRequested)
            {
                var car = client.EntryCar;
                
                if (packetId == ACServerProtocol.SessionRequest)
                {
                    if (_sessionManager.CurrentSession.Configuration.Type != packetReader.Read<SessionType>())
                        _sessionManager.SendCurrentSession(client, StewardEventReasons.SessionRequest);
                }
                else if (packetId == ACServerProtocol.PositionUpdate)
                {
                    // Receive checksums first before sending first update + welcome message.
                    // Plugins might rely on checksums to generate CSP extra options
                    if (client.ChecksumStatus == ChecksumStatus.Pending) return;
                    
                    // Checksum kick only works after we sent the first update, so this must be reachable even if checksum failed already
                    if (!client.HasSentFirstUpdate)
                        client.SendFirstUpdate();
                    
                    if (client.ChecksumStatus == ChecksumStatus.Failed || client.SecurityLevel < _configuration.Extra.MandatoryClientSecurityLevel) return;

                    car.UpdatePosition(packetReader.Read<PositionUpdateIn>());
                }
                else if (packetId == ACServerProtocol.PingPong)
                {
                    var packet = packetReader.ReadPacket<PingResponse>();
                    
                    long currentTime = _sessionManager.ServerTimeMilliseconds;
                    var clockSync = car.ClockSync;
                    if (clockSync.AddSample(currentTime, (uint)packet.Time, (uint)packet.ClientTime))
                    {
                        car.Ping = clockSync.Ping;
                        car.RecentPing = clockSync.RecentPing;
                        car.TimeOffset = clockSync.Offset;
                        car.LastPongTime = currentTime;
                        car.OnPingSampled(clockSync.LastRoundTripTimeMs);
                    }
                }
                else if (_configuration.Extra.EnableUdpClientMessages && packetId == ACServerProtocol.Extended)
                {
                    var extendedId = packetReader.Read<CSPMessageTypeUdp>();
                    if (extendedId == CSPMessageTypeUdp.ClientMessage)
                    {
                        _clientMessageHandler.OnCSPClientMessageUdp(client, packetReader);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Error while receiving a UDP packet");
        }
    }

    private void OnClientDisconnecting(ACTcpClient sender, EventArgs args)
    {
        sender.Disconnecting -= OnClientDisconnecting;
        if (sender.UdpEndpoint is { } endpoint)
            _endpointClients.TryRemove(new(endpoint, sender));
    }
}
