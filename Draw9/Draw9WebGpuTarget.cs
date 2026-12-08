namespace Draw9;

/// <summary>One textured rectangle for the WebGPU compositor.</summary>
public readonly record struct Draw9GpuDraw(
    uint Dst, uint Src, int DstX, int DstY, int DstW, int DstH,
    int SrcX, int SrcY, Draw9Op Op, int ClipX0, int ClipY0, int ClipX1, int ClipY1);

/// <summary>An image (or sub-rect) that must be uploaded before drawing.</summary>
public sealed record Draw9GpuUpload(uint Id, int Width, int Height,
    int X, int Y, int W, int H, byte[] Rgba);

/// <summary>Everything the GPU needs for one frame.</summary>
public sealed class Draw9GpuFrame
{
    public List<Draw9GpuUpload> Uploads { get; } = [];
    public List<Draw9GpuDraw> Draws { get; } = [];
    /// <summary>True when the CPU reference already produced the final screen.</summary>
    public bool ScreenFallback { get; set; }
    public bool Visible { get; set; }
}

/// <summary>
/// A WebGPU target behind the same boundary as the CPU reference.  The
/// memory target is authoritative: rectangles that map onto a texture
/// blend are replayed on the GPU, while lines, polygons, ellipses, text
/// and unsupported draw ops simply upload the CPU result.  That is the
/// supported fallback, and it keeps pixels identical to draw9mem.
/// </summary>
public sealed class Draw9WebGpuTarget : Draw9Target
{
    private readonly Draw9MemoryTarget _cpu;
    private readonly Draw9GpuFrame _frame = new();
    private readonly HashSet<uint> _dirty = [];
    private uint[]? _screenSnapshot;
    private (int X0, int Y0, int X1, int Y1) _screenDirty;
    private bool _screenDirtyAny;
    private readonly Dictionary<uint, int> _clipX0 = [];
    private readonly Dictionary<uint, int> _clipY0 = [];
    private readonly Dictionary<uint, int> _clipX1 = [];
    private readonly Dictionary<uint, int> _clipY1 = [];

    public Draw9WebGpuTarget(int width, int height)
    {
        if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        Width = width;
        Height = height;
        _cpu = Draw9MemoryTarget.Create(width, height);
        MarkDirty(0);
    }

    public int Width { get; }
    public int Height { get; }
    public Draw9MemoryTarget Cpu => _cpu;

    /// <summary>True when the GPU or its JavaScript fallback should present.</summary>
    public bool FramePending => _frame.Visible || _frame.Draws.Count > 0 || _frame.Uploads.Count > 0;

    private void MarkDirty(uint id) => _dirty.Add(id);

    /// <summary>Grow the region of the screen that changed since the last upload.</summary>
    private void MarkScreen(int x0, int y0, int x1, int y1)
    {
        x0 = Math.Clamp(x0, 0, Width);
        y0 = Math.Clamp(y0, 0, Height);
        x1 = Math.Clamp(x1, 0, Width);
        y1 = Math.Clamp(y1, 0, Height);
        if (x1 <= x0 || y1 <= y0) return;
        if (!_screenDirtyAny)
        {
            _screenDirty = (x0, y0, x1, y1);
            _screenDirtyAny = true;
            return;
        }
        _screenDirty = (Math.Min(_screenDirty.X0, x0), Math.Min(_screenDirty.Y0, y0),
            Math.Max(_screenDirty.X1, x1), Math.Max(_screenDirty.Y1, y1));
    }

    private (int X0, int Y0, int X1, int Y1) ClipOf(uint id) =>
        (_clipX0.TryGetValue(id, out int x0) ? x0 : 0,
         _clipY0.TryGetValue(id, out int y0) ? y0 : 0,
         _clipX1.TryGetValue(id, out int x1) ? x1 : int.MaxValue,
         _clipY1.TryGetValue(id, out int y1) ? y1 : int.MaxValue);

    private void AddDraw(uint dst, uint src, Draw9Rect r, Draw9Point sp, Draw9Op op)
    {
        if (r.MaxX <= r.MinX || r.MaxY <= r.MinY) return;
        var clip = ClipOf(dst);
        _frame.Draws.Add(new Draw9GpuDraw(dst, src, r.MinX, r.MinY,
            r.MaxX - r.MinX, r.MaxY - r.MinY, sp.X, sp.Y, op,
            clip.X0, clip.Y0, clip.X1, clip.Y1));
    }

