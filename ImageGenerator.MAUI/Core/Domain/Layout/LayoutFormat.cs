using ImageGenerator.MAUI.Core.Domain.Ideogram;

namespace ImageGenerator.MAUI.Core.Domain.Layout;

/// <summary>The structured prompt formats the structure editor can write.</summary>
public enum LayoutFormat { Ideogram, Moss }

public static class LayoutFormats
{
    public static string NameOf(LayoutFormat format) => format == LayoutFormat.Moss ? "MOSS" : "Ideogram";

    /// <summary>The format of a prompt, or null for plain text and JSON of another kind.</summary>
    public static LayoutFormat? Detect(string? prompt)
    {
        if (string.IsNullOrWhiteSpace(prompt) || !prompt.TrimStart().StartsWith('{')) return null;
        if (V4JsonPromptSerializer.IsGenerationCaption(prompt)) return LayoutFormat.Ideogram;
        return MossLayoutSerializer.IsLayout(prompt) ? LayoutFormat.Moss : null;
    }

    /// <summary>Why this prompt must not go to a model that reads <paramref name="modelFormat"/>, or null.</summary>
    public static string? Mismatch(string? prompt, LayoutFormat modelFormat) =>
        Detect(prompt) is { } found && found != modelFormat
            ? $"The prompt box holds {NameOf(found)} JSON, but the selected model reads {NameOf(modelFormat)} JSON. "
              + "Open \"Edit structure…\" to convert it."
            : null;
}
