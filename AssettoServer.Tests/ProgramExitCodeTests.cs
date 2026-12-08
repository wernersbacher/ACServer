using System.CommandLine;

namespace AssettoServer.Tests;

public class ProgramExitCodeTests
{
    private static RootCommand Command(int actionExitCode)
    {
        var command = new RootCommand("test");
        command.Options.Add(new Option<string?>("--preset", "-p"));
        command.SetAction(_ => actionExitCode);
        return command;
    }

    [Test]
    public async Task NormalRunReturnsTheExitCodeOfTheRun()
    {
        Assert.That(await Program.InvokeAsync(Command(0), ["-p", "race"]), Is.EqualTo(0));
        Assert.That(await Program.InvokeAsync(Command(78), []), Is.EqualTo(78));
        Assert.That(await Program.InvokeAsync(Command(1), []), Is.EqualTo(1));
    }

    [Test]
    public async Task InvalidArgumentsExitWithTwo()
    {
        Assert.That(await Program.InvokeAsync(Command(0), ["--no-such-option"]), Is.EqualTo(2));
        Assert.That(await Program.InvokeAsync(Command(0), ["-p"]), Is.EqualTo(2));
    }

    [Test]
    public async Task HelpAndVersionAreNoErrors()
    {
        Assert.That(await Program.InvokeAsync(Command(5), ["--help"]), Is.EqualTo(0));
        Assert.That(await Program.InvokeAsync(Command(5), ["--version"]), Is.EqualTo(0));
    }
}
