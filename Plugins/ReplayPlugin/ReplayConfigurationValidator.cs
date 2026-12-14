using FluentValidation;

namespace ReplayPlugin;

public class ReplayConfigurationValidator : AbstractValidator<ReplayConfiguration>
{
    public ReplayConfigurationValidator()
    {
        RuleFor(cfg => cfg.MinSegmentSizeKilobytes).GreaterThanOrEqualTo(100);
        RuleFor(cfg => cfg.MaxSegmentSizeKilobytes).GreaterThanOrEqualTo(cfg => cfg.MinSegmentSizeKilobytes);
        RuleFor(cfg => cfg.SegmentTargetSeconds).GreaterThanOrEqualTo(10);
        RuleFor(cfg => cfg.ReplayDurationSeconds).GreaterThan(30);
        RuleFor(cfg => cfg.DefaultSaveSeconds).GreaterThan(0).LessThanOrEqualTo(cfg => cfg.ReplayDurationSeconds);
        RuleFor(cfg => cfg.RefreshRateDivisor).GreaterThanOrEqualTo(1);
        RuleFor(cfg => cfg.OutputDirectory).NotEmpty();
        RuleFor(cfg => cfg.MaxSavedReplays).GreaterThanOrEqualTo(0);
    }
}
