namespace Draw9;

/// <summary>
/// The CPU reference target from draw9mem.c.  Images are
/// 0xRRGGBBAA words; image 0 is the screen.  This is deliberately a
/// rasteriser, not a compositor or window manager.
/// </summary>
public sealed class Draw9MemoryTarget : Draw9Target
{
    public const int MaxImages = 64;

    private sealed class Glyph
    {
        public Draw9Rect R;
        public Draw9Point P;
        public int Left;
        public int Width;
        public bool Valid;
    }

    private sealed class Image
    {
        public bool Used;
        public int W;
        public int H;
        public uint[]? Px;
        public Draw9Rect R;
        public Draw9Rect Clip;
        public int Repl;
        public uint Chan;
        public bool IsFont;
        public int NChars;
        public int Ascent;
        public Glyph[]? Glyphs;

        // Bounding rectangle of the pixels changed since the damage was last taken.
        public bool Damaged;
        public int DX0, DY0, DX1, DY1;

        public void Damage(int x0, int y0, int x1, int y1)
        {
            x0 = Math.Max(x0, 0);
            y0 = Math.Max(y0, 0);
            x1 = Math.Min(x1, W);
            y1 = Math.Min(y1, H);
            if (x1 <= x0 || y1 <= y0) return;
            if (!Damaged)
            {
                (DX0, DY0, DX1, DY1) = (x0, y0, x1, y1);
                Damaged = true;
                return;
            }
            DX0 = Math.Min(DX0, x0);
            DY0 = Math.Min(DY0, y0);
            DX1 = Math.Max(DX1, x1);
            DY1 = Math.Max(DY1, y1);
        }
    }

    private sealed class FontInfo
    {
        public int W;
        public int H;
        public uint[] Px = [];
        public Glyph[] Glyphs = [];
        public int NChars;
        public int Ascent;
    }

    private readonly Image[] _images = new Image[MaxImages];

    // Fonts have their own namespace.  Vaultfall reuses low image ids for
    // 1x1 paint colours, and those allocations must not destroy a font.
    private readonly Dictionary<uint, FontInfo> _fonts = [];

    public Draw9MemoryTarget()
    {
        for (int i = 0; i < _images.Length; i++) _images[i] = new Image();
    }

    public bool Dirty { get; private set; }

    private uint _gen;

    /// <summary>Image 0 as a surface, as d9_memctx_surf gives it.</summary>
    public Draw9Surface Surface
    {
        get
        {
            var screen = _images[0];
            return screen.Used
                ? new Draw9Surface(_gen, screen.W, screen.H, screen.W * 4, screen.Chan, 0)
                : default;
        }
    }

    /// <summary>Takes and clears the damage done to image 0, as d9_memctx_take_damage.</summary>
    public bool TakeDamage(out Draw9Rect damage)
    {
        var screen = _images[0];
        if (!screen.Used || !screen.Damaged)
        {
            damage = default;
            return false;
        }
        damage = new Draw9Rect(screen.DX0, screen.DY0, screen.DX1, screen.DY1);
        screen.Damaged = false;
        return true;
    }

    public static Draw9MemoryTarget Create(int w, int h)
    {
        if (w <= 0 || h <= 0) throw new ArgumentOutOfRangeException(nameof(w));
        var target = new Draw9MemoryTarget();
        var r = new Draw9Rect(0, 0, w, h);
        if (target.ImageAlloc(0, 0, 0, Draw9Constants.RGBA32, 0, r, r, 0) < 0)
            throw new InvalidOperationException("cannot allocate screen image");
        return target;
    }

    private Image? ImageAt(uint id) =>
        id < MaxImages && _images[id].Used ? _images[id] : null;

    private static uint GetPx(Image? im, int x, int y)
    {
        if (im?.Px is null) return 0;
        if (x < 0 || y < 0 || x >= im.W || y >= im.H)
        {
            if (im.Repl == 0 || im.W == 0 || im.H == 0) return 0;
            x %= im.W;
            y %= im.H;
            if (x < 0) x += im.W;
            if (y < 0) y += im.H;
        }
        return im.Px[y * im.W + x];
    }

    private static bool InRect(Draw9Rect r, int x, int y) =>
        x >= r.MinX && x < r.MaxX && y >= r.MinY && y < r.MaxY;

