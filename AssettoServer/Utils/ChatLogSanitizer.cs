using System;
using System.Collections.Generic;

namespace AssettoServer.Utils;

/// <summary>
/// Masks the arguments of chat commands that carry secrets, so they never end up in the log.
/// </summary>
public static class ChatLogSanitizer
{
    public const string Mask = "***";

    private static readonly HashSet<string> SensitiveCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "admin"
    };

    public static string Sanitize(string message)
    {
        var trimmed = message.TrimStart();
        if (!trimmed.StartsWith('/')) return message;

        var body = trimmed[1..].TrimStart();
        var separator = body.IndexOfAny([' ', '\t']);
        if (separator < 0) return message;

        var command = body[..separator];
        if (!SensitiveCommands.Contains(command)) return message;

        return $"/{command} {Mask}";
    }
}
