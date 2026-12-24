using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ImageGenerator.MAUI.Core.Domain.Ideogram;
using ImageGenerator.MAUI.Presentation.Drawing;
// MAUI's implicit usings bring in Microsoft.Maui.Controls.Element — disambiguate.
using Element = ImageGenerator.MAUI.Core.Domain.Ideogram.Element;

namespace ImageGenerator.MAUI.Presentation.ViewModels;

/// <summary>
/// Boxes on the canvas: drawing, moving, resizing, stacking. The page maps the GraphicsView's
/// interaction events and the keyboard onto these methods; all state and math live here so the
/// gestures are unit-testable without MAUI.
/// </summary>
public partial class IdeogramStructureEditorViewModel
{
    /// <summary>Snapshot for the drawable; pulled on every draw via the BoxesProvider hook.</summary>
    public IReadOnlyList<CanvasBox> BuildCanvasBoxes() =>
    (CanvasBox[])[
        .. Elements
            .Where(e => e.HasBbox)
            .Select(e => new CanvasBox(BboxOf(e), e.Summary, e.IsText, ReferenceEquals(e, SelectedElement)))
    ];

    /// <summary>The box being drawn, or null while it is too small to become one.</summary>
    public int[]? DraftBox { get; private set; }

    /// <summary>What a box drawn on the canvas becomes.</summary>
    public IReadOnlyList<string> NewBoxTypes => IsMoss ? ["Object", "Character", "Text"] : (string[])["Object", "Text"];

    [ObservableProperty]
    private string _newBoxType = "Object";

    /// <summary>Pointer-to-handle hit radius in pixels (pixel space so the AR can't stretch it).</summary>
    private const float HandleTouchRadius = 14f;

    /// <summary>A press that moves less than this is a click.</summary>
    private const float DragThreshold = 4f;

    /// <summary>A drawn box needs at least this many pixels per side; anything less is a stray click.</summary>
    public const float MinDrawnPixels = 10f;

    /// <summary>Smallest box edge a gesture can produce, in grid units.</summary>
    public const int MinBoxSize = 20;

    private enum CanvasGesture { None, Press, Move, Resize, Draw }

    private CanvasGesture _gesture = CanvasGesture.None;
    private ElementItemViewModel? _gestureTarget;
    // Selected on release when the press turns out to be a click on an already selected box.
    private ElementItemViewModel? _nextBelow;
    private BoxHandle _resizeHandle;
    private (float X, float Y) _pressedAt;
    // Pointer grid position minus the box's min corner at press time, so the box follows the grab
    // point instead of jumping its origin onto the pointer.
    private int _grabOffsetX;
    private int _grabOffsetY;

    private static int[] BboxOf(ElementItemViewModel e) => [e.YMin, e.XMin, e.YMax, e.XMax];

    /// <summary>
    /// Press. A handle of the SELECTED box wins first, so handles stay grabbable over another box.
    /// Then the selected box itself, even when others cover it: a drag moves it and a click goes on to
    /// the box below. Otherwise the topmost box is selected. Empty canvas keeps the selection and
    /// starts drawing.
    /// </summary>
    /// <param name="drawOver">Draw even where boxes are.</param>
    public void CanvasPointerPressed(
        float pixelX, float pixelY, float canvasWidth, float canvasHeight, bool drawOver = false)
    {
        CanvasPointerCancelled();
        _pressedAt = (pixelX, pixelY);

        if (!drawOver && SelectedElement is { HasBbox: true } selected
            && CanvasCoordinateMapper.HitHandle(
                BboxOf(selected), pixelX, pixelY, canvasWidth, canvasHeight, HandleTouchRadius) is { } handle)
        {
            _gesture = CanvasGesture.Resize;
            _gestureTarget = selected;
            _resizeHandle = handle;
            _history?.BeginStep();
            return;
        }

        var gridX = CanvasCoordinateMapper.PixelsToGrid(pixelX, canvasWidth);
        var gridY = CanvasCoordinateMapper.PixelsToGrid(pixelY, canvasHeight);

        // Topmost first: later elements are drawn over earlier ones.
        ElementItemViewModel[] hits = drawOver
            ? []
            : [.. Elements.Reverse().Where(e => e.HasBbox && CanvasCoordinateMapper.BboxContains(BboxOf(e), gridX, gridY))];
        if (hits.Length == 0)
        {
            _gesture = CanvasGesture.Draw;
            return;
        }

        var at = Array.IndexOf(hits, SelectedElement);
        if (at < 0) SelectedElement = hits[0];
        else if (hits.Length > 1) _nextBelow = hits[(at + 1) % hits.Length];

        _gesture = CanvasGesture.Press;
        _gestureTarget = SelectedElement;
        _grabOffsetX = gridX - _gestureTarget!.XMin;
        _grabOffsetY = gridY - _gestureTarget.YMin;
    }