    private static uint Over(uint s, uint d)
    {
        int sa = (int)(s & 0xFF);
        int da = (int)(d & 0xFF);
        if (sa == 0) return d;
        if (sa == 255) return s;
        int oa = sa + da * (255 - sa) / 255;
        if (oa == 0) return 0;
        int sr = (int)((s >> 24) & 0xFF);
        int sg = (int)((s >> 16) & 0xFF);
        int sb = (int)((s >> 8) & 0xFF);
        int dr = (int)((d >> 24) & 0xFF);
        int dg = (int)((d >> 16) & 0xFF);
        int db = (int)((d >> 8) & 0xFF);
        sr = (sr * sa + dr * da * (255 - sa) / 255) / oa;
        sg = (sg * sa + dg * da * (255 - sa) / 255) / oa;
        sb = (sb * sa + db * da * (255 - sa) / 255) / oa;
        return ((uint)sr << 24) | ((uint)sg << 16) | ((uint)sb << 8) | (uint)oa;
    }

    private static uint Compose(Draw9Op op, uint s, uint d, int maskAlpha)
    {
        if (maskAlpha <= 0) return d;
        int sa = (int)(s & 0xFF) * maskAlpha / 255;
        s = (s & 0xFFFFFF00u) | (uint)sa;
        return op switch
        {
            Draw9Op.D => d,
            Draw9Op.Clear => 0,
            Draw9Op.S => sa == 255 ? s : Over(s, d),
            _ => Over(s, d),
        };
    }

    private static void PutPx(Image? im, int x, int y, uint s, int maskAlpha,
        Draw9Op op)
    {
        if (im?.Px is null) return;
        if (!InRect(im.Clip, x, y)) return;
        if (x < 0 || y < 0 || x >= im.W || y >= im.H) return;
        uint old = im.Px[y * im.W + x];
        uint px = Compose(op, s, old, maskAlpha);
        if (px == old) return;
        im.Px[y * im.W + x] = px;
        im.Damage(x, y, x + 1, y + 1);
    }

    public override int ImageAlloc(uint id, uint screenId, int refresh, uint chan,
        int repl, Draw9Rect r, Draw9Rect clip, uint color)
    {
        if (id >= MaxImages) return -1;
        int w = r.MaxX - r.MinX;
        int h = r.MaxY - r.MinY;
        if (w <= 0 || h <= 0) return -1;
        var im = _images[id];
        im.Px = null;
        im.Glyphs = null;
        im.Used = false;
        im.W = w;
        im.H = h;
        im.Px = new uint[w * h];
        Array.Fill(im.Px, color);
        im.Damaged = false;
        im.Damage(0, 0, w, h);
        if (id == 0) _gen++;
        im.R = r;
        im.Clip = clip.MaxX <= clip.MinX || clip.MaxY <= clip.MinY ? r : clip;
        // A 1x1 solid colour is a paint source: the game's draw9 dialect
        // sends repl=0 but still expects every sample of it to return the
        // pixel.  Keep the flag for larger images.
        im.Repl = w == 1 && h == 1 ? 1 : repl;
        im.Chan = chan;
        im.Used = true;
        im.IsFont = false;
        im.NChars = 0;
        im.Ascent = 0;
        return 0;
    }

    public override int ImageFree(uint id)
    {
        if (id >= MaxImages) return -1;
        var im = _images[id];
        im.Px = null;
        im.Glyphs = null;
        im.Used = false;
        return 0;
    }

    public override int ImageClip(uint id, int repl, Draw9Rect clip)
    {
        var im = ImageAt(id);
        if (im is null) return -1;
        im.Clip = clip;
        im.Repl = repl;
        return 0;
    }

    public override int ImageInfo(uint id, out Draw9Rect r, out uint chan)
    {
        var im = ImageAt(id);
        if (im is null)
        {
            r = default;
            chan = 0;
            return -1;
        }
        r = im.R;
        chan = im.Chan;
        return 0;
    }

