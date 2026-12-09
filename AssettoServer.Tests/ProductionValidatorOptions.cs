using FluentValidation;

namespace AssettoServer.Tests;

/// <summary>
/// Every test runs with the display name resolver the server installs at startup (Program.SetupFluentValidation),
/// so validation in tests cannot diverge from production again.
/// </summary>
[SetUpFixture]
public class ProductionValidatorOptions
{
    private Func<Type, System.Reflection.MemberInfo?, System.Linq.Expressions.LambdaExpression?, string?>? _previousResolver;

    [OneTimeSetUp]
    public void InstallProductionResolver()
    {
        _previousResolver = ValidatorOptions.Global.DisplayNameResolver;
        ValidatorOptions.Global.DisplayNameResolver = Program.ResolveDisplayName;
    }

    [OneTimeTearDown]
    public void RestoreResolver()
    {
        ValidatorOptions.Global.DisplayNameResolver = _previousResolver;
    }
}
