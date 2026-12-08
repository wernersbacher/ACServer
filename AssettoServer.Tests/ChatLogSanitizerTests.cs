using AssettoServer.Utils;

namespace AssettoServer.Tests;

public class ChatLogSanitizerTests
{
    [TestCase("/admin SchuettelbrotUndSpeck", "/admin ***")]
    [TestCase("/ADMIN secret", "/ADMIN ***")]
    [TestCase("/admin   two words", "/admin ***")]
    [TestCase("  /admin secret", "/admin ***")]
    [TestCase("/ admin secret", "/admin ***")]
    [TestCase("/admin\tsecret", "/admin ***")]
    public void MasksAdminPassword(string message, string expected)
    {
        Assert.That(ChatLogSanitizer.Sanitize(message), Is.EqualTo(expected));
    }

    [TestCase("hello world")]
    [TestCase("/ballast")]
    [TestCase("/admin")]
    [TestCase("/ping now")]
    [TestCase("/administrator foo")]
    [TestCase("admin secret")]
    public void LeavesOtherMessagesUnchanged(string message)
    {
        Assert.That(ChatLogSanitizer.Sanitize(message), Is.EqualTo(message));
    }
}