    public override int ImageAlloc(uint id, uint screenId, int refresh, uint chan,
        int repl, Draw9Rect r, Draw9Rect clip, uint color)
    {
        int rc = _cpu.ImageAlloc(id, screenId, refresh, chan, repl, r, clip, color);
        if (rc == 0)
        {
            _clipX0[id] = clip.MaxX <= clip.MinX ? r.MinX : clip.MinX;
            _clipY0[id] = clip.MaxY <= clip.MinY ? r.MinY : clip.MinY;
            _clipX1[id] = clip.MaxX <= clip.MinX ? r.MaxX : clip.MaxX;
            _clipY1[id] = clip.MaxY <= clip.MinY ? r.MaxY : clip.MaxY;
            MarkDirty(id);
        }
        return rc;
    }

    public override int ImageFree(uint id)
    {
        int rc = _cpu.ImageFree(id);
        if (rc == 0)
        {
            _dirty.Remove(id);
            _clipX0.Remove(id);
            _clipY0.Remove(id);
            _clipX1.Remove(id);
            _clipY1.Remove(id);
        }
        return rc;
    }

    public override int ImageClip(uint id, int repl, Draw9Rect clip)
    {
        int rc = _cpu.ImageClip(id, repl, clip);
        if (rc == 0)
        {
            _clipX0[id] = clip.MinX;
            _clipY0[id] = clip.MinY;
            _clipX1[id] = clip.MaxX;
            _clipY1[id] = clip.MaxY;
        }
        return rc;
    }

    public override int ImageInfo(uint id, out Draw9Rect r, out uint chan) =>
        _cpu.ImageInfo(id, out r, out chan);

    public override int ImageWrite(uint id, Draw9Rect r, ReadOnlySpan<byte> data)
    {
        int rc = _cpu.ImageWrite(id, r, data);
        if (rc == 0) MarkDirty(id);
        return rc;
    }

    public override int ImageRead(uint id, Draw9Rect r, Span<byte> data) =>
        _cpu.ImageRead(id, r, data);

    public override int Screen(uint id, uint imageId, uint fillId, int publicWindow) =>
        _cpu.Screen(id, imageId, fillId, publicWindow);

    public override int Draw(uint dst, uint src, uint mask, Draw9Rect r,
        Draw9Point sp, Draw9Point mp, Draw9Op op)
    {
        int rc = _cpu.Draw(dst, src, mask, r, sp, mp, op);
        if (rc < 0) return rc;
        if (dst == 0) MarkScreen(r.MinX, r.MinY, r.MaxX, r.MaxY);
        if (mask != 0 || (op != Draw9Op.S && op != Draw9Op.SoverD))
        {
            if (dst == 0) { _frame.ScreenFallback = true; MarkDirty(0); }
            else MarkDirty(dst);
            return 0;
        }
        AddDraw(dst, src, r, sp, op);
        return 0;
    }

    public override int Line(uint dst, Draw9Point p0, Draw9Point p1,
        uint end0, uint end1, uint radius, uint src, Draw9Point sp, Draw9Op op)
    {
        int rc = _cpu.Line(dst, p0, p1, end0, end1, radius, src, sp, op);
        if (rc == 0)
        {
            if (dst == 0)
            {
                int r = (int)radius + 2;
                MarkScreen(Math.Min(p0.X, p1.X) - r, Math.Min(p0.Y, p1.Y) - r,
                    Math.Max(p0.X, p1.X) + r, Math.Max(p0.Y, p1.Y) + r);
            }
            Fallback(dst);
        }
        return rc;
    }

    public override int Poly(uint dst, ReadOnlySpan<Draw9Point> pts,
        uint end0, uint end1, uint radius, uint src, Draw9Point sp, Draw9Op op)
    {
        int rc = _cpu.Poly(dst, pts, end0, end1, radius, src, sp, op);
        if (rc == 0)
        {
            if (dst == 0) MarkScreenPoints(pts, (int)radius + 2);
            Fallback(dst);
        }
        return rc;
    }

