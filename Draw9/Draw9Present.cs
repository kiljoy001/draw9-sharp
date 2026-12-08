namespace Draw9;

/// <summary>The screen surface a target renders into, as Harvey's D9SurfDesc.</summary>
public readonly record struct Draw9Surface(uint Gen, int Width, int Height, int Stride, uint Chan, int Rot);

/// <summary>present9's controls (D9R_CTL_*).</summary>
public enum Draw9PresentControl
{
    Blank = 1,
    Orient = 2,
    Bright = 3,
}

/// <summary>
/// Puts a rendered surface on a screen, as present9 does: the target renders, the presenter
/// presents, and a new way of showing pixels is a new presenter.
/// </summary>
public interface IDraw9Presenter
{
    /// <summary>A new surface, first or after a resize (D9R_TRESIZE).</summary>
    void Resize(Draw9Surface surface);

    /// <summary>
    /// Show the damaged rectangle of the surface (D9R_TPRESENT). <paramref name="pixels"/> is the
    /// whole surface, row-major; read only the damage and do not keep the span.
    /// </summary>
    void Present(Draw9Surface surface, ReadOnlySpan<uint> pixels, Draw9Rect damage);

    /// <summary>Blank (0|1), orientation (0..3) or brightness (0..255).</summary>
    void Control(Draw9PresentControl control, int arg);
}

/// <summary>Connects a memory target to a presenter: a flush presents the damage taken.</summary>
public sealed class Draw9Presentation
{
    public Draw9Presentation(Draw9MemoryTarget target, IDraw9Presenter presenter)
    {
        Target = target;
        Presenter = presenter;
    }

    private uint _presentedGen;

    public Draw9MemoryTarget Target { get; }
    public IDraw9Presenter Presenter { get; }

    /// <summary>Presents the target's damage, resizing first for a new surface; false when there was none.</summary>
    public bool Flush()
    {
        if (!Target.TakeDamage(out var damage))
            return false;
        var surface = Target.Surface;
        if (surface.Gen != _presentedGen)
        {
            Presenter.Resize(surface);
            _presentedGen = surface.Gen;
        }
        Presenter.Present(surface, Target.Pixels(0, out _, out _), damage);
        return true;
    }

    public void Control(Draw9PresentControl control, int arg) => Presenter.Control(control, arg);
}

/// <summary>Records every presenter call, with a copy of the damaged pixels.</summary>
public sealed class RecordingPresenter : IDraw9Presenter
{
    public enum Kind
    {
        Resize,
        Present,
        Control,
    }

    public sealed record Call(Kind What, Draw9Surface Surface, Draw9Rect Damage, uint[] Pixels,
        Draw9PresentControl Control, int Arg);

    public List<Call> Calls { get; } = [];

    public void Resize(Draw9Surface surface) =>
        Calls.Add(new Call(Kind.Resize, surface, default, [], 0, 0));

    public void Present(Draw9Surface surface, ReadOnlySpan<uint> pixels, Draw9Rect damage)
    {
        var copy = new uint[damage.Width * damage.Height];
        for (int y = 0; y < damage.Height; y++)
            pixels.Slice((damage.MinY + y) * surface.Width + damage.MinX, damage.Width)
                .CopyTo(copy.AsSpan(y * damage.Width, damage.Width));
        Calls.Add(new Call(Kind.Present, surface, damage, copy, 0, 0));
    }

    public void Control(Draw9PresentControl control, int arg) =>
        Calls.Add(new Call(Kind.Control, default, default, [], control, arg));
}
