using AssettoServer.Shared.Weather;
using FluentValidation;

namespace ScheduledWeatherPlugin;

public class ScheduledWeatherConfigurationValidator : AbstractValidator<ScheduledWeatherConfiguration>
{
    // A transition longer than int.MaxValue milliseconds cannot be expressed
    private const int MaxTransitionSeconds = int.MaxValue / 1_000;

    public ScheduledWeatherConfigurationValidator()
    {
        RuleFor(cfg => cfg.Steps)
            .NotEmpty()
            .WithMessage("At least one weather step is required");
        RuleForEach(cfg => cfg.Steps).ChildRules(step =>
        {
            step.RuleFor(s => s.AfterMinutes)
                .GreaterThanOrEqualTo(0)
                .Must(double.IsFinite).WithMessage("AfterMinutes must be a finite number")
                // TimeSpan.FromMinutes throws beyond about 10 million days
                .LessThanOrEqualTo(TimeSpan.MaxValue.TotalMinutes / 2);
            step.RuleFor(s => s.Weather)
                .IsInEnum()
                .NotEqual(WeatherFxType.None)
                .WithMessage("WeatherFX Type \"None\" cannot be used as a weather");
            step.RuleFor(s => s.TransitionSeconds)
                .GreaterThanOrEqualTo(0)
                .LessThanOrEqualTo(MaxTransitionSeconds);
        });
        RuleFor(cfg => cfg.Steps)
            .Must(steps => steps.Zip(steps.Skip(1)).All(p => p.First.AfterMinutes <= p.Second.AfterMinutes))
            .WithMessage("Steps must be listed in ascending order of AfterMinutes");
    }
}