    public override int FillPoly(uint dst, ReadOnlySpan<Draw9Point> pts,
        uint wind, uint src, Draw9Point sp, Draw9Op op)
    {
        int rc = _cpu.FillPoly(dst, pts, wind, src, sp, op);
        if (rc == 0)
        {
            if (dst == 0) MarkScreenPoints(pts, 1);
            Fallback(dst);
        }
        return rc;
    }

    public override int Ellipse(uint dst, uint src, Draw9Point center,
        uint a, uint b, uint thick, Draw9Point sp, uint alpha, uint phi,
        Draw9Op op)
    {
        int rc = _cpu.Ellipse(dst, src, center, a, b, thick, sp, alpha, phi, op);
        if (rc == 0)
        {
            if (dst == 0)
            {
                int r = (int)Math.Max(a, b) + (int)thick + 2;
                MarkScreen(center.X - r, center.Y - r, center.X + r, center.Y + r);
            }
            Fallback(dst);
        }
        return rc;
    }

    private void MarkScreenPoints(ReadOnlySpan<Draw9Point> pts, int pad)
    {
        if (pts.Length == 0) return;
        int x0 = int.MaxValue, y0 = int.MaxValue;
        int x1 = int.MinValue, y1 = int.MinValue;
        foreach (var p in pts)
        {
            x0 = Math.Min(x0, p.X);
            y0 = Math.Min(y0, p.Y);
            x1 = Math.Max(x1, p.X);
            y1 = Math.Max(y1, p.Y);
        }
        MarkScreen(x0 - pad, y0 - pad, x1 + pad, y1 + pad);
    }

    public override int FontInit(uint id, uint nchars, int ascent)
    {
        int rc = _cpu.FontInit(id, nchars, ascent);
        if (rc == 0) MarkDirty(id);
        return rc;
    }

    public override int FontChar(uint id, uint src, int index, Draw9Rect r,
        Draw9Point p, int left, int width)
    {
        int rc = _cpu.FontChar(id, src, index, r, p, left, width);
        if (rc == 0)
        {
            MarkDirty(id);
            MarkDirty(src);
        }
        return rc;
    }

    public override int String(uint dst, uint src, uint font, Draw9Point p,
        Draw9Rect clip, Draw9Point sp, ReadOnlySpan<ushort> idx,
        uint bgid, Draw9Point bgpt)
    {
        var bounds = _cpu.StringBounds(font, p, idx);
        int rc = _cpu.String(dst, src, font, p, clip, sp, idx, bgid, bgpt);
        if (rc == 0)
        {
            if (dst == 0)
                MarkScreen(Math.Max(bounds.MinX, clip.MinX),
                    Math.Max(bounds.MinY, clip.MinY),
                    Math.Min(bounds.MaxX, clip.MaxX),
                    Math.Min(bounds.MaxY, clip.MaxY));
            Fallback(dst);
        }
        return rc;
    }

    public override int Top(int top, ReadOnlySpan<uint> ids)
    {
        int rc = _cpu.Top(top, ids);
        if (rc == 0) Fallback(0);
        return rc;
    }

    public override int Visible()
    {
        int rc = _cpu.Visible();
        if (rc == 0) _frame.Visible = true;
        return rc;
    }

    private void Fallback(uint dst)
    {
        if (dst == 0) { _frame.ScreenFallback = true; MarkDirty(0); }
        else MarkDirty(dst);
    }

    public uint[]? Pixels(uint id, out int w, out int h) => _cpu.Pixels(id, out w, out h);

    public uint Pixel(uint id, int x, int y) => _cpu.Pixel(id, x, y);

