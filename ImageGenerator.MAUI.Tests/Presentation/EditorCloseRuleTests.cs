using FluentAssertions;
using ImageGenerator.MAUI.Presentation.Common;
using Microsoft.Maui.Controls;

namespace ImageGenerator.MAUI.Tests.Presentation;

/// <summary>The locations are the ones Shell reports on Windows for each navigation.</summary>
public class EditorCloseRuleTests
{
    private const string Editor = "//create/MainPage/ideogram-editor";

    [Theory]
    // Back from the editor: ".." is a PopToRoot when nothing else is on the stack.
    [InlineData(ShellNavigationSource.PopToRoot, Editor, "..", true)]
    [InlineData(ShellNavigationSource.Pop, Editor, "..", true)]
    // The editor opens the mutation page, and back again.
    [InlineData(ShellNavigationSource.Push, Editor, "mutation-engine", false)]
    [InlineData(ShellNavigationSource.Pop, Editor + "/mutation-engine", "..", false)]
    // Straight to the main page, from the editor, the page above it, or another section.
    [InlineData(ShellNavigationSource.PopToRoot, Editor, "//MainPage", true)]
    [InlineData(ShellNavigationSource.PopToRoot, Editor + "/mutation-engine", "//MainPage", true)]
    [InlineData(ShellNavigationSource.ShellItemChanged, "//gallery-root/gallery/detail", "//MainPage", true)]
    [InlineData(ShellNavigationSource.ShellItemChanged, "//gallery-root/gallery", "//MainPage?x=ideogram-editor", true)]
    // Flyout switches keep the editor on the Create section's stack.
    [InlineData(ShellNavigationSource.ShellItemChanged, Editor, "//gallery-root/gallery", false)]
    [InlineData(ShellNavigationSource.ShellItemChanged, "//gallery-root/gallery", Editor, false)]
    // Back from a gallery image pops the gallery's own stack.
    [InlineData(ShellNavigationSource.PopToRoot, "//gallery-root/gallery/detail", "..", false)]
    [InlineData(ShellNavigationSource.ShellItemChanged, null, null, false)]
    public void Closes_OnlyWhenTheEditorLeavesTheStack(
        ShellNavigationSource source, string? current, string? target, bool expected) =>
        EditorCloseRule.Closes(source, current, target, "ideogram-editor").Should().Be(expected);
}
