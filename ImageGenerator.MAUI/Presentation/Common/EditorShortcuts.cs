using Windows.System;

namespace ImageGenerator.MAUI.Presentation.Common;

/// <summary>What the keyboard focus is on, as far as the structure editor's shortcuts care.</summary>
public enum EditorFocus
{
    /// <summary>A text field. It owns every key, including its own undo.</summary>
    Text,
    Canvas,
    ElementsList,
    Other
}

public enum EditorShortcut { None, Undo, Redo, Duplicate, Delete, Nudge }

/// <summary>Which key does what in the structure editor.</summary>
public static class EditorShortcuts
{
    public const int NudgeStep = 1;
    public const int LargeNudgeStep = 10;

    public static EditorShortcut For(VirtualKey key, bool ctrl, bool shift, bool alt, EditorFocus focus)
    {
        // Ctrl+Alt is AltGr, which types characters.
        if (focus == EditorFocus.Text || alt) return EditorShortcut.None;

        if (ctrl)
            return key switch
            {
                VirtualKey.Z => shift ? EditorShortcut.Redo : EditorShortcut.Undo,
                VirtualKey.Y => EditorShortcut.Redo,
                VirtualKey.D => EditorShortcut.Duplicate,
                _ => EditorShortcut.None
            };

        return key switch
        {
            VirtualKey.Delete when focus is EditorFocus.Canvas or EditorFocus.ElementsList => EditorShortcut.Delete,
            // Elsewhere the arrows move a slider, a picker or the list's selection.
            VirtualKey.Left or VirtualKey.Right or VirtualKey.Up or VirtualKey.Down
                when focus == EditorFocus.Canvas => EditorShortcut.Nudge,
            _ => EditorShortcut.None
        };
    }

    /// <summary>The move in grid units for an arrow key.</summary>
    public static (int X, int Y) NudgeFor(VirtualKey key, bool shift)
    {
        var step = shift ? LargeNudgeStep : NudgeStep;
        return key switch
        {
            VirtualKey.Left => (-step, 0),
            VirtualKey.Right => (step, 0),
            VirtualKey.Up => (0, -step),
            VirtualKey.Down => (0, step),
            _ => (0, 0)
        };
    }
}
