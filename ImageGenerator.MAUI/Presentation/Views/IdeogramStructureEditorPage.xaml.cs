using ImageGenerator.MAUI.Presentation.Common;
using ImageGenerator.MAUI.Presentation.Drawing;
using ImageGenerator.MAUI.Presentation.ViewModels;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml.Input;
using Windows.System;
using BringIntoViewRequestedEventArgs = Microsoft.UI.Xaml.BringIntoViewRequestedEventArgs;
using DependencyObject = Microsoft.UI.Xaml.DependencyObject;
using FocusState = Microsoft.UI.Xaml.FocusState;
using UIElement = Microsoft.UI.Xaml.UIElement;
using VisualTreeHelper = Microsoft.UI.Xaml.Media.VisualTreeHelper;

namespace ImageGenerator.MAUI.Presentation.Views;

[QueryProperty(nameof(IncomingJson), "json")]
[QueryProperty(nameof(IncomingResolution), "resolution")]
public partial class IdeogramStructureEditorPage
{
    private readonly IdeogramStructureEditorViewModel _viewModel;
    private readonly ILogger<IdeogramStructureEditorPage> _logger;
    private string? _pendingJson;
    private string? _pendingResolution;
    private bool _loaded;
    // The shell this page listens to while it is on the navigation stack.
    private Shell? _guardedShell;
    private Microsoft.UI.Windowing.AppWindow? _guardedWindow;
    // While the question is open, another click on X must not ask a second time.
    private bool _isAskingToLeave;
    // Null until the first layout, so the first size always applies a layout.
    private WorkspaceLayoutMode? _workspaceLayoutMode;

    private enum WorkspaceLayoutMode { Wide, Medium, Narrow }

    public IdeogramStructureEditorPage(IdeogramStructureEditorViewModel viewModel, ILogger<IdeogramStructureEditorPage> logger)
    {
        _canvasPressedHandler = OnCanvasPressed;
        InitializeComponent();
        _viewModel = viewModel;
        _logger = logger;
        BindingContext = viewModel;
        viewModel.Confirm = (title, message, accept, cancel) =>
            // On the shell, not this page: the question may come up while another page is in front.
            Shell.Current.DisplayAlertAsync(title, message, accept, cancel);

        // The drawable pulls boxes lazily on every draw, so the VM only has to say
        // "something changed" and the page maps that to an Invalidate().
        StructureCanvas.Drawable = new IdeogramCanvasDrawable
        {
            BoxesProvider = viewModel.BuildCanvasBoxes,
            DraftProvider = () => viewModel.DraftBox,
            HasPicture = () => viewModel.HasPicture
        };
        StructureCanvas.HandlerChanged += OnCanvasHandlerChanged;
        HandlerChanged += OnPageHandlerChanged;
        viewModel.CanvasInvalidated += () => StructureCanvas.Invalidate();
    }

    /// <summary>
    /// Receives the current prompt box content from the Shell route
    /// (`ideogram-editor?json=…`). Stored until OnAppearing — Shell applies query
    /// attributes before the page shows, and LoadFromJson touches bindable state.
    /// Named IncomingJson (not Json) to dodge XAML-compile name collisions, same
    /// reasoning as GalleryItemDetailPage.NavPath.
    /// </summary>
    public string? IncomingJson
    {
        set => _pendingJson = string.IsNullOrEmpty(value) ? null : Uri.UnescapeDataString(value);
    }

