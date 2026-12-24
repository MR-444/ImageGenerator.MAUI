namespace ImageGenerator.MAUI.Presentation.Common;

/// <summary>
/// Whether a Shell navigation takes a pushed page off the Create section's stack. Pushing another
/// page on top of it, or switching to another flyout item and back, keeps it alive.
/// </summary>
public static class EditorCloseRule
{
    private const string CreateRootRoute = "MainPage";

    /// <param name="source">What Shell calls the navigation.</param>
    /// <param name="current">Location before it, e.g. <c>//create/MainPage/ideogram-editor</c>.</param>
    /// <param name="target">Location asked for, e.g. <c>..</c> or <c>//MainPage</c>.</param>
    /// <param name="editorRoute">Route the page was pushed with.</param>
    public static bool Closes(ShellNavigationSource source, string? current, string? target, string editorRoute)
    {
        var from = Segments(current);
        var to = Segments(target);
        return source switch
        {
            // A pop removes the top page only, which may be one opened from the editor.
            ShellNavigationSource.Pop => from.LastOrDefault() == editorRoute,
            // Shell also reports ".." this way when a single page is left above the root, and the
            // other sections have stacks of their own.
            ShellNavigationSource.PopToRoot => from.Contains(editorRoute),
            // A flyout switch back to Create names the whole stack; a bare //MainPage clears it.
            ShellNavigationSource.ShellItemChanged
                or ShellNavigationSource.ShellSectionChanged
                or ShellNavigationSource.ShellContentChanged => to.Contains(CreateRootRoute) && !to.Contains(editorRoute),
            _ => false
        };
    }

    private static string[] Segments(string? location) =>
        (location ?? string.Empty).Split('?')[0].Split('/', StringSplitOptions.RemoveEmptyEntries);
}
