using System;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Web;
using AssettoServer.Server.Configuration;
using AssettoServer.Utils;
using Microsoft.Extensions.Hosting;
using Polly;
using Serilog;

namespace AssettoServer.Server;

public class KunosLobbyRegistration : BackgroundService
{
    private static readonly TimeSpan SecondServerDelay = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);

    private readonly ACServerConfiguration _configuration;
    private readonly SessionManager _sessionManager;
    private readonly EntryCarManager _entryCarManager;
    private readonly HttpClient _httpClient;

    public KunosLobbyRegistration(ACServerConfiguration configuration, SessionManager sessionManager, EntryCarManager entryCarManager, HttpClient httpClient)
    {
        _configuration = configuration;
        _sessionManager = sessionManager;
        _entryCarManager = entryCarManager;
        _httpClient = httpClient;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_configuration.Server.RegisterToLobby)
            return;

        try
        {
            await RegisterToLobbyWithRetryAsync(stoppingToken);
        }
        catch (Exception) when (stoppingToken.IsCancellationRequested)
        {
            return;
        }
        catch (KunosLobbyException ex) when (ex.Message == "ERROR,INVALID SERVER,CHECK YOUR PORT FORWARDING SETTINGS")
        {
            PrintPortForwardingHelp();
            return;
        }
        catch (Exception ex)
        {
            Log.Error("Lobby registration failed: {Reason}. The server keeps running, but is missing from the public server list", LobbyFailures.Describe(ex));
            Log.Debug(ex, "Details of the failed lobby registration");

            // After a timeout the updates go on: the lobby asks for a new registration once it answers again
            if (ex is not OperationCanceledException)
                return;
        }

        var monitor = new LobbyUpdateMonitor(Log.Logger);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);
                await Policy
                    .Handle<KunosLobbyException>()
                    .Or<HttpRequestException>()
                    .Or<OperationCanceledException>(_ => !stoppingToken.IsCancellationRequested)
                    .WaitAndRetryAsync(3, attempt => TimeSpan.FromSeconds(attempt * 10))
                    .ExecuteAsync(PingLobbyWithRetryAsync, stoppingToken);
                monitor.Succeeded();
            }
            catch (Exception) when (stoppingToken.IsCancellationRequested) { }
            catch (Exception ex)
            {
                monitor.Failed(ex);
            }
        }
    }

    private void PrintPortForwardingHelp()
    {
        var localIp = NetworkUtils.GetPrimaryIpAddress();
        var routerIp = NetworkUtils.GetGatewayAddressForInterfaceWithIpAddress(localIp);
        Log.Error("""
                  Your ports are not forwarded correctly or your firewall is blocking the connection.
                  The server will continue to run, but players outside of your network won't be able to join.
                  To fix this, check your firewall settings or go into your router settings and create Port Forwards for these ports:
                  Port {UdpPort} UDP
                  Port {TcpPort} TCP
                  Port {HttpPort} TCP
                  Local IP: {LocalIp}
                  Router Page: {RouterPage}
                  Since instructions are different for each router, search in Google for "how to port forward" with the name of your router and/or ISP.
                  """, _configuration.Server.UdpPort, _configuration.Server.TcpPort, _configuration.Server.HttpPort, localIp, routerIp != null ? $"http://{routerIp}/" : "unknown");
    }

    private async Task RegisterToLobbyWithRetryAsync(CancellationToken token)
    {
        await LobbyFailures.WithFallbackAsync(RegisterToLobbyAsync,
            "http://93.57.10.21/lobby.ashx/register", "http://lobby.assettocorsa.net/lobby.ashx/register",
            SecondServerDelay, Log.Logger, token);
    }

    private async Task RegisterToLobbyAsync(string url, CancellationToken token)
    {
        var cfg = _configuration.Server;
        var builder = new UriBuilder(url);
        var queryParams = HttpUtility.ParseQueryString(builder.Query);

        string cars = string.Join(',', _entryCarManager.EntryCars.Select(c => c.Model).Distinct());
        
        // Truncate cars list, Lobby will return 404 when the URL is too long
        const int maxLen = 1200;
        if (cars.Length > maxLen)
        {
            cars = cars[..maxLen];
            int last = cars.LastIndexOf(',');
            cars = cars[..last];
        }
        
        queryParams["name"] = cfg.Name + (_configuration.Extra.EnableServerDetails ? $" ℹ{_configuration.Server.HttpPort}" : "");
        queryParams["port"] = cfg.UdpPort.ToString();
        queryParams["tcp_port"] = cfg.TcpPort.ToString();
        queryParams["max_clients"] = cfg.MaxClients.ToString();
        queryParams["track"] = _configuration.FullTrackName;
        queryParams["cars"] = cars;
        queryParams["timeofday"] = ((int)cfg.SunAngle).ToString();
        queryParams["sessions"] = string.Join(',', _configuration.Sessions.Select(s => (int)s.Type));
        queryParams["durations"] = string.Join(',', _configuration.Sessions.Select(s => s.AdvertisedDuration));
        queryParams["password"] = string.IsNullOrEmpty(cfg.Password) ? "0" : "1";
        queryParams["version"] = "202";
        queryParams["pickup"] = "1";
        queryParams["autoclutch"] = cfg.AutoClutchAllowed ? "1" : "0";
        queryParams["abs"] = cfg.ABSAllowed.ToString();
        queryParams["tc"] = cfg.TractionControlAllowed.ToString();
        queryParams["stability"] = cfg.StabilityAllowed ? "1" : "0";
        queryParams["legal_tyres"] = cfg.LegalTyres;
        queryParams["fixed_setup"] = _configuration.EntryList.Cars.Any(c => c.FixedSetup != null) ? "1" : "0";
        queryParams["timed"] = _configuration.HasTimedRace ? "1" : "0";
        queryParams["extra"] = cfg.HasExtraLap ? "1" : "0";
        queryParams["pit"] = cfg.PitWindowEnd > 0 ? "1" : "0";
        queryParams["inverted"] = cfg.InvertedGridPositions.ToString();
        builder.Query = queryParams.ToString();

        Log.Information("Registering server to lobby...");
        string body = await LobbyFailures.GetBodyAsync(_httpClient, builder.ToString(), RequestTimeout, token);

        if (!body.StartsWith("OK"))
        {
            throw new KunosLobbyException(body);
        }
        
        Log.Information("Lobby registration successful");
    }

    private async Task PingLobbyWithRetryAsync(CancellationToken token)
    {
        await LobbyFailures.WithFallbackAsync(PingLobbyAsync,
            "http://93.57.10.21/lobby.ashx/ping", "http://lobby.assettocorsa.net/lobby.ashx/ping",
            SecondServerDelay, Log.Logger, token);
    }

    private async Task PingLobbyAsync(string url, CancellationToken token)
    {
        var builder = new UriBuilder(url);
        var queryParams = HttpUtility.ParseQueryString(builder.Query);
        
        var session = _sessionManager.CurrentSession;
        queryParams["session"] = ((int)session.Configuration.Type).ToString();
        queryParams["timeleft"] = (session.TimeLeftMilliseconds / 1000).ToString();
        queryParams["port"] = _configuration.Server.UdpPort.ToString();
        queryParams["clients"] = _entryCarManager.ConnectedCars.Count.ToString();
        queryParams["track"] = _configuration.FullTrackName;
        queryParams["pickup"] = "1";
        builder.Query = queryParams.ToString();
        
        string body = await LobbyFailures.GetBodyAsync(_httpClient, builder.ToString(), RequestTimeout, token);

        if (!body.StartsWith("OK"))
        {
            if (body is "ERROR - RESTART YOUR SERVER TO REGISTER WITH THE LOBBY" 
                or "ERROR,SERVER NOT REGISTERED WITH LOBBY - PLEASE RESTART")
            {
                await RegisterToLobbyWithRetryAsync(token);
            }
            else
            {
                throw new KunosLobbyException(body);
            }
        }
    }
}

public class KunosLobbyException : Exception
{
    public KunosLobbyException()
    {
    }

    public KunosLobbyException(string message)
        : base(message)
    {
    }

    public KunosLobbyException(string message, Exception inner)
        : base(message, inner)
    {
    }
}
