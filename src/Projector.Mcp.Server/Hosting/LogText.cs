namespace Projector.Mcp.Server.Hosting;

/// <summary>Text from a request (client id, redirect URI, tool or argument name) before it goes into a log line.</summary>
internal static class LogText
{
    internal const int MaxLength = 1000;

    /// <summary>One line without control characters, at most <see cref="MaxLength"/> characters: a caller can't fake a second log line.</summary>
    internal static string Clean(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var text = value.Length > MaxLength ? value[..MaxLength] : value;
        text = text.Replace("\r", " ").Replace("\n", " ");
        return string.Concat(text.Select(c => char.IsControl(c) || c is '\u2028' or '\u2029' ? ' ' : c));
    }
}
