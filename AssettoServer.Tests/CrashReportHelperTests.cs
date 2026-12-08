using AssettoServer.Server.Configuration;
using YamlDotNet.Core;

namespace AssettoServer.Tests;

public class CrashReportHelperTests
{
    [Test]
    public void ConfigurationErrorsExitWithExConfig()
    {
        Assert.That(CrashReportHelper.ExitCodeFor(new ConfigurationException("bad")), Is.EqualTo(78));
        Assert.That(CrashReportHelper.ExitCodeFor(new YamlException("bad yaml")), Is.EqualTo(78));
        Assert.That(CrashReportHelper.ExitCodeFor(new InvalidOperationException("wrapped", new ConfigurationException("bad"))), Is.EqualTo(78));
        Assert.That(CrashReportHelper.ExitCodeFor(new AggregateException(new IOException(), new ConfigurationException("bad"))), Is.EqualTo(78));
    }

    [Test]
    public void OtherFatalErrorsExitWithOne()
    {
        Assert.That(CrashReportHelper.ExitCodeFor(new InvalidOperationException("boom")), Is.EqualTo(1));
        Assert.That(CrashReportHelper.ExitCodeFor(new AggregateException(new IOException())), Is.EqualTo(1));
    }
}
