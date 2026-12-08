using Draw9;

namespace Draw9.Tests;

/// <summary>
/// A direct port of hellatablet/tests/draw9_test.c: the same 76 checks
/// over a recording target, including malformed input and drawop reset.
/// </summary>
public sealed class CharacterizationTests
{
    private enum Kind
    {
        None, Alloc, Free, Clip, ImageWrite, ImageRead, Screen,
        Draw, Line, Poly, FillPoly, Ellipse, Font, FontChar, String,
        Top, Visible,
    }

    private sealed class Rec : Draw9Target
    {
        public Kind Kind;
        public uint Id, ScreenId, Chan, Color;
        public int Refresh, Repl, Op;
        public Draw9Rect R, Clip;
        public uint Dst, Src, Mask;
        public Draw9Point P, Sp, Mp, Center, Bgpt;
        public uint End0, End1, Radius, A, B, Thick, Alpha, Phi;
        public int N;
        public Draw9Point[] Pts = new Draw9Point[64];
        public ushort[] Idx = new ushort[64];
        public uint[] Ids = new uint[16];
        public uint Bgid;
        public int Ascent;
        public byte[] Wdata = new byte[32];
        public int Wlen;
        public byte[] Rdata = new byte[64];
        public int Rlen;

        public override int ImageAlloc(uint id, uint screenId, int refresh, uint chan,
            int repl, Draw9Rect r, Draw9Rect clip, uint color)
        {
            Kind = Kind.Alloc; Id = id; ScreenId = screenId; Refresh = refresh;
            Chan = chan; Repl = repl; R = r; Clip = clip; Color = color;
            return 0;
        }

        public override int ImageFree(uint id)
        {
            Kind = Kind.Free; Id = id; return 0;
        }

        public override int ImageClip(uint id, int repl, Draw9Rect clip)
        {
            Kind = Kind.Clip; Id = id; Repl = repl; Clip = clip; return 0;
        }

        public override int ImageInfo(uint id, out Draw9Rect r, out uint chan)
        {
            r = new Draw9Rect(0, 0, 4, 4);
            chan = Draw9Constants.RGBA32;
            return 0;
        }

        public override int ImageWrite(uint id, Draw9Rect r, ReadOnlySpan<byte> data)
        {
            Kind = Kind.ImageWrite; Id = id; R = r;
            Wlen = Math.Min(data.Length, Wdata.Length);
            data[..Wlen].CopyTo(Wdata);
            return 0;
        }

        public override int ImageRead(uint id, Draw9Rect r, Span<byte> data)
        {
            Kind = Kind.ImageRead; Id = id; R = r;
            for (int i = 0; i < data.Length; i++) data[i] = (byte)(i + 1);
            return 0;
        }

        public override int Screen(uint id, uint imageId, uint fillId, int publicWindow)
        {
            Kind = Kind.Screen; Id = id; Dst = imageId; Src = fillId; Repl = publicWindow;
            return 0;
        }

        public override int Draw(uint dst, uint src, uint mask, Draw9Rect r,
            Draw9Point sp, Draw9Point mp, Draw9Op op)
        {
            Kind = Kind.Draw; Dst = dst; Src = src; Mask = mask; R = r;
            Sp = sp; Mp = mp; Op = (int)op;
            return 0;
        }

        public override int Line(uint dst, Draw9Point p0, Draw9Point p1,
            uint end0, uint end1, uint radius, uint src, Draw9Point sp, Draw9Op op)
        {
            Kind = Kind.Line; Dst = dst; P = p0; Center = p1; End0 = end0;
            End1 = end1; Radius = radius; Src = src; Sp = sp; Op = (int)op;
            return 0;
        }

        public override int Poly(uint dst, ReadOnlySpan<Draw9Point> pts,
            uint end0, uint end1, uint radius, uint src, Draw9Point sp, Draw9Op op)
        {
            Kind = Kind.Poly; Dst = dst; End0 = end0; End1 = end1;
            Radius = radius; Src = src; Sp = sp; Op = (int)op;
            N = Math.Min(pts.Length, 64);
            pts[..N].CopyTo(Pts);
            return 0;
        }

