using FluentAssertions;
using ImageGenerator.MAUI.Presentation.Common;
using Windows.System;

namespace ImageGenerator.MAUI.Tests.Presentation.Common;

public class EditorShortcutsTests
{
    [Theory]
    [InlineData(VirtualKey.Z, true, false)]
    [InlineData(VirtualKey.Z, true, true)]
    [InlineData(VirtualKey.Y, true, false)]
    [InlineData(VirtualKey.D, true, false)]
    [InlineData(VirtualKey.Delete, false, false)]
    [InlineData(VirtualKey.Left, false, false)]
    [InlineData(VirtualKey.Down, false, true)]
    public void TextFields_KeepEveryKey(VirtualKey key, bool ctrl, bool shift) =>
        EditorShortcuts.For(key, ctrl, shift, alt: false, EditorFocus.Text).Should().Be(EditorShortcut.None);

    [Theory]
    [InlineData(VirtualKey.Z, true, false, EditorFocus.Other, EditorShortcut.Undo)]
    [InlineData(VirtualKey.Z, true, true, EditorFocus.Canvas, EditorShortcut.Redo)]
    [InlineData(VirtualKey.Y, true, false, EditorFocus.ElementsList, EditorShortcut.Redo)]
    [InlineData(VirtualKey.D, true, false, EditorFocus.Canvas, EditorShortcut.Duplicate)]
    [InlineData(VirtualKey.Z, false, false, EditorFocus.Canvas, EditorShortcut.None)]
    [InlineData(VirtualKey.Delete, false, false, EditorFocus.Canvas, EditorShortcut.Delete)]
    [InlineData(VirtualKey.Delete, false, false, EditorFocus.ElementsList, EditorShortcut.Delete)]
    [InlineData(VirtualKey.Delete, false, false, EditorFocus.Other, EditorShortcut.None)]
    [InlineData(VirtualKey.Up, false, true, EditorFocus.Canvas, EditorShortcut.Nudge)]
    [InlineData(VirtualKey.Up, false, false, EditorFocus.ElementsList, EditorShortcut.None)]
    [InlineData(VirtualKey.Left, false, false, EditorFocus.Other, EditorShortcut.None)]
    public void Shortcuts_DependOnTheFocus(
        VirtualKey key, bool ctrl, bool shift, EditorFocus focus, EditorShortcut expected) =>
        EditorShortcuts.For(key, ctrl, shift, alt: false, focus).Should().Be(expected);

    [Fact]
    public void AltGr_IsNoShortcut() =>
        EditorShortcuts.For(VirtualKey.Z, ctrl: true, shift: false, alt: true, EditorFocus.Canvas)
            .Should().Be(EditorShortcut.None);

    [Theory]
    [InlineData(VirtualKey.Left, false, -1, 0)]
    [InlineData(VirtualKey.Right, true, 10, 0)]
    [InlineData(VirtualKey.Up, true, 0, -10)]
    [InlineData(VirtualKey.Down, false, 0, 1)]
    public void NudgeFor_MapsArrows(VirtualKey key, bool shift, int x, int y) =>
        EditorShortcuts.NudgeFor(key, shift).Should().Be((x, y));
}