    /// <summary>The generator's current resolution — seeds the canvas-card picker / canvas shape.</summary>
    public string? IncomingResolution
    {
        set => _pendingResolution = string.IsNullOrEmpty(value) ? null : Uri.UnescapeDataString(value);
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        StartLeaveGuard();
        // Fill the Ollama model picker without a manual Refresh (idempotent, once per session).
        // Ahead of the _loaded gate: the picker is worth filling on every appearance.
        if (_viewModel.Generator is { } generator) _ = generator.Settings.EnsureOllamaModelsLoadedAsync();

        // The page is transient, but OnAppearing can refire within one lifetime (window
        // re-activation); reloading would duplicate every element row.
        if (_loaded) return;
        _loaded = true;

        try
        {
            _viewModel.SetIncomingResolution(_pendingResolution);
            if (!await _viewModel.LoadAsync(_pendingJson))
            {
                await Shell.Current.GoToAsync("..");
                return;
            }
            _viewModel.TakePendingPicture(_pendingJson);
            UpdateWorkspaceLayout();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "IdeogramStructureEditorPage.{Op}", "OnAppearing");
        }
        StructureCanvas.Invalidate();
    }

    // The guard outlives OnDisappearing on purpose: with the gallery or the mutation page in front,
    // a jump to the main page still closes this editor. It ends when the page leaves the stack.
    private void StartLeaveGuard()
    {
        if (_guardedShell is not null) return;
        _guardedShell = Shell.Current;
        _guardedShell.Navigating += OnShellNavigating;
        _guardedShell.Navigated += OnShellNavigated;
        _guardedWindow = (_guardedShell.Window?.Handler?.PlatformView as Microsoft.UI.Xaml.Window)?.AppWindow;
        if (_guardedWindow is not null) _guardedWindow.Closing += OnWindowClosing;
    }

    // The title bar's X and Alt+F4. Closing the window from code does not raise this event.
    private async void OnWindowClosing(Microsoft.UI.Windowing.AppWindow sender, Microsoft.UI.Windowing.AppWindowClosingEventArgs e)
    {
        try
        {
            if (!_isAskingToLeave && !_viewModel.HasUnsavedEdits) return;

            // The event does not wait for an answer, so the window stays and is closed afterwards.
            e.Cancel = true;
            if (_isAskingToLeave || !await AskToLeaveAsync()) return;

            var window = _guardedShell?.Window;
            StopLeaveGuard();
            if (window is not null) Application.Current?.CloseWindow(window);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "IdeogramStructureEditorPage.{Op}", "WindowClosing");
        }
    }

    private async Task<bool> AskToLeaveAsync()
    {
        _isAskingToLeave = true;
        try { return await _viewModel.ConfirmLeaveAsync(); }
        finally { _isAskingToLeave = false; }
    }

    private void StopLeaveGuard()
    {
        if (_guardedWindow is not null) _guardedWindow.Closing -= OnWindowClosing;
        _guardedWindow = null;
        if (_guardedShell is null) return;
        _guardedShell.Navigating -= OnShellNavigating;
        _guardedShell.Navigated -= OnShellNavigated;
        _guardedShell = null;
    }

    private void OnShellNavigated(object? sender, ShellNavigatedEventArgs e)
    {
        // The stack, not e.Current: after a jump from another section the location still names the
        // editor although it is gone.
        if (_guardedShell is not { } shell
            || shell.Items.SelectMany(item => item.Items).Any(section => section.Stack.Contains(this)))
            return;

        StopLeaveGuard();
    }

    private async void OnShellNavigating(object? sender, ShellNavigatingEventArgs e)
    {
        if (!e.CanCancel || !EditorCloseRule.Closes(
                e.Source, e.Current?.Location.OriginalString, e.Target?.Location.OriginalString, "ideogram-editor"))
            return;

        ShellNavigatingDeferral? deferral = null;
        try
        {
            if (!_viewModel.HasUnsavedEdits) return;

            deferral = e.GetDeferral();
            if (!await AskToLeaveAsync()) e.Cancel();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "IdeogramStructureEditorPage.{Op}", "ConfirmLeave");
            e.Cancel();
        }
        finally
        {
            deferral?.Complete();
        }
    }

    // Code-behind for the swatch taps, mirroring MainPage.OnRemoveImageClicked: command
    // bindings inside a DataTemplate don't reliably reach the page VM under compiled bindings.
    private void OnStyleSwatchTapped(object? sender, TappedEventArgs e)
    {
        if (sender is BindableObject { BindingContext: PaletteSwatch swatch })
            _viewModel.RemoveStyleColorCommand.Execute(swatch.Hex);
    }

    private void OnElementSwatchTapped(object? sender, TappedEventArgs e)
    {
        if (sender is BindableObject { BindingContext: PaletteSwatch swatch })
            _viewModel.RemoveElementColorCommand.Execute(swatch.Hex);
    }

    // The view->VM half of the palette Entries' split bindings (see the XAML comments) —
    // explicit pushes survive the WinUI TwoWay-binding dropout, mirroring
    // MainPage.OnPromptTextChanged; the [ObservableProperty] equality check suppresses echo loops.
    private void OnStylePaletteTextChanged(object? sender, TextChangedEventArgs e) =>
        _viewModel.StylePaletteText = e.NewTextValue ?? string.Empty;

    private void OnElementPaletteTextChanged(object? sender, TextChangedEventArgs e)
    {
        if (_viewModel.SelectedElement is { } element)
            element.PaletteText = e.NewTextValue ?? string.Empty;
    }

    // The "Examples" pickers insert a doc-sourced phrase into their Entry, then reset so the
    // picker keeps showing its title and the same suggestion can be re-picked. The reset
    // re-fires SelectedIndexChanged with a null SelectedItem, which the type guard ignores.
    private void OnMediumSuggestionPicked(object? sender, EventArgs e) =>
        InsertSuggestion(sender, v => _viewModel.Medium = v);

    private void OnAestheticsSuggestionPicked(object? sender, EventArgs e) =>
        InsertSuggestion(sender, v => _viewModel.Aesthetics = v);

    private void OnLightingSuggestionPicked(object? sender, EventArgs e) =>
        InsertSuggestion(sender, v => _viewModel.Lighting = v);

    private void OnArtStyleSuggestionPicked(object? sender, EventArgs e) =>
        InsertSuggestion(sender, v => _viewModel.ArtStyle = v);

    private void OnPhotoStyleSuggestionPicked(object? sender, EventArgs e) =>
        InsertSuggestion(sender, v => _viewModel.PhotoStyle = v);

    private static void InsertSuggestion(object? sender, Action<string> apply)
    {
        if (sender is not Picker { SelectedItem: string value } picker) return;
        apply(value);
        picker.SelectedIndex = -1;
    }

    // Accordion sections in the inspector pane. The header's TapGestureRecognizer passes its
    // section body (via CommandParameter/x:Reference) and we flip its visibility; the header
    // chevron follows the body's IsVisible through BoolToChevronConverter, so no VM state is
    // involved.
    private void OnSectionHeaderTapped(object? sender, TappedEventArgs e)
    {
        if (e.Parameter is View body)
            body.IsVisible = !body.IsVisible;
    }

    private void OnCanvasStageSizeChanged(object? sender, EventArgs e)
    {
        if (sender is VisualElement stage) _viewModel.SetCanvasStageSize(stage.Width, stage.Height);
    }

    private void OnWorkspaceSizeChanged(object? sender, EventArgs e) => UpdateWorkspaceLayout();

    private void UpdateWorkspaceLayout()
    {
        var width = WorkspaceScroll.Width;
        if (width <= 0 || WorkspaceScroll.Height <= 0) return;

        var mode = width >= 1180
            ? WorkspaceLayoutMode.Wide
            : width >= 720
                ? WorkspaceLayoutMode.Medium
                : WorkspaceLayoutMode.Narrow;

        // Below this height the canvas would get too little of the stage to draw on, so the
        // workspace keeps the height and scrolls instead. The picture's controls take a row more.
        var minimumHeight = mode switch
        {
            WorkspaceLayoutMode.Wide => _viewModel.HasPicture ? 440 : 380,
            WorkspaceLayoutMode.Medium => _viewModel.HasPicture ? 650 : 560,
            _ => _viewModel.HasPicture ? 1100 : 860
        };
        WorkspaceGrid.HeightRequest = Math.Max(WorkspaceScroll.Height, minimumHeight);

        if (mode == WorkspaceLayoutMode.Wide) SetWideColumns();
        if (mode == WorkspaceLayoutMode.Medium) SetMediumColumns();
        else CanvasTitle.IsVisible = true;
        if (mode == _workspaceLayoutMode) return;

        _workspaceLayoutMode = mode;
        switch (mode)
        {
            case WorkspaceLayoutMode.Wide:
                ApplyWideWorkspace();
                break;
            case WorkspaceLayoutMode.Medium:
                ApplyMediumWorkspace();
                break;
            case WorkspaceLayoutMode.Narrow:
                ApplyNarrowWorkspace();
                break;
        }
    }

    // The side panes widen with the window up to a readable width; the canvas gets all the rest.
    // The lower limit is the OutputPane's MinimumWidthRequest.
    private void SetWideColumns()
    {
        var side = new GridLength(Math.Clamp(Math.Round(WorkspaceScroll.Width * 0.23), 340, 480));
        if (WorkspaceGrid.ColumnDefinitions.Count == 3 && WorkspaceGrid.ColumnDefinitions[0].Width == side
            && WorkspaceGrid.ColumnDefinitions[2].Width == side)
            return;
        SetColumns(side, GridLength.Star, side);
    }

    // A share of the width, but never below the InspectorPane's MinimumWidthRequest, which would
    // cut off its right edge.
    private void SetMediumColumns()
    {
        var width = WorkspaceScroll.Width - 16;
        var side = new GridLength(Math.Max(320, Math.Floor(width / 2.4)));
        // Beside the two pickers there is not always room for the title.
        CanvasTitle.IsVisible = width - side.Value >= 480;
        if (WorkspaceGrid.ColumnDefinitions.Count == 2 && WorkspaceGrid.ColumnDefinitions[0].Width == side) return;
        SetColumns(side, GridLength.Star);
    }

    private void ApplyWideWorkspace()
    {
        SetRows(new GridLength(1, GridUnitType.Star));
        WorkspaceGrid.ColumnSpacing = 16;
        WorkspaceGrid.RowSpacing = 16;

        PlacePane(InspectorPane, row: 0, column: 0);
        PlacePane(CanvasStage, row: 0, column: 1);
        PlacePane(OutputPane, row: 0, column: 2);
    }

    private void ApplyMediumWorkspace()
    {
        SetRows(new GridLength(2, GridUnitType.Star), new GridLength(1, GridUnitType.Star));
        WorkspaceGrid.ColumnSpacing = 16;
        WorkspaceGrid.RowSpacing = 16;

        PlacePane(InspectorPane, row: 0, column: 0, rowSpan: 2);
        PlacePane(CanvasStage, row: 0, column: 1);
        PlacePane(OutputPane, row: 1, column: 1);
    }

    private void ApplyNarrowWorkspace()
    {
        SetColumns(new GridLength(1, GridUnitType.Star));
        SetRows(new GridLength(1, GridUnitType.Star), new GridLength(1.3, GridUnitType.Star), new GridLength(0.7, GridUnitType.Star));
        WorkspaceGrid.ColumnSpacing = 0;
        WorkspaceGrid.RowSpacing = 16;

        PlacePane(InspectorPane, row: 0, column: 0);
        PlacePane(CanvasStage, row: 1, column: 0);
        PlacePane(OutputPane, row: 2, column: 0);
    }

    private void SetColumns(params GridLength[] widths)
    {
        WorkspaceGrid.ColumnDefinitions.Clear();
        foreach (var width in widths)
            WorkspaceGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = width });
    }

    private void SetRows(params GridLength[] heights)
    {
        WorkspaceGrid.RowDefinitions.Clear();
        foreach (var height in heights)
            WorkspaceGrid.RowDefinitions.Add(new RowDefinition { Height = height });
    }

    private static void PlacePane(BindableObject pane, int row, int column, int rowSpan = 1)
    {
        Grid.SetRow(pane, row);
        Grid.SetColumn(pane, column);
        Grid.SetRowSpan(pane, rowSpan);
        Grid.SetColumnSpan(pane, 1);
    }

    private void OnCanvasStartInteraction(object? sender, TouchEventArgs e)
    {
        if (e.Touches.Length == 0) return;
        var touch = e.Touches[0];

        _viewModel.CanvasPointerPressed(touch.X, touch.Y,
            (float)StructureCanvas.Width, (float)StructureCanvas.Height, drawOver: IsDown(VirtualKey.Shift));
    }

    private void OnCanvasDragInteraction(object? sender, TouchEventArgs e)
    {
        if (e.Touches.Length == 0) return;
        var touch = e.Touches[0];

        _viewModel.CanvasPointerDragged(touch.X, touch.Y,
            (float)StructureCanvas.Width, (float)StructureCanvas.Height);
    }

    private void OnCanvasEndInteraction(object? sender, TouchEventArgs e) =>
        _viewModel.CanvasPointerReleased();

    private void OnCanvasCancelInteraction(object? sender, EventArgs e) =>
        _viewModel.CanvasPointerCancelled();

    // --- Keyboard --------------------------------------------------------------------------

    private readonly PointerEventHandler _canvasPressedHandler;
    private Microsoft.UI.Xaml.Controls.Control? _platformCanvas;
    private UIElement? _platformRoot;

    // The canvas takes the keyboard focus when it is pressed, so arrow keys belong to it and not to
    // whatever had the focus before.
    private void OnCanvasHandlerChanged(object? sender, EventArgs e)
    {
        if (_platformCanvas is not null)
        {
            _platformCanvas.RemoveHandler(UIElement.PointerPressedEvent, _canvasPressedHandler);
            _platformCanvas.BringIntoViewRequested -= OnCanvasBringIntoViewRequested;
        }

        _platformCanvas = StructureCanvas.Handler?.PlatformView as Microsoft.UI.Xaml.Controls.Control;
        if (_platformCanvas is null) return;
        _platformCanvas.IsTabStop = true;
        _platformCanvas.AddHandler(UIElement.PointerPressedEvent, _canvasPressedHandler, handledEventsToo: true);
        _platformCanvas.BringIntoViewRequested += OnCanvasBringIntoViewRequested;
    }

    private void OnCanvasPressed(object sender, PointerRoutedEventArgs e)
    {
        _platformCanvas?.Focus(FocusState.Pointer);
        // Keeps a drag going, and its release noticed, outside the canvas.
        _platformCanvas?.CapturePointer(e.Pointer);
    }

    // Scrolling the workspace on focus would move the canvas under a drag that has just begun.
    private static void OnCanvasBringIntoViewRequested(UIElement sender, BringIntoViewRequestedEventArgs e) =>
        e.Handled = true;

    private void OnPageHandlerChanged(object? sender, EventArgs e)
    {
        if (_platformRoot is not null) _platformRoot.PreviewKeyDown -= OnPagePreviewKeyDown;
        _platformRoot = Handler?.PlatformView as UIElement;
        if (_platformRoot is not null) _platformRoot.PreviewKeyDown += OnPagePreviewKeyDown;
    }

    // Before the controls see the key: a scroll view would use the arrows for scrolling.
    private void OnPagePreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        var shift = IsDown(VirtualKey.Shift);
        var shortcut = EditorShortcuts.For(e.Key, IsDown(VirtualKey.Control), shift, IsDown(VirtualKey.Menu), CurrentFocus());
        if (shortcut == EditorShortcut.None) return;

        e.Handled = true;
        if (_viewModel.IsCanvasGestureActive) return;

        switch (shortcut)
        {
            case EditorShortcut.Undo: _viewModel.UndoCommand.Execute(null); break;
            case EditorShortcut.Redo: _viewModel.RedoCommand.Execute(null); break;
            case EditorShortcut.Duplicate: _viewModel.DuplicateSelectedElementCommand.Execute(null); break;
            case EditorShortcut.Delete: _viewModel.DeleteSelectedElementCommand.Execute(null); break;
            case EditorShortcut.Nudge:
                var (x, y) = EditorShortcuts.NudgeFor(e.Key, shift);
                _viewModel.NudgeSelected(x, y);
                break;
        }
    }

    private EditorFocus CurrentFocus()
    {
        var focused = _platformRoot?.XamlRoot is { } root ? FocusManager.GetFocusedElement(root) as DependencyObject : null;
        for (var e = focused; e is not null; e = VisualTreeHelper.GetParent(e))
        {
            if (e is Microsoft.UI.Xaml.Controls.TextBox or Microsoft.UI.Xaml.Controls.PasswordBox
                or Microsoft.UI.Xaml.Controls.RichEditBox) return EditorFocus.Text;
            if (ReferenceEquals(e, _platformCanvas)) return EditorFocus.Canvas;
            if (ReferenceEquals(e, ElementsList.Handler?.PlatformView)) return EditorFocus.ElementsList;
        }
        return EditorFocus.Other;
    }

    private static bool IsDown(VirtualKey key) =>
        Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(key)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
}
