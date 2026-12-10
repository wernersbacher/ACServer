using System.Collections.Concurrent;
using System.Drawing;
using System.Text.Json;
using AssettoServer.Commands;
using AssettoServer.Network.Tcp;
using AssettoServer.Server;
using AssettoServer.Server.Configuration;
using AssettoServer.Server.GeoParams;
using AssettoServer.Shared.Discord;
using CSharpDiscordWebhook.NET.Discord;
using Microsoft.Extensions.Hosting;
using Serilog;

namespace ReportPlugin;

public class ReportPlugin : BackgroundService
{
    private const string ReportsDirectory = "reports";
    private static readonly JsonSerializerOptions AuditJsonOptions = new() { WriteIndented = true };

    internal Guid Key { get; }
    
    private readonly ReportConfiguration _configuration;
    private readonly DiscordWebhook? _webhook;
    private readonly string _serverNameTruncated;
    private readonly EntryCarManager _entryCarManager;
    private readonly CSPServerExtraOptions _cspServerExtraOptions;
    private readonly GeoParamsManager _geoParamsManager;
    private readonly ACServerConfiguration _serverConfiguration;
    private readonly ConcurrentDictionary<ACTcpClient, Replay> _reports = new();
    private readonly ConcurrentQueue<AuditEvent> _events = new();
    private readonly Lock _reportFilesLock = new();
    private readonly Dictionary<Guid, int> _reportsInUse = new();

    public ReportPlugin(
        ReportConfiguration configuration,
        EntryCarManager entryCarManager,
        ChatService chatService,
        CSPServerExtraOptions cspServerExtraOptions,
        ACServerConfiguration serverConfiguration,
        GeoParamsManager geoParamsManager)
    {
        _configuration = configuration;
        _entryCarManager = entryCarManager;
        _cspServerExtraOptions = cspServerExtraOptions;
        _serverConfiguration = serverConfiguration;
        _geoParamsManager = geoParamsManager;

        _entryCarManager.ClientConnected += (sender, _) =>  sender.FirstUpdateSent += OnClientFirstUpdateSent;
        _entryCarManager.ClientDisconnected += OnClientDisconnected;
        chatService.MessageReceived += OnChatMessage;

        _serverNameTruncated = DiscordUtils.SanitizeUsername(serverConfiguration.Server.Name);

        if (!string.IsNullOrEmpty(_configuration.WebhookUrl))
        {
            _webhook = new DiscordWebhook
            {
                Uri = new Uri(_configuration.WebhookUrl)
            };
        }
        
        Key = Guid.NewGuid();
        Directory.CreateDirectory(ReportsDirectory);
    }

    private void OnClientFirstUpdateSent(ACTcpClient sender, EventArgs args)
    {
        try
        {
            var auditEvent = new PlayerConnectedAuditEvent(new AuditClient(sender.EntryCar));
            _events.Enqueue(auditEvent);
            DeleteOldEvents();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Error enqueueing audit event");
        }
    }

    private void OnClientDisconnected(ACTcpClient sender, EventArgs args)
    {
        try
        {
            var auditEvent = new PlayerDisconnectedAuditEvent(new AuditClient(sender));
            _events.Enqueue(auditEvent);
            DeleteOldEvents();

            _reports.TryRemove(sender, out _);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Error enqueueing audit event");
        }
    }

    private void OnChatMessage(ACTcpClient sender, ChatEventArgs args)
    {
        try
        {
            var auditEvent = new ChatMessageAuditEvent(new AuditClient(sender), args.Message);
            _events.Enqueue(auditEvent);
            DeleteOldEvents();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Error enqueueing audit event");
        }
    }

    private void DeleteOldEvents()
    {
        while (_events.TryPeek(out var auditEvent))
        {
            if (auditEvent.Timestamp < DateTime.UtcNow.Subtract(TimeSpan.FromSeconds(_configuration.ClipDurationSeconds)))
            {
                _events.TryDequeue(out _);
            }
            else
            {
                break;
            }
        }
    }

    private AuditLog GetAuditLog(DateTime timestamp)
    {
        DeleteOldEvents();
        var entryList = _entryCarManager.EntryCars.Select(car => new AuditClient(car));
        return new AuditLog(timestamp, entryList, _events.ToList());
    }

