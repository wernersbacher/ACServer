using System;
using System.CommandLine;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using AssettoServer.Server.Ai.Splines;
using AssettoServer.Server.Configuration;
using AssettoServer.Server.Configuration.Extra;
using Serilog;
using Serilog.Events;

namespace AssettoServer.CliCommands;

/// <summary>
/// Converts the AI spline of a track into the cache file the server maps at start, without starting the server, so a
/// manager can do it ahead of the start. Prints <c>AI_CACHE &lt;absolute path&gt;</c> on stdout, logs go to stderr.
/// </summary>
public static class GenerateAiCacheCommand
{
    public const string OutputPrefix = "AI_CACHE ";
    internal const int ErrorExitCode = 1;

    public static Command CreateCommand()
    {
        var trackOption = new Option<string>("--track") { Description = "Track folder name under content/tracks (no csp/ prefix)", Required = true };
        var layoutOption = new Option<string?>("--layout") { Description = "Track layout (track config); its ai folder is used if it exists" };
        var laneWidthOption = new Option<float>("--lane-width")
        {
            Description = "Lane width for adjacent lane detection (AiParams.LaneWidthMeters)",
            DefaultValueFactory = _ => new AiParams().LaneWidthMeters,
            // Invariant like extra_cfg.yml: "2.5" must not depend on the culture of the caller
            CustomParser = result =>
            {
                var token = result.Tokens.Count == 1 ? result.Tokens[0].Value : "";
                if (float.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && float.IsFinite(value) && value > 0)
                {
                    return value;
                }

                result.AddError($"Invalid lane width '{token}', expected a positive number like 3.5");
                return 0;
            },
        };
        var twoWayTrafficOption = new Option<bool>("--two-way-traffic") { Description = "Two way traffic (AiParams.TwoWayTraffic)" };
        var contentPathOption = new Option<string?>("--content-path") { Description = "Content directory (default: content, or content~tmp if only that exists)" };

        var command = new Command("generate-ai-cache", $"Generate the AI spline cache of a track in {AiSplineLocator.CacheDirectoryEnvironmentVariable} (default: the cache directory) and exit");
        command.Options.Add(trackOption);
        command.Options.Add(layoutOption);
        command.Options.Add(laneWidthOption);
        command.Options.Add(twoWayTrafficOption);
        command.Options.Add(contentPathOption);

        command.SetAction((parseResult, _) =>
        {
            Log.Logger = new LoggerConfiguration()
                .MinimumLevel.Information()
                .WriteTo.Console(standardErrorFromLevel: LogEventLevel.Verbose)
                .CreateLogger();

            var exitCode = Run(
                parseResult.GetValue(trackOption)!,
                parseResult.GetValue(layoutOption),
                parseResult.GetValue(laneWidthOption),
                parseResult.GetValue(twoWayTrafficOption),
                parseResult.GetValue(contentPathOption),
                Console.Out);
            Log.CloseAndFlush();
            return Task.FromResult(exitCode);
        });

        return command;
    }

    internal static int Run(string track, string? layout, float laneWidth, bool twoWayTraffic, string? contentPath, TextWriter output)
    {
        try
        {
            // A given content path is relative to the caller's directory, the defaults (content, cache) to STATE_DIRECTORY like for the server
            if (!string.IsNullOrEmpty(contentPath))
            {
                contentPath = Path.GetFullPath(contentPath);
            }

            ConfigurationLocations.ApplyStateDirectory();

            var aiFolder = AiSplineLocator.ResolveAiFolder(AiSplineLocator.ResolveContentPath(contentPath), track, layout);
            var parameters = AiSplineParameters.ForTrack(track, laneWidth, twoWayTraffic);
            var cachePath = AiSplineLocator.EnsureCache(aiFolder, parameters, new FastLaneParser(), new AiSplineWriter(), AiSplineLocator.CacheDirectory);

            output.WriteLine($"{OutputPrefix}{Path.GetFullPath(cachePath)}");
            output.Flush();
            return 0;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Could not generate the AI spline cache of track {Track}, layout {Layout}", track, layout);
            return ErrorExitCode;
        }
    }
}
