using System.Diagnostics.CodeAnalysis;

namespace ImageGenerator.MAUI.Shared.Constants;

/// <summary>
/// The rule for a server address the user types (ComfyUI, Ollama): an absolute http or https URL.
/// The Settings page checks the field with it and the ComfyUI services check the saved value with
/// it, so a value without an error in Settings is never refused as malformed by a job.
/// </summary>
public static class ServerUrl
{
    public static bool TryParse(string? url, [NotNullWhen(true)] out Uri? uri) =>
        // "localhost:8188" parses as an absolute URI with the scheme "localhost".
        Uri.TryCreate(url, UriKind.Absolute, out uri)
        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    /// <summary>What is wrong with the address, or null when it can be used. A blank one is fine:
    /// it means the default server.</summary>
    public static string? Validate(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || TryParse(url, out _)) return null;

        var typed = url.Trim();
        if (typed.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || typed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return "This is not a complete URL. It needs a host, for example http://127.0.0.1:8188.";
        }

        var completed = "http://" + typed;
        return !typed.Contains("://", StringComparison.Ordinal) && TryParse(completed, out _)
            ? $"The URL must start with http:// or https://, for example {completed}."
            : "The URL must start with http:// or https://.";
    }
}
