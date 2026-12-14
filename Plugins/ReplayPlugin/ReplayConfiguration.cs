using AssettoServer.Server.Configuration;
using YamlDotNet.Serialization;

namespace ReplayPlugin;

public class ReplayConfiguration : IValidateConfiguration<ReplayConfigurationValidator>
{
    public int MinSegmentSizeKilobytes { get; set; } = 250;
    public int MaxSegmentSizeKilobytes { get; set; } = 10_000;
    public int SegmentTargetSeconds { get; set; } = 30;
    public int ReplayDurationSeconds { get; set; } = 60;
    [YamlMember(Description = "Length in seconds of the replay that /replay saves without an argument. At most ReplayDurationSeconds.")]
    public int DefaultSaveSeconds { get; set; } = 30;
    public int RefreshRateDivisor { get; set; } = 1;
    [YamlMember(Description = "Directory for saved replays. Relative paths are resolved from the server working directory. Set to replays to use a dedicated directory.")]
    public string OutputDirectory { get; set; } = ".";
    [YamlMember(Description = "Maximum number of saved replay archives to keep in OutputDirectory. Zero keeps all archives.")]
    public int MaxSavedReplays { get; set; }

    [YamlIgnore] public int MinSegmentSizeBytes => MinSegmentSizeKilobytes * 1000;
    [YamlIgnore] public int MaxSegmentSizeBytes => MaxSegmentSizeKilobytes * 1000;
    [YamlIgnore] public int SegmentTargetMilliseconds => SegmentTargetSeconds * 1000;
    [YamlIgnore] public int ReplayDurationMilliseconds => ReplayDurationSeconds * 1000;
}
