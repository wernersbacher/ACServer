using System.CommandLine;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using AssettoServer.Server.Configuration;
using AssettoServer.Server.Configuration.Extra;
using AssettoServer.Server.Plugin;
using Serilog;

namespace AssettoServer.CliCommands;

public static class GenerateConfigCommand
{
    public static Command CreateCommand()
    {
        var pathOption = new Option<string?>("--path") { Description = "Output directory for the generated reference configuration and schemas (default: cfg)" };

        var command = new Command("generate-config", "Generate reference configuration and schemas for all installed plugins");
        command.Options.Add(pathOption);

        command.SetAction((parseResult, _) =>
        {
            Generate(parseResult.GetValue(pathOption) ?? "cfg");
            return Task.FromResult(0);
        });

        return command;
    }

    private static void Generate(string path)
    {
        var referencePath = Path.Join(path, "reference");
        var schemaPath = Path.Join(path, "schemas");

        Logging.CreateCliLogger();

        var loader = new ACPluginLoader(false);
        loader.LoadPlugins(loader.AvailablePlugins.Select(p => p.Key).ToList());
        foreach (var plugin in loader.LoadedPlugins)
        {
            if (!plugin.HasConfiguration) continue;

            var pluginSchemaPath = ConfigurationSchemaGenerator.WritePluginConfigurationSchema(plugin, schemaPath);
            ReferenceConfigurationHelper.WriteReferenceConfiguration(plugin.ReferenceConfigurationFileName, pluginSchemaPath, plugin.ReferenceConfiguration, plugin.Name, referencePath);
        }

        var extraCfgSchemaPath = ConfigurationSchemaGenerator.WriteExtraCfgSchema(schemaPath);
        ReferenceConfigurationHelper.WriteReferenceConfiguration("extra_cfg.reference.yml", extraCfgSchemaPath,
            ACExtraConfiguration.ReferenceConfiguration, $"AssettoServer {ThisAssembly.AssemblyInformationalVersion}", referencePath);

        Log.Information("Reference configuration generated in {Path}", path);
    }
}