    /// <summary>
    /// Drag: draws, moves or resizes. A no-op without an active press — some platforms surface drag
    /// events without one, and stale drags after release must die.
    /// </summary>
    public void CanvasPointerDragged(float pixelX, float pixelY, float canvasWidth, float canvasHeight)
    {
        if (_gesture == CanvasGesture.None) return;

        var gridX = CanvasCoordinateMapper.PixelsToGrid(pixelX, canvasWidth);
        var gridY = CanvasCoordinateMapper.PixelsToGrid(pixelY, canvasHeight);

        if (_gesture == CanvasGesture.Draw)
        {
            DraftBox = DraftFrom(gridX, gridY, canvasWidth, canvasHeight);
            CanvasInvalidated?.Invoke();
            return;
        }

        if (_gestureTarget is not { } target) return;

        if (_gesture == CanvasGesture.Press)
        {
            if (Math.Abs(pixelX - _pressedAt.X) < DragThreshold && Math.Abs(pixelY - _pressedAt.Y) < DragThreshold)
                return;
            _gesture = CanvasGesture.Move;
            _history?.BeginStep();
        }

        if (_gesture == CanvasGesture.Move)
        {
            MoveTo(target, gridX - _grabOffsetX, gridY - _grabOffsetY);
            return;
        }

        // Resize: the dragged edges follow the pointer, the others stay. Clamps enforce the grid
        // bounds and a minimum edge so edges can't cross over. The Min/Max guards keep the clamp
        // ranges valid for hand-authored boxes that are already smaller than MinBoxSize or pinned
        // at a grid edge.
        if (_resizeHandle.HasFlag(BoxHandle.Top))
            target.YMin = Math.Clamp(gridY, 0, Math.Max(0, target.YMax - MinBoxSize));
        if (_resizeHandle.HasFlag(BoxHandle.Bottom))
            target.YMax = Math.Clamp(gridY, Math.Min(V4JsonPrompt.CanvasSize, target.YMin + MinBoxSize), V4JsonPrompt.CanvasSize);
        if (_resizeHandle.HasFlag(BoxHandle.Left))
            target.XMin = Math.Clamp(gridX, 0, Math.Max(0, target.XMax - MinBoxSize));
        if (_resizeHandle.HasFlag(BoxHandle.Right))
            target.XMax = Math.Clamp(gridX, Math.Min(V4JsonPrompt.CanvasSize, target.XMin + MinBoxSize), V4JsonPrompt.CanvasSize);
    }

    /// <summary>Release: finishes the gesture. A drawn box becomes an element, a click picks the box below.</summary>
    public void CanvasPointerReleased()
    {
        var (gesture, draft, below) = (_gesture, DraftBox, _nextBelow);
        CanvasPointerCancelled();

        if (gesture == CanvasGesture.Draw && draft is not null)
            AddElement(NewBoxType switch
            {
                "Text" => Element.TextType,
                "Character" => ElementItemViewModel.CharacterType,
                _ => Element.ObjType
            }, draft);
        else if (gesture == CanvasGesture.Press && below is not null)
            SelectedElement = below;
    }

    /// <summary>Ends the gesture without a click or a new box. A move or resize stays where it got to.</summary>
    public void CanvasPointerCancelled()
    {
        if (_gesture is CanvasGesture.Move or CanvasGesture.Resize)
        {
            _history?.EndStep();
            NotifyHistoryChanged();
        }

        _gesture = CanvasGesture.None;
        _gestureTarget = null;
        _nextBelow = null;
        if (DraftBox is null) return;
        DraftBox = null;
        CanvasInvalidated?.Invoke();
    }

    /// <summary>True between press and release; the keyboard must not change the element meanwhile.</summary>
    public bool IsCanvasGestureActive => _gesture != CanvasGesture.None;

    private int[]? DraftFrom(int gridX, int gridY, float canvasWidth, float canvasHeight)
    {
        var startX = CanvasCoordinateMapper.PixelsToGrid(_pressedAt.X, canvasWidth);
        var startY = CanvasCoordinateMapper.PixelsToGrid(_pressedAt.Y, canvasHeight);
        int[] box = [Math.Min(startY, gridY), Math.Min(startX, gridX), Math.Max(startY, gridY), Math.Max(startX, gridX)];
        var rect = CanvasCoordinateMapper.BboxToRect(box, canvasWidth, canvasHeight);
        return rect.Width >= MinDrawnPixels && rect.Height >= MinDrawnPixels
               && box[2] - box[0] >= MinBoxSize && box[3] - box[1] >= MinBoxSize
            ? box
            : null;
    }

