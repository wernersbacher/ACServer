using ReplayPlugin;

namespace AssettoServer.Tests;

public class ReplayConfigurationTests
{
    [Test]
    public void TheDefaultSaveLengthIsThirtySecondsAndMayNotExceedTheBuffer()
    {
        var validator = new ReplayConfigurationValidator();

        Assert.That(new ReplayConfiguration().DefaultSaveSeconds, Is.EqualTo(30));
        Assert.That(validator.Validate(new ReplayConfiguration()).IsValid, Is.True);
        Assert.That(validator.Validate(new ReplayConfiguration { ReplayDurationSeconds = 60, DefaultSaveSeconds = 60 }).IsValid, Is.True);
        Assert.That(validator.Validate(new ReplayConfiguration { ReplayDurationSeconds = 60, DefaultSaveSeconds = 61 }).IsValid, Is.False);
        Assert.That(validator.Validate(new ReplayConfiguration { DefaultSaveSeconds = 0 }).IsValid, Is.False);
    }
}
