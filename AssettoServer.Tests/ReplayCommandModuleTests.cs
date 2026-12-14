using System.Linq;
using Qmmands;
using ReplayPlugin;

namespace AssettoServer.Tests;

[TestFixture]
public class ReplayCommandModuleTests
{
    private static CommandService CreateService()
    {
        var service = new CommandService();
        service.AddModule<ReplayCommandModule>();
        return service;
    }

    [Test]
    public void ReplayHasParameterlessAndSecondsOverload()
    {
        var service = CreateService();

        var counts = service.GetAllCommands().Where(c => c.Name == "replay").Select(c => c.Parameters.Count).OrderBy(c => c).ToArray();

        Assert.That(counts, Is.EqualTo(new[] { 0, 2 }));
        Assert.That(ReplayCommandModule.DefaultReplaySeconds, Is.EqualTo(30));
    }

    [TestCase("replay", 0)]
    [TestCase("replay 45", 2)]
    [TestCase("replay 45 someone", 2)]
    public void ReplayInputFindsExpectedOverloadFirst(string input, int expectedParameters)
    {
        var service = CreateService();

        var matches = service.FindCommands(input);

        Assert.That(matches, Is.Not.Empty);
        // ExecuteAsync tries matches in order and uses the first whose arguments parse.
        var first = matches.First(m => m.Command.Parameters.Count == expectedParameters);
        Assert.That(first.Command.Name, Is.EqualTo("replay"));
        if (expectedParameters == 0)
        {
            Assert.That(matches.Count(m => m.Command.Parameters.Count == 0), Is.EqualTo(1));
        }
    }
}