    // Keeps the size and stops at the edge of the grid. The size is negative for a box whose sliders
    // were pulled past each other.
    private static void MoveTo(ElementItemViewModel target, int xMin, int yMin)
    {
        var (width, height) = (target.XMax - target.XMin, target.YMax - target.YMin);
        xMin = Math.Clamp(xMin, Math.Max(0, -width), V4JsonPrompt.CanvasSize - Math.Max(0, width));
        yMin = Math.Clamp(yMin, Math.Max(0, -height), V4JsonPrompt.CanvasSize - Math.Max(0, height));
        // Order matters: when moving right/down, write the max first so min/max never
        // momentarily invert for the live canvas + sliders.
        if (xMin >= target.XMin) { target.XMax = xMin + width; target.XMin = xMin; }
        else { target.XMin = xMin; target.XMax = xMin + width; }
        if (yMin >= target.YMin) { target.YMax = yMin + height; target.YMin = yMin; }
        else { target.YMin = yMin; target.YMax = yMin + height; }
    }

    /// <summary>Moves the selected box by grid units. Quick repeats are one undo step.</summary>
    public void NudgeSelected(int x, int y)
    {
        if (SelectedElement is not { HasBbox: true } item) return;
        AsOneStep(() => MoveTo(item, item.XMin + x, item.YMin + y), key: ("nudge", item));
    }

    // --- Elements list ---------------------------------------------------------------------

    [RelayCommand]
    private void AddObjElement() => AddElement(Element.ObjType, DefaultBox());

    [RelayCommand]
    private void AddTextElement() => AddElement(Element.TextType, DefaultBox());

    // Staggered so consecutive adds don't stack invisibly on top of each other.
    private int[] DefaultBox()
    {
        var offset = Math.Min(Elements.Count * 40, 200);
        return [250 + offset, 250 + offset, 750 + offset, 750 + offset];
    }

    private void AddElement(string type, int[] bbox) =>
        InsertAndSelect(Elements.Count, new ElementItemViewModel(type)
        {
            HasBbox = true,
            YMin = bbox[0],
            XMin = bbox[1],
            YMax = bbox[2],
            XMax = bbox[3]
        });

    private void InsertAndSelect(int index, ElementItemViewModel item)
    {
        Elements.Insert(index, item);
        SelectedElement = item;
    }

    private void NotifyElementCommands()
    {
        DuplicateSelectedElementCommand.NotifyCanExecuteChanged();
        BringForwardCommand.NotifyCanExecuteChanged();
        SendBackwardCommand.NotifyCanExecuteChanged();
    }

    private bool HasSelection() => SelectedElement is not null;
    private bool CanBringForward() => SelectedElement is { } e && Elements.IndexOf(e) < Elements.Count - 1;
    private bool CanSendBackward() => SelectedElement is { } e && Elements.IndexOf(e) > 0;

    /// <summary>Copies the selected element directly above itself, a little aside so both are visible.</summary>
    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void DuplicateSelectedElement()
    {
        if (SelectedElement is not { } source) return;

        const int aside = 30;
        var copy = new ElementItemViewModel(source.Type)
        {
            Desc = source.Desc,
            Text = source.Text,
            TagsText = source.TagsText,
            PaletteText = source.PaletteText,
            HasBbox = source.HasBbox,
            YMin = source.YMin,
            XMin = source.XMin,
            YMax = source.YMax,
            XMax = source.XMax
        };
        // Away from an edge it touches, or the copy would lie exactly on the original.
        MoveTo(copy,
            copy.XMin + (copy.XMax + aside <= V4JsonPrompt.CanvasSize ? aside : -aside),
            copy.YMin + (copy.YMax + aside <= V4JsonPrompt.CanvasSize ? aside : -aside));
        InsertAndSelect(Elements.IndexOf(source) + 1, copy);
    }

    /// <summary>One step towards the front. The list order is the drawing order, the last one on top.</summary>
    [RelayCommand(CanExecute = nameof(CanBringForward))]
    private void BringForward() => MoveSelectedInList(1);

    [RelayCommand(CanExecute = nameof(CanSendBackward))]
    private void SendBackward() => MoveSelectedInList(-1);

    private void MoveSelectedInList(int by)
    {
        if (SelectedElement is not { } item) return;
        var from = Elements.IndexOf(item);
        var to = from + by;
        if (from < 0 || to < 0 || to >= Elements.Count) return;
        AsOneStep(() =>
        {
            // Out and in again, not Move: the list control drops its selection after a Move, too late
            // to be corrected here.
            Elements.RemoveAt(from);
            Elements.Insert(to, item);
            SelectedElement = null;
            SelectedElement = item;
        });
    }

    [RelayCommand]
    private void DeleteSelectedElement()
    {
        if (SelectedElement is null) return;
        var index = Elements.IndexOf(SelectedElement);
        Elements.Remove(SelectedElement);
        SelectedElement = Elements.Count > 0 ? Elements[Math.Min(index, Elements.Count - 1)] : null;
    }
}