        public override int FillPoly(uint dst, ReadOnlySpan<Draw9Point> pts,
            uint wind, uint src, Draw9Point sp, Draw9Op op)
        {
            Kind = Kind.FillPoly; Dst = dst; End0 = wind; Src = src;
            Sp = sp; Op = (int)op;
            N = Math.Min(pts.Length, 64);
            pts[..N].CopyTo(Pts);
            return 0;
        }

        public override int Ellipse(uint dst, uint src, Draw9Point center,
            uint a, uint b, uint thick, Draw9Point sp, uint alpha, uint phi, Draw9Op op)
        {
            Kind = Kind.Ellipse; Dst = dst; Src = src; Center = center;
            A = a; B = b; Thick = thick; Sp = sp; Alpha = alpha; Phi = phi;
            Op = (int)op;
            return 0;
        }

        public override int FontInit(uint id, uint nchars, int ascent)
        {
            Kind = Kind.Font; Id = id; N = (int)nchars; Ascent = ascent; return 0;
        }

        public override int FontChar(uint id, uint src, int index, Draw9Rect r,
            Draw9Point p, int left, int width)
        {
            Kind = Kind.FontChar; Id = id; Src = src; N = index; R = r; P = p;
            End0 = unchecked((uint)left); End1 = unchecked((uint)width);
            return 0;
        }

        public override int String(uint dst, uint src, uint font, Draw9Point p,
            Draw9Rect clip, Draw9Point sp, ReadOnlySpan<ushort> idx, uint bgid,
            Draw9Point bgpt)
        {
            Kind = Kind.String; Dst = dst; Src = src; Id = font; P = p;
            Clip = clip; Sp = sp; Bgid = bgid; Bgpt = bgpt;
            N = Math.Min(idx.Length, 64);
            idx[..N].CopyTo(Idx);
            return 0;
        }

        public override int Top(int top, ReadOnlySpan<uint> ids)
        {
            Kind = Kind.Top; Repl = top; N = Math.Min(ids.Length, 16);
            ids[..N].CopyTo(Ids);
            return 0;
        }

        public override int Visible()
        {
            Kind = Kind.Visible; return 0;
        }
    }

    private static Draw9Rect R(int a, int b, int c, int d) => new(a, b, c, d);

    private static Draw9Point P(int x, int y) => new(x, y);

    private static int Exec(Draw9Buffer b, Rec rec, out string? error)
    {
        var c = new Draw9Connection(rec) { Reply = data =>
        {
            rec.Rlen = Math.Min(data.Length, rec.Rdata.Length);
            data.AsSpan(0, rec.Rlen).CopyTo(rec.Rdata);
            return 0;
        } };
        return Draw9Codec.Execute(c, b.ToArray(), out error);
    }

    [Fact]
    public void DrawOpAndReset()
    {
        var b = new Draw9Buffer();
        Draw9Codec.EncodeOp(b, Draw9Op.SxorD);
        Draw9Codec.EncodeDraw(b, 0, 1, 2, R(1, 2, 30, 40), P(3, 4), P(5, 6));
        var rec = new Rec();
        Assert.Equal(0, Exec(b, rec, out _));
        Assert.Equal(Kind.Draw, rec.Kind);
        Assert.Equal((int)Draw9Op.SxorD, rec.Op);
        Assert.Equal(0u, rec.Dst);
        Assert.Equal(1u, rec.Src);
        Assert.Equal(2u, rec.Mask);
        Assert.Equal(30, rec.R.MaxX);
        Assert.Equal(4, rec.Sp.Y);
        Assert.Equal(5, rec.Mp.X);

        b = new Draw9Buffer();
        Draw9Codec.EncodeDraw(b, 0, 1, 2, R(0, 0, 1, 1), P(0, 0), P(0, 0));
        rec = new Rec();
        Assert.Equal(0, Exec(b, rec, out _));
        Assert.Equal((int)Draw9Op.SoverD, rec.Op);
    }

