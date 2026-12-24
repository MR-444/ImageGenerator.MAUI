using System.ComponentModel;

namespace ImageGenerator.MAUI.Presentation.Motion;

/// <summary>Fades an <see cref="Image"/> in once its picture has loaded, see <see cref="FadeIn"/>.</summary>
public sealed class FadeInBehavior : Behavior<Image>
{
    private const string AnimationName = "FadeIn";
    private FadeIn? _fade;

    protected override void OnAttachedTo(Image image)
    {
        base.OnAttachedTo(image);
        _fade = new FadeIn(
            opacity => image.Opacity = opacity,
            finished => new Animation(v => image.Opacity = v, 0, 1, Easing.CubicOut)
                .Commit(image, AnimationName, length: 350, finished: (_, _) => finished()),
            () => image.AbortAnimation(AnimationName),
            () => MotionPreference.AnimationsEnabled);
        image.PropertyChanged += OnImagePropertyChanged;
        image.Unloaded += OnImageUnloaded;
    }

    protected override void OnDetachingFrom(Image image)
    {
        image.PropertyChanged -= OnImagePropertyChanged;
        image.Unloaded -= OnImageUnloaded;
        _fade?.ShowNow();
        _fade = null;
        base.OnDetachingFrom(image);
    }

    private void OnImageUnloaded(object? sender, EventArgs e) => _fade?.ShowNow();

    private void OnImagePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        var image = (Image)sender!;
        if (e.PropertyName == nameof(Image.Source)) _fade?.ShowNow();
        else if (e.PropertyName == nameof(Image.IsLoading) && !image.IsLoading) _fade?.Loaded(image.Source);
    }
}