    internal async Task<Replay> StoreReplayAsync(Stream body, DateTime timestamp, CancellationToken cancellationToken)
    {
        var id = Guid.NewGuid();
        lock (_reportFilesLock)
            _reportsInUse.Add(id, 1);

        try
        {
            await using (var file = File.Create(ReportPath(id, ".zip")))
                await body.CopyToAsync(file, cancellationToken);

            var auditLog = GetAuditLog(timestamp);
            await File.WriteAllTextAsync(ReportPath(id, ".json"), JsonSerializer.Serialize(auditLog, AuditJsonOptions), cancellationToken);
            return new Replay(id, auditLog);
        }
        finally
        {
            ReleaseReportFiles(id);
        }
    }

    internal async Task<bool> SubmitReport(ACTcpClient client, Replay replay, string reason)
    {
        var zip = new FileInfo(ReportPath(replay.Guid, ".zip"));
        var json = new FileInfo(ReportPath(replay.Guid, ".json"));
        lock (_reportFilesLock)
        {
            if (!zip.Exists || !json.Exists)
                return false;

            _reportsInUse[replay.Guid] = _reportsInUse.GetValueOrDefault(replay.Guid) + 1;
        }

        try
        {
            client.Logger.Information("Report received from {ClientName} ({SessionId}), ID: {Id}, Reason: {Reason}",
                client.Name, client.SessionId, replay.Guid, reason);
            if (_webhook != null)
                await SendToDiscordAsync(_webhook, client, replay, reason, zip, json);
            return true;
        }
        finally
        {
            ReleaseReportFiles(replay.Guid);
        }
    }

    private Task SendToDiscordAsync(DiscordWebhook webhook, ACTcpClient client, Replay replay, string reason, FileInfo zip, FileInfo json)
    {
        var msg = new DiscordMessage
        {
            Username = _serverNameTruncated,
            Embeds = new List<DiscordEmbed>
            {
                new DiscordEmbed
                {
                    Author = new EmbedAuthor
                    {
                        Name = DiscordUtils.Sanitize(client.Name),
                        Url = $"https://steamcommunity.com/profiles/{client.Guid}"
                    },
                    Color = Color.Red,
                    Description = DiscordUtils.Sanitize(reason),
                    Footer = new EmbedFooter
                    {
                        Text = "AssettoServer"
                    },
                    Timestamp = replay.AuditLog.Timestamp,
                    Title = "Report received"
                }
            },
            AllowedMentions = new AllowedMentions()
        };

        return webhook.SendAsync(msg, zip, json);
    }

    private static string ReportPath(Guid id, string extension) => Path.Join(ReportsDirectory, $"{id}{extension}");

    private void ReleaseReportFiles(Guid id)
    {
        lock (_reportFilesLock)
        {
            if (_reportsInUse[id] == 1)
                _reportsInUse.Remove(id);
            else
                _reportsInUse[id]--;
        }
    }

    private void DeleteExpiredReports(DateTime now)
    {
        try
        {
            var reportFiles = new DirectoryInfo(ReportsDirectory).EnumerateFiles("*",
                new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint });
            var reports = reportFiles.Where(file => file.Extension is ".zip" or ".json")
                .GroupBy(file => Path.GetFileNameWithoutExtension(file.Name));

            foreach (var report in reports)
            {
                if (!Guid.TryParseExact(report.Key, "D", out var id))
                    continue;

                lock (_reportFilesLock)
                {
                    if (_reportsInUse.ContainsKey(id) || report.Any(file =>
                            (now - File.GetLastWriteTimeUtc(file.FullName)).TotalDays < _configuration.ReportRetentionDays))
                        continue;

                    foreach (var file in report)
                    {
                        try
                        {
                            file.Delete();
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            Log.Warning(ex, "Could not delete old report file {Path}", file.FullName);
                        }
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warning(ex, "Could not scan report files in {Directory}", ReportsDirectory);
        }
    }
    
    public Replay? GetLastReplay(ACTcpClient client)
    {
        _reports.TryGetValue(client, out var report);
        return report;
    }

    public void SetLastReplay(ACTcpClient client, Replay replay) => _reports[client] = replay;
    
    public override Task StartAsync(CancellationToken cancellationToken)
    {
        // Can't do this in constructor because geo params won't be initialized yet
        var extraOptions = $"""
                            [REPLAY_CLIPS]
                            UPLOAD_URL = 'http://{_geoParamsManager.GeoParams.Ip}:{_serverConfiguration.Server.HttpPort}/report?key={Key}'
                            DURATION = {_configuration.ClipDurationSeconds}
                            """;
        _cspServerExtraOptions.ExtraOptions += extraOptions;
        
        return base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_configuration.ReportRetentionDays == 0)
            return;

        using var timer = new PeriodicTimer(TimeSpan.FromHours(1));
        do
        {
            DeleteExpiredReports(DateTime.UtcNow);
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
