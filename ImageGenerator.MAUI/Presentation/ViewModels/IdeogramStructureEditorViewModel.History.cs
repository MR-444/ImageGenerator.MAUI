using System.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ImageGenerator.MAUI.Presentation.Common;

namespace ImageGenerator.MAUI.Presentation.ViewModels;

/// <summary>
/// Undo and redo of the caption: every field and element, but not the picture or the resolution,
/// which are not part of it.
/// </summary>
public partial class IdeogramStructureEditorViewModel
{
    private sealed record FieldsState(
        string HighLevelDescription, string Background, bool IncludeStyle, string Aesthetics, string Lighting,
        string Medium, bool IsPhoto, string ArtStyle, string PhotoStyle, string StylePaletteText,
        string StyleTags, string CanvasType);

    // The row object itself is part of the state, so an undone deletion brings back the same row.
    private sealed record ElementState(
        ElementItemViewModel Item, string Desc, string Text, bool HasBbox,
        int YMin, int XMin, int YMax, int XMax, string PaletteText, string Type, string TagsText);

    /// <summary>One snapshot. The selection is restored with it but is no change of its own.</summary>
    private sealed class EditorState(FieldsState fields, ElementState[] elements, ElementItemViewModel? selected)
        : IEquatable<EditorState>
    {
        public FieldsState Fields { get; } = fields;
        public ElementState[] Elements { get; } = elements;
        public ElementItemViewModel? Selected { get; } = selected;

        public bool Equals(EditorState? other) =>
            other is not null && Fields == other.Fields && Elements.AsSpan().SequenceEqual(other.Elements);

        public override bool Equals(object? obj) => Equals(obj as EditorState);
        public override int GetHashCode() => HashCode.Combine(Fields, Elements.Length);
    }

    private static readonly HashSet<string> FieldNames =
    [
        nameof(HighLevelDescription), nameof(Background), nameof(IncludeStyle), nameof(Aesthetics), nameof(Lighting),
        nameof(Medium), nameof(IsPhoto), nameof(ArtStyle), nameof(PhotoStyle), nameof(StylePaletteText),
        nameof(StyleTags), nameof(CanvasType)
    ];

    // Null while the constructor runs.
    private EditorHistory<EditorState>? _history;
    private bool _historyPaused;

    /// <summary>Test seam for the pause that separates two steps.</summary>
    internal Func<DateTime> HistoryClock { get; set; } = () => DateTime.UtcNow;

    private EditorState Capture() => new(
        new FieldsState(HighLevelDescription, Background, IncludeStyle, Aesthetics, Lighting,
            Medium, IsPhoto, ArtStyle, PhotoStyle, StylePaletteText, StyleTags, CanvasType),
        [.. Elements.Select(e => new ElementState(
            e, e.Desc, e.Text, e.HasBbox, e.YMin, e.XMin, e.YMax, e.XMax, e.PaletteText, e.Type, e.TagsText))],
        SelectedElement);

    private void StartHistory()
    {
        _history = new EditorHistory<EditorState>(Capture(), () => HistoryClock());
        NotifyHistoryChanged();
    }

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.PropertyName is { } name && FieldNames.Contains(name)) RecordChange(name);
    }

    private void RecordChange(object? key)
    {
        if (_history is null || _historyPaused) return;
        _history.Record(Capture(), key);
        NotifyHistoryChanged();
    }

    private void RememberSelection()
    {
        if (_history is not null && !_historyPaused) _history.Refresh(Capture());
    }

    /// <summary>Runs a change that touches several values as one undo step.</summary>
    private void AsOneStep(Action change, object? key = null)
    {
        _history?.BeginStep(key);
        try { change(); }
        finally
        {
            _history?.EndStep();
            NotifyHistoryChanged();
        }
    }

    private void NotifyHistoryChanged()
    {
        UndoCommand.NotifyCanExecuteChanged();
        RedoCommand.NotifyCanExecuteChanged();
    }

    private bool CanUndo() => _history?.CanUndo ?? false;
    private bool CanRedo() => _history?.CanRedo ?? false;

    [RelayCommand(CanExecute = nameof(CanUndo))]
    private void Undo() => Restore(_history?.Undo());

    [RelayCommand(CanExecute = nameof(CanRedo))]
    private void Redo() => Restore(_history?.Redo());

    private void Restore(EditorState? state)
    {
        if (state is null) return;

        _historyPaused = true;
        try
        {
            var f = state.Fields;
            HighLevelDescription = f.HighLevelDescription;
            Background = f.Background;
            IncludeStyle = f.IncludeStyle;
            Aesthetics = f.Aesthetics;
            Lighting = f.Lighting;
            Medium = f.Medium;
            IsPhoto = f.IsPhoto;
            ArtStyle = f.ArtStyle;
            PhotoStyle = f.PhotoStyle;
            StylePaletteText = f.StylePaletteText;
            StyleTags = f.StyleTags;
            CanvasType = f.CanvasType;

            foreach (var e in state.Elements)
            {
                (e.Item.Desc, e.Item.Text, e.Item.HasBbox) = (e.Desc, e.Text, e.HasBbox);
                (e.Item.YMin, e.Item.XMin, e.Item.YMax, e.Item.XMax) = (e.YMin, e.XMin, e.YMax, e.XMax);
                (e.Item.PaletteText, e.Item.Type, e.Item.TagsText) = (e.PaletteText, e.Type, e.TagsText);
            }

            ElementItemViewModel[] wanted = [.. state.Elements.Select(e => e.Item)];
            if (!Elements.SequenceEqual(wanted))
            {
                // Selected again below, so that the list control follows.
                SelectedElement = null;
                ArrangeElements(wanted);
            }
            SelectedElement = state.Selected is { } selected && Elements.Contains(selected) ? selected : null;
        }
        finally { _historyPaused = false; }

        NotifyHistoryChanged();
    }

    // Only the rows that differ change, so the list does not flicker.
    private void ArrangeElements(ElementItemViewModel[] wanted)
    {
        for (var i = Elements.Count - 1; i >= 0; i--)
            if (!wanted.Contains(Elements[i])) Elements.RemoveAt(i);

        for (var i = 0; i < wanted.Length; i++)
        {
            var at = Elements.IndexOf(wanted[i]);
            if (at == i) continue;
            if (at >= 0) Elements.RemoveAt(at);
            Elements.Insert(i, wanted[i]);
        }
    }
}
