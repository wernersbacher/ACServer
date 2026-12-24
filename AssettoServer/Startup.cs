using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using Serilog;
using AssettoServer.Commands;
using AssettoServer.Commands.Contexts;
using AssettoServer.Commands.TypeParsers;
using AssettoServer.Network;
using AssettoServer.Network.Http;
using AssettoServer.Network.Http.Authentication;
using AssettoServer.Network.Rcon;
using AssettoServer.Network.Tcp;
using AssettoServer.Network.Udp;
using AssettoServer.Server;
using AssettoServer.Server.Admin;
using AssettoServer.Server.Ai;
using AssettoServer.Server.Blacklist;
using AssettoServer.Server.CMContentProviders;
using AssettoServer.Server.Configuration;
using AssettoServer.Server.Configuration.Serialization;
using AssettoServer.Server.GeoParams;
using AssettoServer.Server.OpenSlotFilters;
using AssettoServer.Server.Plugin;
using AssettoServer.Server.Steam;
using AssettoServer.Server.TrackParams;
using AssettoServer.Server.UserGroup;
using AssettoServer.Server.Weather;
using AssettoServer.Server.Whitelist;
using AssettoServer.Utils;
using Autofac;
using JetBrains.Annotations;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.Systemd;
using Prometheus;
using Qmmands;

namespace AssettoServer;

public class Startup
{
    private readonly ACServerConfiguration _configuration;
    private readonly ACPluginLoader _loader;

    public Startup(ACServerConfiguration configuration)
    {
        _configuration = configuration;
        _loader = new ACPluginLoader(configuration.LoadPluginsFromWorkdir);
    }