    public override int ImageWrite(uint id, Draw9Rect r, ReadOnlySpan<byte> data)
    {
        var im = ImageAt(id);
        if (im?.Px is null) return -1;
        if (r.MinX < 0 || r.MinY < 0 || r.MaxX > im.W || r.MaxY > im.H) return -1;
        int w = r.MaxX - r.MinX;
        int h = r.MaxY - r.MinY;
        if (w < 0 || h < 0 || data.Length != w * h * 4) return -1;
        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            int o = (y * w + x) * 4;
            im.Px[(r.MinY + y) * im.W + r.MinX + x] =
                ((uint)data[o] << 24) | ((uint)data[o + 1] << 16) |
                ((uint)data[o + 2] << 8) | data[o + 3];
        }
        im.Damage(r.MinX, r.MinY, r.MaxX, r.MaxY);
        return 0;
    }

    public override int ImageRead(uint id, Draw9Rect r, Span<byte> data)
    {
        var im = ImageAt(id);
        if (im?.Px is null) return -1;
        if (r.MinX < 0 || r.MinY < 0 || r.MaxX > im.W || r.MaxY > im.H) return -1;
        int w = r.MaxX - r.MinX;
        int h = r.MaxY - r.MinY;
        if (w < 0 || h < 0 || data.Length != w * h * 4) return -1;
        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            uint v = im.Px[(r.MinY + y) * im.W + r.MinX + x];
            int o = (y * w + x) * 4;
            data[o] = (byte)(v >> 24);
            data[o + 1] = (byte)(v >> 16);
            data[o + 2] = (byte)(v >> 8);
            data[o + 3] = (byte)v;
        }
        return 0;
    }

    public override int Screen(uint id, uint imageId, uint fillId, int publicWindow) => 0;

    public override int Draw(uint dstId, uint srcId, uint maskId, Draw9Rect r,
        Draw9Point sp, Draw9Point mp, Draw9Op op)
    {
        var dst = ImageAt(dstId);
        var src = ImageAt(srcId);
        var mask = maskId == 0 ? null : ImageAt(maskId);
        if (dst is null || src is null || (maskId != 0 && mask is null)) return -1;
        if (r.MaxX < r.MinX || r.MaxY < r.MinY) return 0;
        int minx = Math.Max(Math.Max(r.MinX, dst.Clip.MinX), 0);
        int miny = Math.Max(Math.Max(r.MinY, dst.Clip.MinY), 0);
        int maxx = Math.Min(Math.Min(r.MaxX, dst.Clip.MaxX), dst.W);
        int maxy = Math.Min(Math.Min(r.MaxY, dst.Clip.MaxY), dst.H);
        if (maxx <= minx || maxy <= miny) return 0;

        uint[]? tmp = null;
        int tw = 0, th = 0;
        if (ReferenceEquals(dst, src))
        {
            tw = maxx - minx;
            th = maxy - miny;
            tmp = new uint[tw * th];
            for (int y = 0; y < th; y++)
            for (int x = 0; x < tw; x++)
                tmp[y * tw + x] = GetPx(src, sp.X + x, sp.Y + y);
        }

        // Solid fills (the bulk of the UI: backgrounds, panels, bars) do
        // not need a source sample and a blend per pixel.
        if (mask is null && !ReferenceEquals(dst, src) &&
            src.W == 1 && src.H == 1 && dst.Px is not null)
        {
            uint s = GetPx(src, sp.X, sp.Y);
            int alpha = (int)(s & 0xFF);
            if (op == Draw9Op.Clear)
                s = 0;
            else if (op == Draw9Op.D)
                return 0;
            if (op == Draw9Op.Clear || alpha == 255)
            {
                int w = maxx - minx;
                for (int y = miny; y < maxy; y++)
                    Array.Fill(dst.Px, s, y * dst.W + minx, w);
                dst.Damage(minx, miny, maxx, maxy);
                return 0;
            }
            if (alpha == 0) return 0;
        }

        for (int y = miny; y < maxy; y++)
        for (int x = minx; x < maxx; x++)
        {
            uint s = tmp is not null
                ? tmp[(y - miny) * tw + (x - minx)]
                : GetPx(src, sp.X + (x - minx), sp.Y + (y - miny));
            int ma = 255;
            if (mask is not null)
                ma = (int)(GetPx(mask, mp.X + (x - minx), mp.Y + (y - miny)) & 0xFF);
            PutPx(dst, x, y, s, ma, op);
        }
        return 0;
    }

    public override int Line(uint dstId, Draw9Point p0, Draw9Point p1,
        uint end0, uint end1, uint radius, uint srcId, Draw9Point sp, Draw9Op op)
    {
        var dst = ImageAt(dstId);
        var src = ImageAt(srcId);
        if (dst is null || src is null) return -1;
        int rad = (int)radius;
        if (rad < 0) return -1;
        if (rad > 64) rad = 64;
        uint col = GetPx(src, sp.X, sp.Y);
        int dx = Math.Abs(p1.X - p0.X);
        int dy = Math.Abs(p1.Y - p0.Y);
        int sx = p0.X < p1.X ? 1 : -1;
        int sy = p0.Y < p1.Y ? 1 : -1;
        int err = dx - dy;
        for (;;)
        {
            for (int j = -rad; j <= rad; j++)
            for (int i = -rad; i <= rad; i++)
                PutPx(dst, p0.X + i, p0.Y + j, col, 255, op);
            if (p0.X == p1.X && p0.Y == p1.Y) break;
            int e2 = 2 * err;
            if (e2 > -dy) { err -= dy; p0 = p0 with { X = p0.X + sx }; }
            if (e2 < dx) { err += dx; p0 = p0 with { Y = p0.Y + sy }; }
        }
        return 0;
    }

    public override int Poly(uint dstId, ReadOnlySpan<Draw9Point> pts,
        uint end0, uint end1, uint radius, uint srcId, Draw9Point sp, Draw9Op op)
    {
        if (pts.Length < 2) return 0;
        for (int i = 0; i + 1 < pts.Length; i++)
            if (Line(dstId, pts[i], pts[i + 1], end0, end1, radius, srcId, sp, op) < 0)
                return -1;
        return 0;
    }

    private readonly record struct Edge(int X1, int Y1, int X2, int Y2);
    private readonly record struct Cross(int X, int Dir);

    public override int FillPoly(uint dstId, ReadOnlySpan<Draw9Point> pts,
        uint wind, uint srcId, Draw9Point sp, Draw9Op op)
    {
        var dst = ImageAt(dstId);
        var src = ImageAt(srcId);
        if (dst is null || src is null) return -1;
        if (pts.Length < 3) return 0;
        var edges = new List<Edge>(pts.Length);
        int miny = pts[0].Y;
        int maxy = pts[0].Y;
        for (int i = 0; i < pts.Length; i++)
        {
            var a = pts[i];
            var b = pts[(i + 1) % pts.Length];
            miny = Math.Min(miny, a.Y);
            maxy = Math.Max(maxy, a.Y);
            if (a.Y == b.Y) continue;
            edges.Add(new Edge(a.X, a.Y, b.X, b.Y));
        }
        miny = Math.Max(miny, dst.Clip.MinY);
        maxy = Math.Min(maxy, dst.Clip.MaxY);
        bool evenOdd = wind == 1;
        var xs = new List<Cross>(edges.Count);
        for (int y = miny; y < maxy; y++)
        {
            xs.Clear();
            foreach (var e in edges)
            {
                int ymin = Math.Min(e.Y1, e.Y2);
                int ymax = Math.Max(e.Y1, e.Y2);
                if (y < ymin || y >= ymax) continue;
                int x = e.X1 + (int)((long)(y - e.Y1) * (e.X2 - e.X1) / (e.Y2 - e.Y1));
                xs.Add(new Cross(x, e.Y2 > e.Y1 ? 1 : -1));
            }
            if (xs.Count < 2) continue;
            xs.Sort((a, b) => a.X.CompareTo(b.X));
            if (evenOdd)
            {
                for (int i = 0; i + 1 < xs.Count; i += 2)
                    FillSpan(dst, src, sp, op, y, xs[i].X, xs[i + 1].X);
            }
            else
            {
                int count = 0;
                for (int i = 0; i + 1 < xs.Count; i++)
                {
                    count += xs[i].Dir;
                    if (count == 0) continue;
                    FillSpan(dst, src, sp, op, y, xs[i].X, xs[i + 1].X);
                }
            }
        }
        return 0;
    }

    private static void FillSpan(Image dst, Image src, Draw9Point sp, Draw9Op op,
        int y, int x0, int x1)
    {
        if (x0 < dst.Clip.MinX) x0 = dst.Clip.MinX;
        if (x1 > dst.Clip.MaxX) x1 = dst.Clip.MaxX;
        for (int x = x0; x < x1; x++)
            PutPx(dst, x, y, GetPx(src, sp.X + x, sp.Y + y), 255, op);
    }

    public override int Ellipse(uint dstId, uint srcId, Draw9Point center,
        uint a, uint b, uint thick, Draw9Point sp, uint alpha, uint phi, Draw9Op op)
    {
        var dst = ImageAt(dstId);
        var src = ImageAt(srcId);
        if (dst is null || src is null) return -1;
        if (a == 0 || b == 0) return 0;
        long aa = (long)a * a;
        long bb = (long)b * b;
        long rr = aa * bb;
        for (int y = center.Y - (int)b; y <= center.Y + (int)b; y++)
        for (int x = center.X - (int)a; x <= center.X + (int)a; x++)
        {
            long dx = x - center.X;
            long dy = y - center.Y;
            long f = dx * dx * bb + dy * dy * aa;
            if (thick == 0)
            {
                if (f <= rr)
                    PutPx(dst, x, y, GetPx(src, sp.X + x, sp.Y + y), 255, op);
            }
            else
            {
                long ia = (long)a - thick;
                long ib = (long)b - thick;
                long inner = ia > 0 && ib > 0 ? ia * ia * ib * ib : -1;
                if (f <= rr && (inner < 0 ||
                    dx * dx * ib * ib + dy * dy * ia * ia > inner))
                    PutPx(dst, x, y, GetPx(src, sp.X + x, sp.Y + y), 255, op);
            }
        }
        return 0;
    }

    private static uint FontPixel(FontInfo f, int x, int y) =>
        x < 0 || y < 0 || x >= f.W || y >= f.H ? 0 : f.Px[y * f.W + x];

    private static void FontPut(FontInfo f, int x, int y, uint value)
    {
        if (x >= 0 && y >= 0 && x < f.W && y < f.H) f.Px[y * f.W + x] = value;
    }

    private static void GrowFont(FontInfo f, int maxX, int maxY)
    {
        if (maxX <= f.W && maxY <= f.H) return;
        int w = Math.Max(f.W, maxX);
        int h = Math.Max(f.H, maxY);
        var px = new uint[w * h];
        for (int y = 0; y < f.H; y++)
            Array.Copy(f.Px, y * f.W, px, y * w, f.W);
        f.Px = px;
        f.W = w;
        f.H = h;
    }

    public override int FontInit(uint id, uint nchars, int ascent)
    {
        if (nchars == 0 || nchars > 4096) return -1;
        var font = new FontInfo
        {
            W = 1536,
            H = 32,
            Px = new uint[1536 * 32],
            Glyphs = new Glyph[nchars],
            NChars = (int)nchars,
            Ascent = ascent,
        };
        for (int i = 0; i < font.Glyphs.Length; i++) font.Glyphs[i] = new Glyph();
        _fonts[id] = font;
        return 0;
    }

    public override int FontChar(uint id, uint srcId, int index, Draw9Rect r,
        Draw9Point p, int left, int width)
    {
        if (!_fonts.TryGetValue(id, out var font) || index < 0 || index >= 4096)
            return -1;
        var src = ImageAt(srcId);
        if (src is null) return -1;
        if (r.MaxX < r.MinX || r.MaxY < r.MinY) return 0;
        if (index >= font.NChars)
        {
            // Vaultfall declares nchars=95 but addresses glyphs by code point
            // (32..126); the reference target's bounds check rejects that.
            var grown = new Glyph[index + 1];
            Array.Copy(font.Glyphs, grown, font.Glyphs.Length);
            for (int i = font.NChars; i < grown.Length; i++) grown[i] = new Glyph();
            font.Glyphs = grown;
            font.NChars = grown.Length;
        }
        GrowFont(font, r.MaxX, r.MaxY);
        // Draw9mem treats r as the destination cell and p as the atlas
        // origin.  Vaultfall instead puts the atlas cell in r and sends
        // p=(0,0); in that dialect r is both source and destination.
        bool sourceIsCell = p.X == 0 && p.Y == 0;
        for (int y = r.MinY; y < r.MaxY; y++)
        for (int x = r.MinX; x < r.MaxX; x++)
            FontPut(font, x, y, GetPx(src,
                sourceIsCell ? x : p.X + (x - r.MinX),
                sourceIsCell ? y : p.Y + (y - r.MinY)));
        var glyph = font.Glyphs[index];
        glyph.R = r;
        glyph.P = p;
        glyph.Left = left;
        glyph.Width = width;
        glyph.Valid = true;
        return 0;
    }

    /// <summary>Bounding box the glyphs of a string can touch, in target space.</summary>
    public Draw9Rect StringBounds(uint fontId, Draw9Point p, ReadOnlySpan<ushort> idx)
    {
        if (!_fonts.TryGetValue(fontId, out var font))
            return new Draw9Rect(p.X, p.Y, p.X, p.Y);
        int x0 = int.MaxValue, y0 = int.MaxValue;
        int x1 = int.MinValue, y1 = int.MinValue;
        for (int i = 0; i < idx.Length; i++)
        {
            int ci = idx[i];
            if (ci < 0 || ci >= font.NChars) continue;
            var fc = font.Glyphs[ci];
            if (!fc.Valid) continue;
            int gw = fc.R.MaxX - fc.R.MinX;
            int gh = fc.R.MaxY - fc.R.MinY;
            if (gw > 0 && gh > 0)
            {
                int dx0 = p.X + fc.Left;
                int dy0 = p.Y - font.Ascent + fc.R.MinY;
                x0 = Math.Min(x0, dx0);
                y0 = Math.Min(y0, dy0);
                x1 = Math.Max(x1, dx0 + gw);
                y1 = Math.Max(y1, dy0 + gh);
            }
            p = p with { X = p.X + fc.Width };
        }
        if (x1 <= x0) return new Draw9Rect(p.X, p.Y, p.X, p.Y);
        return new Draw9Rect(x0, y0, x1, y1);
    }

    public override int String(uint dstId, uint srcId, uint fontId, Draw9Point p,
        Draw9Rect clip, Draw9Point sp, ReadOnlySpan<ushort> idx, uint bgid,
        Draw9Point bgpt)
    {
        var dst = ImageAt(dstId);
        var src = ImageAt(srcId);
        if (!_fonts.TryGetValue(fontId, out var font)) return -1;
        bool solidSrc = src is { W: 1, H: 1 };
        var bg = bgid == 0 ? null : ImageAt(bgid);
        if (dst is null || src is null) return -1;
        if (bgid != 0 && bg is null) return -1;
        for (int i = 0; i < idx.Length; i++)
        {
            int ci = idx[i];
            if (ci < 0 || ci >= font.NChars) continue;
            var fc = font.Glyphs[ci];
            if (!fc.Valid) continue;
            int gw = fc.R.MaxX - fc.R.MinX;
            int gh = fc.R.MaxY - fc.R.MinY;
            int dx0 = p.X + fc.Left;
            int dy0 = p.Y - font.Ascent + fc.R.MinY;
            if (bg is not null)
                for (int gy = 0; gy < gh; gy++)
                for (int gx = 0; gx < gw; gx++)
                    PutPx(dst, dx0 + gx, dy0 + gy,
                        GetPx(bg, bgpt.X + gx, bgpt.Y + gy), 255, Draw9Op.SoverD);
            for (int gy = 0; gy < gh; gy++)
            for (int gx = 0; gx < gw; gx++)
            {
                uint glyph = FontPixel(font, fc.R.MinX + gx, fc.R.MinY + gy);
                int ma = (int)(glyph & 0xFF);
                // Vaultfall's text() passes src=0; its dialect means "paint
                // with the glyph colour" rather than sampling the screen.
                uint s = solidSrc
                    ? GetPx(src!, 0, 0)
                    : srcId == 0
                        ? glyph
                        : GetPx(src, sp.X + fc.Left + gx, sp.Y + fc.R.MinY + gy);
                PutPx(dst, dx0 + gx, dy0 + gy, s, ma, Draw9Op.SoverD);
            }
            p = p with { X = p.X + fc.Width };
        }
        return 0;
    }

    public override int Top(int top, ReadOnlySpan<uint> ids) => 0;

    public override int Visible()
    {
        Dirty = true;
        return 0;
    }

    public uint[]? Pixels(uint id, out int w, out int h)
    {
        var im = ImageAt(id);
        if (im?.Px is null)
        {
            w = h = 0;
            return null;
        }
        w = im.W;
        h = im.H;
        return im.Px;
    }

    public uint Pixel(uint id, int x, int y)
    {
        var im = ImageAt(id);
        if (im?.Px is null || x < 0 || y < 0 || x >= im.W || y >= im.H) return 0;
        return im.Px[y * im.W + x];
    }
}