    [Fact]
    public void AllocClipFree()
    {
        var b = new Draw9Buffer();
        Draw9Codec.EncodeAlloc(b, 7, 0, 0, Draw9Constants.RGBA32, 1,
            R(0, 0, 600, 1024), R(0, 0, 600, 1024), 0x11223344);
        Draw9Codec.EncodeClip(b, 7, 0, R(10, 20, 30, 40));
        Draw9Codec.EncodeFree(b, 7);
        var rec = new Rec();
        Assert.Equal(0, Exec(b, rec, out _));
        Assert.Equal(Kind.Free, rec.Kind);
        Assert.Equal(7u, rec.Id);

        b = new Draw9Buffer();
        Draw9Codec.EncodeAlloc(b, 7, 0, 0, Draw9Constants.RGBA32, 1,
            R(0, 0, 600, 1024), R(0, 0, 600, 1024), 0x11223344);
        rec = new Rec();
        Assert.Equal(0, Exec(b, rec, out _));
        Assert.Equal(Kind.Alloc, rec.Kind);
        Assert.Equal(Draw9Constants.RGBA32, rec.Chan);
        Assert.Equal(1, rec.Repl);
        Assert.Equal(1024, rec.R.MaxY);
        Assert.Equal(0x11223344u, rec.Color);
    }

    [Fact]
    public void Line()
    {
        var b = new Draw9Buffer();
        Draw9Codec.EncodeLine(b, 3, P(10, 20), P(30, 40),
            Draw9Constants.EndDisc, Draw9Constants.EndSquare, 5, 2, P(7, 8));
        var rec = new Rec();
        Assert.Equal(0, Exec(b, rec, out _));
        Assert.Equal(Kind.Line, rec.Kind);
        Assert.Equal(10, rec.P.X);
        Assert.Equal(40, rec.Center.Y);
        Assert.Equal(5u, rec.Radius);
        Assert.Equal(Draw9Constants.EndDisc, rec.End0);
    }

    [Fact]
    public void Poly()
    {
        var pts = new[] { P(0, 0), P(200, 0), P(200, 150), P(-50, 150) };
        var b = new Draw9Buffer();
        Draw9Codec.EncodePoly(b, 0, pts, 0, 0, 3, 1, P(0, 0));
        var rec = new Rec();
        Assert.Equal(0, Exec(b, rec, out _));
        Assert.Equal(Kind.Poly, rec.Kind);
        Assert.Equal(4, rec.N);
        Assert.Equal(200, rec.Pts[1].X);
        Assert.Equal(-50, rec.Pts[3].X);
        Assert.Equal(150, rec.Pts[3].Y);
    }

    [Fact]
    public void FillPoly()
    {
        var pts = new[] { P(1, 2), P(41, 2), P(41, 32) };
        var b = new Draw9Buffer();
        Draw9Codec.EncodeFillPoly(b, 4, pts, 1, 2, P(0, 0));
        var rec = new Rec();
        Assert.Equal(0, Exec(b, rec, out _));
        Assert.Equal(Kind.FillPoly, rec.Kind);
        Assert.Equal(3, rec.N);
        Assert.Equal(1u, rec.End0);
        Assert.Equal(41, rec.Pts[2].X);
    }

    [Fact]
    public void EllipseRecord()
    {
        var b = new Draw9Buffer();
        Draw9Codec.EncodeEllipse(b, 0, 1, P(50, 60), 20, 10, 2, P(0, 0), 255, 0);
        var rec = new Rec();
        Assert.Equal(0, Exec(b, rec, out _));
        Assert.Equal(Kind.Ellipse, rec.Kind);
        Assert.Equal(50, rec.Center.X);
        Assert.Equal(20u, rec.A);
        Assert.Equal(10u, rec.B);
    }

    [Fact]
    public void FontAndString()
    {
        var b = new Draw9Buffer();
        Draw9Codec.EncodeFontChar(b, 9, 1, 65, R(0, 0, 8, 12), P(0, 0), -2, 8);
        var rec = new Rec();
        Assert.Equal(0, Exec(b, rec, out _));
        Assert.Equal(Kind.FontChar, rec.Kind);
        Assert.Equal(-2, (int)rec.End0);

        var idx = new ushort[] { 65, 66, 67 };
        b = new Draw9Buffer();
        Draw9Codec.EncodeFont(b, 9, 128, 12);
        Draw9Codec.EncodeFontChar(b, 9, 1, 65, R(0, 0, 8, 12), P(0, 0), 0, 8);
        Draw9Codec.EncodeString(b, 0, 2, 9, P(10, 20), R(0, 0, 600, 1024),
            P(0, 0), idx);
        rec = new Rec();
        Assert.Equal(0, Exec(b, rec, out _));
        Assert.Equal(Kind.String, rec.Kind);
        Assert.Equal(9u, rec.Id);
        Assert.Equal(3, rec.N);
        Assert.Equal(65, rec.Idx[0]);
        Assert.Equal(67, rec.Idx[2]);
    }