    /// <summary>
    /// Take the frame.  Dirty images become RGBA uploads; the caller hands
    /// the frame to the JavaScript WebGPU (or 2D) presenter.  The screen is
    /// sent as changed tiles only: a repaint that leaves most of the panel
    /// untouched (the usual case when the player steps) costs a small
    /// upload instead of the whole 1024x600 surface.
    /// </summary>
    public Draw9GpuFrame Drain()
    {
        foreach (uint id in _dirty)
        {
            if (id == 0 && _cpu.Pixels(0, out int sw, out int sh) is { } screen)
            {
                if (_screenSnapshot is null)
                    AddScreenTiles(screen, sw, sh, 0, 0, sw, sh);
                else if (_screenDirtyAny)
                    AddScreenTiles(screen, sw, sh, _screenDirty.X0,
                        _screenDirty.Y0, _screenDirty.X1, _screenDirty.Y1);
                _screenDirtyAny = false;
                continue;
            }
            var px = _cpu.Pixels(id, out int w, out int h);
            if (px is null) continue;
            AddUpload(id, px, w, h, 0, 0, w, h);
        }
        _dirty.Clear();

        var frame = new Draw9GpuFrame();
        frame.Uploads.AddRange(_frame.Uploads);
        frame.Draws.AddRange(_frame.Draws);
        frame.ScreenFallback = _frame.ScreenFallback;
        frame.Visible = _frame.Visible;
        _frame.Uploads.Clear();
        _frame.Draws.Clear();
        _frame.ScreenFallback = false;
        _frame.Visible = false;
        return frame;
    }

    private void AddUpload(uint id, uint[] px, int imageW, int imageH,
        int x, int y, int w, int h)
    {
        var bytes = new byte[w * h * 4];
        int o = 0;
        for (int row = 0; row < h; row++)
        {
            int src = (y + row) * imageW + x;
            for (int col = 0; col < w; col++)
            {
                uint v = px[src + col];
                bytes[o++] = (byte)(v >> 24);
                bytes[o++] = (byte)(v >> 16);
                bytes[o++] = (byte)(v >> 8);
                bytes[o++] = (byte)v;
            }
        }
        _frame.Uploads.Add(new Draw9GpuUpload(id, imageW, imageH, x, y, w, h, bytes));
    }

    /// <summary>
    /// Upload only the 16 px tiles whose pixels differ from the previous
    /// frame.  The presenter keeps the screen texture between frames, so a
    /// repaint that changes a few glyphs and the minimap stays cheap.
    /// </summary>
    private void AddScreenTiles(uint[] px, int w, int h,
        int rx0, int ry0, int rx1, int ry1)
    {
        if (_screenSnapshot is null || _screenSnapshot.Length != px.Length)
        {
            _screenSnapshot = new uint[px.Length];
            AddUpload(0, px, w, h, 0, 0, w, h);
            Array.Copy(px, _screenSnapshot, px.Length);
            return;
        }

        const int tile = 16;
        int tx0 = Math.Clamp(rx0 / tile, 0, (w + tile - 1) / tile - 1);
        int tx1 = Math.Clamp((rx1 - 1) / tile, tx0, (w + tile - 1) / tile - 1);
        int ty0 = Math.Clamp(ry0 / tile, 0, (h + tile - 1) / tile - 1);
        int ty1 = Math.Clamp((ry1 - 1) / tile, ty0, (h + tile - 1) / tile - 1);
        for (int ty = ty0; ty <= ty1; ty++)
        {
            int y0 = Math.Max(ry0, ty * tile);
            int y1 = Math.Min(Math.Min(ry1, h), (ty + 1) * tile);
            int runStart = -1;
            for (int tx = tx0; tx <= tx1 + 1; tx++)
            {
                bool changed = false;
                if (tx <= tx1)
                {
                    int x0 = Math.Max(rx0, tx * tile);
                    int x1 = Math.Min(rx1, Math.Min(w, (tx + 1) * tile));
                    for (int y = y0; y < y1 && !changed; y++)
                    {
                        int row = y * w;
                        for (int x = x0; x < x1; x++)
                        {
                            if (px[row + x] == _screenSnapshot[row + x]) continue;
                            changed = true;
                            break;
                        }
                    }
                }
                if (changed)
                {
                    if (runStart < 0) runStart = tx;
                }
                else if (runStart >= 0)
                {
                    int x0 = Math.Max(rx0, runStart * tile);
                    int x1 = Math.Min(rx1, Math.Min(w, tx * tile));
                    AddUpload(0, px, w, h, x0, y0, x1 - x0, y1 - y0);
                    runStart = -1;
                }
            }
        }
        Array.Copy(px, _screenSnapshot, px.Length);
    }
}
