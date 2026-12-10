using AssettoServer.Server.Configuration;
using FluentValidation;
using JetBrains.Annotations;
using YamlDotNet.Serialization;

namespace ReportPlugin;

[UsedImplicitly(ImplicitUseKindFlags.Assign, ImplicitUseTargetFlags.WithMembers)]
public class ReportConfiguration : IValidateConfiguration<ReportConfigurationValidator>
{
    [YamlMember(Description = "Length of replay clips")]
    public int ClipDurationSeconds { get; set; } = 60;
    [YamlMember(Description = "Discord webhook URL to send reports to. Optional, reports will be logged to the server log if you leave this empty")]
    public string? WebhookUrl { get; set; }
    [YamlMember(Description = "Days to keep report clips and their audit logs. Zero keeps reports indefinitely.")]
    public int ReportRetentionDays { get; set; } = 30;
}

public class ReportConfigurationValidator : AbstractValidator<ReportConfiguration>
{
    public ReportConfigurationValidator()
    {
        RuleFor(cfg => cfg.ReportRetentionDays).GreaterThanOrEqualTo(0);
    }
}
