using AssettoServer.Shared.Weather;
using FluentValidation;

namespace ScheduledWeatherPlugin;

public class ScheduledWeatherConfigurationValidator : AbstractValidator<ScheduledWeatherConfiguration>
{
    // A transition longer than int.MaxValue milliseconds cannot be expressed
    private const int MaxTransitionSeconds = int.MaxValue / 1_000;

    public ScheduledWeatherConfigurationValidator()
    {
        RuleFor(cfg => cfg)
            .Must(cfg => cfg.Steps is { Count: > 0 } || cfg.Sessions is { Count: > 0 })
            .OverridePropertyName("Steps")
            .WithMessage("At least one weather step or session is required");

        RuleFor(cfg => cfg.Steps).NotNull();
        RuleForEach(cfg => cfg.Steps).SetValidator(new StepValidator());
        RuleFor(cfg => cfg.Steps)
            .Must(BeAscending!)
            .When(cfg => cfg.Steps != null)
            .WithMessage("Steps must be listed in ascending order of AfterMinutes");

        RuleFor(cfg => cfg.Sessions).NotNull();
        RuleForEach(cfg => cfg.Sessions).ChildRules(session =>
        {
            session.RuleFor(s => s.Session)
                .NotNull()
                .IsInEnum();
            session.RuleFor(s => s.StartWeather)
                .IsInEnum()
                .NotEqual(WeatherFxType.None)
                .WithMessage("WeatherFX Type \"None\" cannot be used as a weather");
            session.RuleFor(s => s.StartTransitionSeconds)
                .GreaterThanOrEqualTo(0)
                .LessThanOrEqualTo(MaxTransitionSeconds);
            session.RuleFor(s => s.Steps).NotNull();
            session.RuleForEach(s => s.Steps).SetValidator(new StepValidator());
            session.RuleFor(s => s.Steps)
                .Must(BeAscending!)
                .When(s => s.Steps != null)
                .WithMessage("Steps must be listed in ascending order of AfterMinutes");
        });
        RuleFor(cfg => cfg.Sessions)
            .Must(sessions => sessions.Where(s => s?.Session != null).GroupBy(s => s.Session).All(g => g.Count() == 1))
            .When(cfg => cfg.Sessions != null)
            .WithMessage("Each session type may only be listed once in Sessions");
    }

    private static bool BeAscending(List<ScheduledWeatherStep> steps) =>
        steps.Zip(steps.Skip(1)).All(p => p.First.AfterMinutes <= p.Second.AfterMinutes);

    private class StepValidator : AbstractValidator<ScheduledWeatherStep>
    {
        public StepValidator()
        {
            RuleFor(s => s.AfterMinutes)
                .GreaterThanOrEqualTo(0)
                .Must(double.IsFinite).WithMessage("AfterMinutes must be a finite number")
                // TimeSpan.FromMinutes throws beyond about 10 million days
                .LessThanOrEqualTo(TimeSpan.MaxValue.TotalMinutes / 2);
            RuleFor(s => s.Weather)
                .IsInEnum()
                .NotEqual(WeatherFxType.None)
                .WithMessage("WeatherFX Type \"None\" cannot be used as a weather");
            RuleFor(s => s.TransitionSeconds)
                .GreaterThanOrEqualTo(0)
                .LessThanOrEqualTo(MaxTransitionSeconds);
        }
    }
}
