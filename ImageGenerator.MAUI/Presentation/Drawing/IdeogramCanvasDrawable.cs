namespace ImageGenerator.MAUI.Presentation.Drawing;

/// <summary>One renderable box: the schema bbox plus what the drawable needs to label it.</summary>
public sealed record CanvasBox(int[] Bbox, string Label, bool IsText, bool IsSelected);

/// <summary>
/// Render-only spatial view of the structured prompt: it draws, and nothing else. Taps, drag-move
/// and corner-resize are handled by the structure editor's view model. Pulls boxes lazily through
/// <see cref="BoxesProvider"/> on every draw, so callers only need GraphicsView.Invalidate().
/// The page puts the paper and the optional picture underneath. Fixed colors instead of theme
/// resources: the paper is light in both app themes.
/// </summary>
public sealed class IdeogramCanvasDrawable : IDrawable
{
    public Func<IReadOnlyList<CanvasBox>>? BoxesProvider { get; set; }

    /// <summary>The box being drawn right now, if any.</summary>
    public Func<int[]?>? DraftProvider { get; set; }

    /// <summary>True while a picture lies underneath: a fainter grid, and labels on a light plate.</summary>
    public Func<bool>? HasPicture { get; set; }

    private static readonly Color GridLine = Color.FromArgb("#E0E0E0");
    private static readonly Color GridLineOnPicture = Color.FromArgb("#59E0E0E0");
    private static readonly Color LabelPlate = Color.FromArgb("#D9FFFFFF");
    private static readonly Color Frame = Color.FromArgb("#9E9E9E");
    private static readonly Color ObjStroke = Color.FromArgb("#1E88E5");
    private static readonly Color ObjFill = Color.FromArgb("#221E88E5");
    private static readonly Color TextStroke = Color.FromArgb("#43A047");
    private static readonly Color TextFill = Color.FromArgb("#2243A047");
    private static readonly Color SelectedStroke = Color.FromArgb("#E53935");
    private static readonly Color LabelColor = Color.FromArgb("#424242");

    private const int GridDivisions = 10;
    private const int MaxLabelLength = 24;
    // Visual size of the resize handles on the selected box. Smaller than the VM's
    // HandleTouchRadius on purpose — the touch target is forgiving, the visual is tidy.
    private const float HandleDrawSize = 8f;

    public void Draw(ICanvas canvas, RectF dirtyRect)
    {
        // The page shapes the GraphicsView to the target image's aspect ratio (via the
        // VM's Canvas*Request properties), so the full rect IS the 1000x1000 grid surface.
        var width = dirtyRect.Width;
        var height = dirtyRect.Height;
        if (width <= 0 || height <= 0) return;

        var onPicture = HasPicture?.Invoke() ?? false;

        canvas.StrokeColor = onPicture ? GridLineOnPicture : GridLine;
        canvas.StrokeSize = 1;
        for (var i = 1; i < GridDivisions; i++)
        {
            var x = width / GridDivisions * i;
            var y = height / GridDivisions * i;
            canvas.DrawLine(x, 0, x, height);
            canvas.DrawLine(0, y, width, y);
        }

        canvas.StrokeColor = Frame;
        canvas.StrokeSize = 2;
        canvas.DrawRectangle(0, 0, width, height);

        DrawBoxes(canvas, width, height, onPicture);

        if (DraftProvider?.Invoke() is { Length: 4 } draft)
        {
            canvas.StrokeColor = SelectedStroke;
            canvas.StrokeSize = 2;
            canvas.StrokeDashPattern = [4, 3];
            canvas.DrawRectangle(CanvasCoordinateMapper.BboxToRect(draft, width, height));
            canvas.StrokeDashPattern = null;
        }
    }

    private void DrawBoxes(ICanvas canvas, float width, float height, bool onPicture)
    {
        var boxes = BoxesProvider?.Invoke();
        if (boxes is null) return;

        canvas.FontSize = 11;
        foreach (var box in boxes)
        {
            if (box.Bbox.Length != 4) continue;
            var rect = CanvasCoordinateMapper.BboxToRect(box.Bbox, width, height);

            canvas.FillColor = box.IsText ? TextFill : ObjFill;
            canvas.FillRectangle(rect);

            canvas.StrokeColor = box.IsSelected ? SelectedStroke : box.IsText ? TextStroke : ObjStroke;
            canvas.StrokeSize = box.IsSelected ? 3 : 1.5f;
            canvas.DrawRectangle(rect);

            var label = box.Label.Length > MaxLabelLength ? box.Label[..MaxLabelLength] + "…" : box.Label;
            if (onPicture)
            {
                var textWidth = canvas.GetStringSize(label, Microsoft.Maui.Graphics.Font.Default, 11).Width;
                canvas.FillColor = LabelPlate;
                canvas.FillRectangle(rect.X + 2, rect.Y + 2, Math.Min(textWidth + 6, Math.Max(rect.Width - 4, 12)), 16);
            }
            canvas.FontColor = box.IsSelected ? SelectedStroke : LabelColor;
            canvas.DrawString(label, rect.X + 4, rect.Y + 2, Math.Max(rect.Width - 8, 10), 16,
                HorizontalAlignment.Left, VerticalAlignment.Top);
        }

        // Once more on top of everything, so a covered box shows where it is and can be resized.
        if (boxes.FirstOrDefault(b => b.IsSelected && b.Bbox.Length == 4) is not { } selected) return;
        var frame = CanvasCoordinateMapper.BboxToRect(selected.Bbox, width, height);
        canvas.StrokeColor = SelectedStroke;
        canvas.StrokeSize = 3;
        canvas.DrawRectangle(frame);
        DrawResizeHandles(canvas, frame);
    }

    /// <summary>Filled squares on the handles of the selected box — the resize affordance.</summary>
    private static void DrawResizeHandles(ICanvas canvas, RectF rect)
    {
        canvas.FillColor = SelectedStroke;
        const float half = HandleDrawSize / 2;
        foreach (var (_, at) in CanvasCoordinateMapper.HandlesOf(rect))
            canvas.FillRectangle(at.X - half, at.Y - half, HandleDrawSize, HandleDrawSize);
    }
}