    [Fact]
    public void TopAndVisible()
    {
        var ids = new uint[] { 3, 4 };
        var b = new Draw9Buffer();
        Draw9Codec.EncodeTop(b, 1, ids);
        Draw9Codec.EncodeVisible(b);
        var rec = new Rec();
        Assert.Equal(0, Exec(b, rec, out _));
        Assert.Equal(Kind.Visible, rec.Kind);

        b = new Draw9Buffer();
        Draw9Codec.EncodeTop(b, 1, ids);
        rec = new Rec();
        Assert.Equal(0, Exec(b, rec, out _));
        Assert.Equal(Kind.Top, rec.Kind);
        Assert.Equal(1, rec.Repl);
        Assert.Equal(2, rec.N);
        Assert.Equal(4u, rec.Ids[1]);
    }

    [Fact]
    public void ImageWrite()
    {
        var data = Enumerable.Range(1, 16).Select(i => (byte)i).ToArray();
        var b = new Draw9Buffer();
        Draw9Codec.EncodeWrite(b, 3, R(0, 0, 2, 2), data);
        var rec = new Rec();
        Assert.Equal(0, Exec(b, rec, out _));
        Assert.Equal(Kind.ImageWrite, rec.Kind);
        Assert.Equal(3u, rec.Id);
        Assert.Equal(2, rec.R.MaxX);
        Assert.Equal(16, rec.Wlen);
        Assert.Equal(1, rec.Wdata[0]);
        Assert.Equal(16, rec.Wdata[15]);
    }

    [Fact]
    public void ImageReadReply()
    {
        var b = new Draw9Buffer();
        Draw9Codec.EncodeRead(b, 3, R(0, 0, 2, 2));
        var rec = new Rec();
        Assert.Equal(0, Exec(b, rec, out _));
        Assert.Equal(Kind.ImageRead, rec.Kind);
        Assert.Equal(2, rec.R.MaxX);
        Assert.Equal(21 + 16, rec.Rlen);
        Assert.Equal((byte)Draw9Command.ReadReply, rec.Rdata[0]);
        Assert.Equal(1, rec.Rdata[21]);
        Assert.Equal(16, rec.Rdata[21 + 15]);
    }

    [Fact]
    public void MalformedInputIsRejected()
    {
        var rec = new Rec();
        var c = new Draw9Connection(rec);
        Assert.True(Draw9Codec.Execute(c, new byte[] { 0x99 }, out var error) < 0);
        Assert.NotNull(error);

        var b = new Draw9Buffer();
        Draw9Codec.EncodeDraw(b, 0, 1, 2, R(0, 0, 1, 1), P(0, 0), P(0, 0));
        var truncated = b.ToArray();
        Assert.True(Draw9Codec.Execute(new Draw9Connection(rec),
            truncated.AsSpan(0, truncated.Length - 1), out _) < 0);

        b = new Draw9Buffer();
        Draw9Codec.EncodeOp(b, Draw9Op.SoverD);
        Draw9Codec.EncodeDraw(b, 0, 1, 2, R(0, 0, 1, 1), P(0, 0), P(0, 0));
        Assert.Equal(0, Draw9Codec.Execute(new Draw9Connection(rec), b.ToArray(), out _));
    }

    [Fact]
    public void LegacyWriteCommandMatchesImageWrite()
    {
        var data = new byte[] { 1, 2, 3, 4 };
        var b = new Draw9Buffer();
        b.PutByte((int)Draw9Command.ImageWriteLegacy);
        b.PutUInt32(7);
        b.PutRect(R(0, 0, 1, 1));
        b.Put(data);
        var rec = new Rec();
        Assert.Equal(0, Exec(b, rec, out _));
        Assert.Equal(Kind.ImageWrite, rec.Kind);
        Assert.Equal(7u, rec.Id);
        Assert.Equal(4, rec.Wlen);
    }
}
