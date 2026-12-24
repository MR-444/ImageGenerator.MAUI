using System.Diagnostics;
using ImageGenerator.MAUI.Presentation.Drawing;
using ImageGenerator.MAUI.Presentation.Motion;
using ImageGenerator.MAUI.Presentation.ViewModels;

namespace ImageGenerator.MAUI.Presentation.Views;

/// <summary>
/// About page with the app icon's flame. It only moves while the page is in front, the window is
/// active and Windows' animation effects are on, so it costs nothing during a render.
/// </summary>
public partial class AboutPage
{
    private readonly EmberFlame _flame = new();
    private readonly Stopwatch _clock = new();
    private IDispatcherTimer? _timer;
    private Window? _window;

    public AboutPage(AboutViewModel viewModel)
    {
        InitializeComponent();
        BindingContext = viewModel;
        FlameView.Drawable = new EmberFlameDrawable(_flame);
    }

    protected override void OnAppearing()
    {
        base.OnAppearing();
        _window = Window;
        if (_window is not null)
        {
            _window.Activated += OnWindowActivated;
            _window.Deactivated += OnWindowDeactivated;
        }
        Start();
    }

    protected override void OnDisappearing()
    {
        if (_window is not null)
        {
            _window.Activated -= OnWindowActivated;
            _window.Deactivated -= OnWindowDeactivated;
            _window = null;
        }
        Stop();
        base.OnDisappearing();
    }

    private void OnWindowActivated(object? sender, EventArgs e) => Start();
    private void OnWindowDeactivated(object? sender, EventArgs e) => Stop();

    private void Start()
    {
        if (!MotionPreference.AnimationsEnabled)
        {
            Stop();
            _flame.Reset();
            FlameView.Invalidate();
            return;
        }

        if (_timer is null)
        {
            _timer = Dispatcher.CreateTimer();
            _timer.Interval = TimeSpan.FromMilliseconds(33);
            _timer.Tick += OnTick;
        }
        _clock.Restart();
        _timer.Start();
    }

    private void Stop() => _timer?.Stop();

    private void OnTick(object? sender, EventArgs e)
    {
        _flame.Advance((float)_clock.Elapsed.TotalSeconds);
        _clock.Restart();
        FlameView.Invalidate();
    }

    private void OnFlameTapped(object? sender, TappedEventArgs e)
    {
        if (_timer is { IsRunning: true }) _flame.Click();
    }
}
