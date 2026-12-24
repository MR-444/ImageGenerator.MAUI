namespace ImageGenerator.MAUI.Presentation.Motion;

/// <summary>
/// Decides when a picture fades in. It is only ever transparent while the animation runs: loading, a
/// failed load, a new source and leaving the page all show it fully opaque.
/// </summary>
/// <param name="setOpacity">Writes the picture's opacity.</param>
/// <param name="animate">Animates the opacity from 0 to 1, then calls back, also when aborted.</param>
/// <param name="abort">Stops a running animation.</param>
/// <param name="animationsEnabled">Windows' "Animation effects" switch.</param>
public sealed class FadeIn(
    Action<double> setOpacity, Action<Action> animate, Action abort, Func<bool> animationsEnabled)
{
    // The source last shown. Loading it again, e.g. after a page switch, does not fade.
    private object? _shown;
    // Tells a finished animation from one that a newer picture replaced.
    private int _run;

    /// <summary>Call when loading ended. A null source, e.g. a cleared image, does nothing.</summary>
    public void Loaded(object? source)
    {
        if (source is null || ReferenceEquals(source, _shown)) return;
        _shown = source;
        ShowNow();
        if (!animationsEnabled()) return;

        var run = _run;
        try
        {
            setOpacity(0);
            animate(() =>
            {
                if (run == _run) setOpacity(1);
            });
        }
        // Without an animation manager, e.g. while the window goes away.
        catch (Exception)
        {
            ShowNow();
        }
    }

    /// <summary>Ends any fade with the picture fully visible.</summary>
    public void ShowNow()
    {
        _run++;
        abort();
        setOpacity(1);
    }
}
