namespace ImageGenerator.MAUI.Presentation.Drawing;

/// <summary>One glowing particle. Position in the flame's own units, see <see cref="EmberFlame"/>.</summary>
public sealed class EmberSpark
{
    public float X { get; set; }
    public float Y { get; set; }
    public float SpeedX { get; set; }
    public float SpeedY { get; set; }
    public float Age { get; set; }
    public float Life { get; init; }
    public float Size { get; init; }
    /// <summary>1 when new, 0 when burnt out.</summary>
    public float Glow => Math.Clamp(1 - Age / Life, 0, 1);
}

/// <summary>
/// The moving part of the About page's flame: flicker, rising sparks and the flare. Units are those
/// of the app icon, 456 wide and high, with y pointing down. At rest it is exactly the icon.
/// </summary>
public sealed class EmberFlame(Random? random = null)
{
    public const float IconSize = 456;
    public const int MaxSparks = 160;
    private const float SparksPerSecond = 7;
    private const int SparksPerFlare = 90;
    private const int ClicksForFlare = 5;
    private const float ClickMemory = 1.5f;

    private readonly Random _random = random ?? new Random();
    private readonly List<EmberSpark> _sparks = [];
    private float _nextSpark;
    private float _sinceClick;
    private int _clicks;

    public IReadOnlyList<EmberSpark> Sparks => _sparks;
    public float Time { get; private set; }
    /// <summary>1 right after a flare, falling back to 0.</summary>
    public float Heat { get; private set; }

    public void Advance(float seconds)
    {
        // A long gap, e.g. after the page was hidden, must not make everything jump.
        seconds = Math.Clamp(seconds, 0, 0.1f);
        Time += seconds;
        Heat = Math.Max(0, Heat - seconds / 1.6f);
        _sinceClick += seconds;
        if (_sinceClick > ClickMemory) _clicks = 0;

        _nextSpark += seconds * SparksPerSecond;
        for (; _nextSpark >= 1; _nextSpark--) AddSpark(speed: 1);

        foreach (var spark in _sparks)
        {
            spark.Age += seconds;
            spark.X += (spark.SpeedX + 14 * MathF.Sin(Time * 3 + spark.Size * 5)) * seconds;
            spark.Y += spark.SpeedY * seconds;
            spark.SpeedY += 26 * seconds;
        }
        _sparks.RemoveAll(s => s.Age >= s.Life);
    }

    /// <summary>Counts quick clicks. The fifth one flares.</summary>
    public bool Click()
    {
        _sinceClick = 0;
        if (++_clicks < ClicksForFlare) return false;
        _clicks = 0;
        Flare();
        return true;
    }

    public void Flare()
    {
        Heat = 1;
        for (var i = 0; i < SparksPerFlare; i++) AddSpark(speed: 2.4f);
    }

    /// <summary>Back to the icon at rest.</summary>
    public void Reset()
    {
        _sparks.Clear();
        (Time, Heat, _nextSpark, _clicks) = (0, 0, 0, 0);
    }

    private void AddSpark(float speed)
    {
        if (_sparks.Count >= MaxSparks) return;
        _sparks.Add(new EmberSpark
        {
            X = IconSize / 2 + Between(-52, 52),
            Y = Between(190, 300),
            SpeedX = Between(-26, 26) * speed * speed,
            SpeedY = Between(-120, -65) * speed,
            Life = Between(1.2f, 2.6f),
            Size = Between(1.6f, 4.2f)
        });
    }

    private float Between(float low, float high) => low + (float)_random.NextDouble() * (high - low);
}

/// <summary>Draws an <see cref="EmberFlame"/> with the shapes and colors of the app icon.</summary>
public sealed class EmberFlameDrawable(EmberFlame flame) : IDrawable
{
    private const float Bottom = 350;

    // Tip, widest height, bottom and half width of each layer, as in appiconfg.svg.
    private static readonly (float Tip, float Wide, float Bottom, float HalfWidth, Color Color)[] Layers =
    [
        (96, 276, 350, 80, Color.FromArgb("#E8530E")),
        (162, 280, 332, 56, Color.FromArgb("#FF8C00")),
        (220, 284, 316, 30, Color.FromArgb("#FFC766"))
    ];

    private static readonly Color SparkColor = Color.FromArgb("#FFB347");

    public void Draw(ICanvas canvas, RectF dirtyRect)
    {
        if (dirtyRect.Width <= 0 || dirtyRect.Height <= 0) return;

        canvas.SaveState();
        var scale = Math.Min(dirtyRect.Width, dirtyRect.Height) / 320;
        canvas.Translate(dirtyRect.Center.X, dirtyRect.Bottom - 24 * scale);
        canvas.Scale(scale, scale);
        canvas.Translate(-EmberFlame.IconSize / 2, -Bottom);

        for (var i = 0; i < Layers.Length; i++)
        {
            var layer = Layers[i];
            canvas.FillColor = layer.Color;
            canvas.FillPath(Teardrop(layer.Tip, layer.Wide, layer.Bottom, layer.HalfWidth, i));
        }

        foreach (var spark in flame.Sparks)
        {
            canvas.FillColor = SparkColor.WithAlpha(spark.Glow);
            canvas.FillCircle(spark.X, spark.Y, spark.Size * (0.5f + spark.Glow / 2));
        }
        canvas.RestoreState();
    }

    private PathF Teardrop(float tip, float wide, float bottom, float half, int layer)
    {
        const float x = EmberFlame.IconSize / 2;
        var t = flame.Time;
        // Two waves that do not line up look less mechanical. Both are 0 at time 0.
        var sway = (MathF.Sin(t * (2.1f + layer * 0.5f)) + 0.6f * MathF.Sin(t * (4.7f + layer))) * (9 - layer * 2);
        var stretch = MathF.Sin(t * (3.3f + layer * 0.7f)) * 7 + flame.Heat * (34 - layer * 6);
        half *= 1 + flame.Heat * 0.12f;
        var top = tip - stretch;
        var shoulder = tip + (wide - tip) * 0.44f;
        var hip = tip + (wide - tip) * 0.76f;
        var low = wide + (bottom - wide) * 0.6f;

        var path = new PathF();
        path.MoveTo(x + sway, top);
        path.CurveTo(x + half * 0.72f + sway * 0.5f, shoulder, x + half, hip, x + half, wide);
        path.CurveTo(x + half, low, x + half * 0.55f, bottom, x, bottom);
        path.CurveTo(x - half * 0.55f, bottom, x - half, low, x - half, wide);
        path.CurveTo(x - half, hip, x - half * 0.72f + sway * 0.5f, shoulder, x + sway, top);
        path.Close();
        return path;
    }
}
