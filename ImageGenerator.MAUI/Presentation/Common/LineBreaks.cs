namespace ImageGenerator.MAUI.Presentation.Common;

public static class LineBreaks
{
    /// <summary>
    /// Every line break as \n. WinUI's multi-line text box writes \r back into its binding, which would
    /// look like an edit nobody made.
    /// </summary>
    public static string Normalize(string? text) =>
        (text ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n');
}
