namespace Draw9;

/// <summary>
/// The page's presenter as the host reaches it, usually through JS interop to
/// js/draw9present.js: <c>resize</c>, <c>band</c> and <c>control</c>.
/// </summary>
public interface IDraw9BrowserSink
{
    void Resize(uint gen, int width, int height);

    /// <summary>The damaged rectangle's pixels, R, G, B, A per pixel, rows packed.</summary>
    void Band(uint gen, int x, int y, int width, int height, byte[] rgba);

    void Control(int control, int arg);
}

/// <summary>Presents to a browser page: only the damaged band crosses to JavaScript.</summary>
public sealed class Draw9BrowserPresenter : IDraw9Presenter
{
    private readonly IDraw9BrowserSink _sink;

    public Draw9BrowserPresenter(IDraw9BrowserSink sink) => _sink = sink;

    public void Resize(Draw9Surface surface) => _sink.Resize(surface.Gen, surface.Width, surface.Height);

    public void Present(Draw9Surface surface, ReadOnlySpan<uint> pixels, Draw9Rect damage)
    {
        var rgba = new byte[damage.Width * damage.Height * 4];
        int o = 0;
        for (int y = damage.MinY; y < damage.MaxY; y++)
        foreach (uint px in pixels.Slice(y * surface.Width + damage.MinX, damage.Width))
        {
            rgba[o++] = (byte)(px >> 24);
            rgba[o++] = (byte)(px >> 16);
            rgba[o++] = (byte)(px >> 8);
            rgba[o++] = (byte)px;
        }
        _sink.Band(surface.Gen, damage.MinX, damage.MinY, damage.Width, damage.Height, rgba);
    }

    public void Control(Draw9PresentControl control, int arg) => _sink.Control((int)control, arg);
}