    [UsedImplicitly]
    public void ConfigureContainer(ContainerBuilder builder)
    {
        builder.RegisterInstance(_configuration);
        builder.RegisterInstance(_loader);
        // Also in offline mode: the bridge refuses every address but loopback
        var stewardship = StewardAdjudicationBridge.FromEnvironment();
        builder.RegisterInstance(stewardship);
        
        // Services are started sequentially, some services depend on others so order is important
        builder.RegisterType<ACServer>().AsSelf().As<IHostedService>().SingleInstance();
        // Before the TCP server, so that no client connects before solo sessions hook its first update
        builder.RegisterType<SoloSessionService>().AsSelf().As<IHostedService>().SingleInstance();
        builder.RegisterType<ACTcpServer>().AsSelf().As<IHostedService>().SingleInstance();
        builder.RegisterType<ACUdpServer>().AsSelf().As<IHostedService>().SingleInstance();
        builder.RegisterType<ConnectionGhostService>().AsSelf().As<IHostedService>().SingleInstance();
        builder.RegisterType<SpectatorStandstillService>().As<IHostedService>().SingleInstance();
        builder.RegisterModule(new WeatherModule(_configuration));
        builder.RegisterModule(new AiModule(_configuration));
        builder.RegisterType<FileBasedUserGroupProvider>().AsSelf().As<IUserGroupProvider>().As<IHostedService>().SingleInstance();
        builder.RegisterType<SignalHandler>().AsSelf().As<IHostedService>().SingleInstance();
        builder.RegisterType<HttpInfoCache>().AsSelf().As<IHostedService>().SingleInstance();
        builder.RegisterType<SystemdNotifyService>().AsSelf().As<IHostedService>().SingleInstance();
        builder.RegisterType<SystemdLifecycle>().AsSelf().As<IHostedService>().SingleInstance();
        RegisterLegacyPluginInterface();
        RegisterSteam();
        RegisterRcon();
        
        foreach (var plugin in _loader.LoadedPlugins)
        {
            if (plugin.ConfigurationType != null) builder.RegisterType(plugin.ConfigurationType).AsSelf();
            builder.RegisterModule(plugin.Instance);
        }

        // These are IHostedLifecycleServices using StartingAsync
        builder.RegisterType<EntryCarManager>().AsSelf().SingleInstance().IfNotRegistered(typeof(EntryCarManager));
        builder.Register<IHostedService>(ctx => ctx.Resolve<EntryCarManager>()).SingleInstance();
        builder.RegisterType<ChecksumManager>().AsSelf().As<IHostedService>().SingleInstance();
        builder.RegisterType<SessionManager>().AsSelf().As<IHostedService>().SingleInstance();
        // the command channel of the ACPitwall bridge (does nothing unless the bridge is enabled)
        builder.RegisterType<ServerStewardCommandTarget>().As<IStewardCommandTarget>().SingleInstance();
        builder.RegisterType<StewardCommandChannel>().AsSelf().As<IHostedService>().SingleInstance();
        // the server events for ACPitwall's Steward (only the kinds ACPitwall asks for over the command channel)
        builder.RegisterType<StewardEventQueue>().AsSelf().SingleInstance();
        builder.RegisterType<ServerStewardEventSource>().AsSelf().SingleInstance().AutoActivate();
        builder.RegisterType<ServerStewardPositionMonitor>().AsSelf().SingleInstance().AutoActivate();
        builder.RegisterType<ServerStewardConnectionQualityMonitor>().AsSelf().SingleInstance().AutoActivate();
        builder.RegisterType<ServerStewardIncidentRecorder>().AsSelf().SingleInstance().AutoActivate();
        builder.RegisterType<ServerStewardReplayEvents>().AsSelf().SingleInstance().AutoActivate();
        // the movement of the cars for ACPitwall's 3D view (POST /positions)
        builder.RegisterType<ServerStewardCarStates>().AsSelf().As<IHostedService>().SingleInstance().AutoActivate();
        builder.RegisterType<StewardEventStream>().AsSelf().As<IHostedService>().SingleInstance();
        // the messages of ACPitwall's Steward app over CSP online events (only with the bridge and client messages on)
        builder.RegisterType<StewardAppMessages>().AsSelf().SingleInstance().AutoActivate();
        builder.RegisterType<GeoParamsManager>().AsSelf().As<IHostedService>().SingleInstance();
        
        // Do this last so we don't register before a plugin fails to start
        builder.RegisterType<UpnpService>().AsSelf().As<IHostedService>().SingleInstance();
        builder.RegisterType<KunosLobbyRegistration>().AsSelf().As<IHostedService>().SingleInstance();
        
        // No hosted services below this line
        
        builder.RegisterType<HttpClient>().AsSelf();
        builder.RegisterType<ACTcpClient>().AsSelf();
        builder.RegisterType<EntryCar>().AsSelf();
        builder.RegisterType<ChatCommandContext>().AsSelf();
        builder.RegisterType<RconCommandContext>().AsSelf();
        builder.RegisterType<SessionState>().AsSelf();
        builder.RegisterType<ACClientTypeParser>().AsSelf();
        builder.RegisterType<ChatService>().AsSelf().SingleInstance().AutoActivate();
        builder.RegisterType<CSPFeatureManager>().AsSelf().SingleInstance();
        builder.RegisterType<UserGroupManager>().AsSelf().SingleInstance();
        builder.RegisterType<FileBasedUserGroup>().AsSelf();
        builder.RegisterType<AdminService>().As<IAdminService>().SingleInstance();
        builder.RegisterType<BlacklistService>().As<IBlacklistService>().SingleInstance();
        builder.RegisterType<WhitelistService>().As<IWhitelistService>().SingleInstance();
        builder.RegisterType<IniTrackParamsProvider>().As<ITrackParamsProvider>().SingleInstance();
        builder.RegisterType<CSPServerScriptProvider>().AsSelf().SingleInstance();
        builder.RegisterType<CSPClientMessageTypeManager>().AsSelf().SingleInstance();
        builder.RegisterType<CSPClientMessageHandler>().AsSelf().SingleInstance();
        builder.RegisterType<VoteManager>().AsSelf().SingleInstance();
        builder.RegisterType<IpApiGeoParamsProvider>().As<IGeoParamsProvider>();
        builder.RegisterType<CSPServerExtraOptions>().AsSelf().SingleInstance();
        builder.RegisterType<OpenSlotFilterChain>().AsSelf().SingleInstance();
        builder.RegisterType<WhitelistSlotFilter>().As<IOpenSlotFilter>();
        builder.RegisterType<GuidSlotFilter>().As<IOpenSlotFilter>();
        builder.RegisterType<ConfigurationSerializer>().AsSelf();
        builder.RegisterType<DefaultCMContentProvider>().As<ICMContentProvider>().SingleInstance();
        builder.RegisterType<CommandService>().AsSelf().SingleInstance();

        _configuration.LoadPluginConfiguration(_loader, builder);
        return;
        
        void RegisterLegacyPluginInterface()
        {
            if (_configuration.Extra.EnableLegacyPluginInterface || stewardship.IsEnabled)
            {
                builder.RegisterType<UdpPluginServer>().AsSelf().As<IHostedService>().SingleInstance();
            }
        }

        void RegisterSteam()
        {
            if (_configuration.Extra.UseSteamAuth)
            {
                builder.RegisterType<SteamService>().AsSelf().As<IHostedService>().SingleInstance();
                builder.RegisterType<SteamSlotFilter>().As<IOpenSlotFilter>();
            }
        }

        void RegisterRcon()
        {
            if (_configuration.Extra.RconPort != 0)
            {
                builder.RegisterType<RconClient>().AsSelf();
                builder.RegisterType<RconServer>().AsSelf().As<IHostedService>().SingleInstance();
            }
        }
    }
    
    // This method gets called by the runtime. Use this method to add services to the container.
    // For more information on how to configure your application, visit https://go.microsoft.com/fwlink/?LinkID=398940
    public void ConfigureServices(IServiceCollection services)
    {
        services.Configure<HostOptions>(options =>
        {
            options.ShutdownTimeout = TimeSpan.FromSeconds(5);
            // This defaults to false, explicitly adding it here in case someone thinks it could be changed...
            // We can't due to dependencies between hosted services
            options.ServicesStartConcurrently = false;
            // Same for shutdown, otherwise we might not get the server shutdown chat message out
            options.ServicesStopConcurrently = false;
        });
        // We are not using AddSystemd because we cannot use that lifetime as-is:
        // When using Program.RestartServer it would send STOPPING=1 to systemd.
        // systemd docs say:
        // Starting with version 259, transitioning to the STOPPING state is final and cannot be
        // undone with another notification. If after sending "STOPPING=1" the service doesn't terminate within the stop
        // timeout, all remaining processes in the unit will be killed. 
        services.AddSingleton<ISystemdNotifier>(_ =>
        {
            var notifier = new SystemdNotifier();
            // .NET would clear the env var here so it is not inherited to child processes.
            // In our case that would be bad because it would be gone after an in-process server restart
            // Environment.SetEnvironmentVariable("NOTIFY_SOCKET", null);
            return notifier;
        });
        services.AddCors(options =>
        {
            options.AddPolicy(name: "ServerQueryPolicy", 
                policy => { policy.WithOrigins(_configuration.Extra.CorsAllowedOrigins?.ToArray() ?? []); });
        });
        services.AddAuthentication(o =>
            {
                o.DefaultScheme = "";
            })
            .AddScheme<ACClientAuthenticationSchemeOptions, ACClientAuthenticationHandler>(
                ACClientAuthenticationSchemeOptions.Scheme, _ => { });
        services.AddAuthorization();
        
        var mvcBuilder = services.AddControllers();
        
        mvcBuilder.AddJsonOptions(options =>
        {
            options.JsonSerializerOptions.TypeInfoResolverChain.Insert(0, JsonSourceGenerationContext.Default);
            options.JsonSerializerOptions.Converters.Add(new Vector3JsonConverter());
        });

        if (_configuration.Extra.EnablePlugins != null)
        {
            var pluginLoadStart = Stopwatch.GetTimestamp();
            _loader.LoadPlugins(_configuration.Extra.EnablePlugins);
            Log.Debug("Loaded {PluginCount} plugins in {ElapsedMs:0} ms", _loader.LoadedPlugins.Count, Stopwatch.GetElapsedTime(pluginLoadStart).TotalMilliseconds);

            foreach (var plugin in _loader.LoadedPlugins)
            {
                plugin.Instance.ConfigureServices(services);
                mvcBuilder.AddApplicationPart(plugin.Assembly);
            }
        }
    }

    // This method gets called by the runtime. Use this method to configure the HTTP request pipeline.
    public void Configure(IApplicationBuilder app, IWebHostEnvironment env)
    {
        if (env.IsDevelopment())
        {
            app.UseDeveloperExceptionPage();
        }

        app.UseRouting();
        app.UseCors();
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseStaticFiles(new StaticFileOptions
        {
            RequestPath = "/static",
            ServeUnknownFileTypes = true,
        });

        app.UseEndpoints(endpoints =>
        {
            endpoints.MapMetrics();
            endpoints.MapControllers();
        });
        
        foreach (var plugin in _loader.LoadedPlugins)
        {
            var wwwrootPath = Path.Combine(plugin.Directory, "wwwroot");
            if (Directory.Exists(wwwrootPath))
            {
                app.UseStaticFiles(new StaticFileOptions
                {
                    FileProvider = new PhysicalFileProvider(wwwrootPath),
                    RequestPath = $"/static/{plugin.Name}",
                    ServeUnknownFileTypes = true,
                });
            }
            
            plugin.Instance.Configure(app, env);
        }
    }
}
