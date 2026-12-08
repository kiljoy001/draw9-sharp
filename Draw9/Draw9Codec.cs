using System.Buffers.Binary;

namespace Draw9;

/// <summary>
/// The draw9 wire codec: one stream of little-endian Plan 9 dev/draw
/// messages, with a target callback per command.
/// </summary>
public static class Draw9Codec
{
    private static bool Need(int off, int n, int len) =>
        off >= 0 && n >= 0 && off <= len - n;

    private static byte Rd8(ReadOnlySpan<byte> p) => p[0];

    private static ushort Rd16(ReadOnlySpan<byte> p) =>
        (ushort)(p[0] | (p[1] << 8));

    private static uint Rd32(ReadOnlySpan<byte> p) =>
        BinaryPrimitives.ReadUInt32LittleEndian(p);

    private static int Rdi32(ReadOnlySpan<byte> p) =>
        BinaryPrimitives.ReadInt32LittleEndian(p);

    private static Draw9Point RdPoint(ReadOnlySpan<byte> p) =>
        new(Rdi32(p), Rdi32(p[4..]));

    private static Draw9Rect RdRect(ReadOnlySpan<byte> p) =>
        new(Rdi32(p), Rdi32(p[4..]), Rdi32(p[8..]), Rdi32(p[12..]));

    private static int RdCoord(ReadOnlySpan<byte> buf, ref int off, int len,
        int oldValue, out int value)
    {
        value = 0;
        if (off >= len) return -1;
        int b = buf[off++];
        int x = b & 0x7F;
        if ((b & 0x80) != 0)
        {
            if (off + 1 >= len) return -1;
            x |= buf[off++] << 7;
            x |= buf[off++] << 15;
            if ((x & (1 << 22)) != 0) x |= ~0x7FFFFF;
        }
        else
        {
            if ((b & 0x40) != 0) x |= ~0x7F;
            x += oldValue;
        }

        value = x;
        return 0;
    }

    private static int Fail(int start, string message, ref string? error)
    {
        error = message;
        return -start - 1;
    }

    /// <summary>
    /// Execute one stream.  Returns 0 on success, or -(offset)-1 for the
    /// command that failed; <paramref name="error"/> names the reason.
    /// </summary>
    public static int Execute(Draw9Connection? c, ReadOnlySpan<byte> buf,
        out string? error)
    {
        error = null;
        if (c is null)
        {
            error = "bad argument";
            return -1;
        }

        int off = 0;
        int len = buf.Length;
        while (off < len)
        {
            int start = off;
            Draw9Command command = (Draw9Command)buf[off++];
            switch (command)
            {
                case Draw9Command.Op:
                    if (!Need(off, 1, len))
                        return Fail(start, "truncated O", ref error);
                    c.Op = (Draw9Op)Rd8(buf[off..]);
                    off += 1;
                    break;

                case Draw9Command.Alloc:
                {
                    if (!Need(off, 50, len))
                        return Fail(start, "truncated b", ref error);
                    uint id = Rd32(buf[off..]);
                    uint screenId = Rd32(buf[(off + 4)..]);
                    int refresh = Rd8(buf[(off + 8)..]);
                    uint chan = Rd32(buf[(off + 9)..]);
                    int repl = Rd8(buf[(off + 13)..]);
                    Draw9Rect r = RdRect(buf[(off + 14)..]);
                    Draw9Rect clip = RdRect(buf[(off + 30)..]);
                    uint color = Rd32(buf[(off + 46)..]);
                    off += 50;
                    if (c.Target.ImageAlloc(id, screenId, refresh, chan, repl,
                        r, clip, color) < 0)
                        return Fail(start, "target failed", ref error);
                    break;
                }

                case Draw9Command.Screen:
                {
                    if (!Need(off, 13, len))
                        return Fail(start, "truncated A", ref error);
                    uint id = Rd32(buf[off..]);
                    uint imageId = Rd32(buf[(off + 4)..]);
                    uint fillId = Rd32(buf[(off + 8)..]);
                    int publicWindow = Rd8(buf[(off + 12)..]);
                    off += 13;
                    if (c.Target.Screen(id, imageId, fillId, publicWindow) < 0)
                        return Fail(start, "target failed", ref error);
                    break;
                }

                case Draw9Command.Free:
                {
                    if (!Need(off, 4, len))
                        return Fail(start, "truncated f", ref error);
                    uint id = Rd32(buf[off..]);
                    off += 4;
                    if (c.Target.ImageFree(id) < 0)
                        return Fail(start, "target failed", ref error);
                    break;
                }

                case Draw9Command.Clip:
                {
                    if (!Need(off, 21, len))
                        return Fail(start, "truncated c", ref error);
                    uint id = Rd32(buf[off..]);
                    int repl = Rd8(buf[(off + 4)..]);
                    Draw9Rect clip = RdRect(buf[(off + 5)..]);
                    off += 21;
                    if (c.Target.ImageClip(id, repl, clip) < 0)
                        return Fail(start, "target failed", ref error);
                    break;
                }

                case Draw9Command.Draw:
                {
                    if (!Need(off, 44, len))
                        return Fail(start, "truncated d", ref error);
                    uint dst = Rd32(buf[off..]);
                    uint src = Rd32(buf[(off + 4)..]);
                    uint mask = Rd32(buf[(off + 8)..]);
                    Draw9Rect r = RdRect(buf[(off + 12)..]);
                    Draw9Point sp = RdPoint(buf[(off + 28)..]);
                    Draw9Point mp = RdPoint(buf[(off + 36)..]);
                    off += 44;
                    if (c.Target.Draw(dst, src, mask, r, sp, mp, c.Op) < 0)
                        return Fail(start, "target failed", ref error);
                    c.Op = Draw9Op.SoverD;
                    break;
                }

                case Draw9Command.Line:
                {
                    if (!Need(off, 44, len))
                        return Fail(start, "truncated L", ref error);
                    uint dst = Rd32(buf[off..]);
                    Draw9Point p0 = RdPoint(buf[(off + 4)..]);
                    Draw9Point p1 = RdPoint(buf[(off + 12)..]);
                    uint end0 = Rd32(buf[(off + 20)..]);
                    uint end1 = Rd32(buf[(off + 24)..]);
                    uint radius = Rd32(buf[(off + 28)..]);
                    uint src = Rd32(buf[(off + 32)..]);
                    Draw9Point sp = RdPoint(buf[(off + 36)..]);
                    off += 44;
                    if (c.Target.Line(dst, p0, p1, end0, end1, radius, src, sp,
                        c.Op) < 0)
                        return Fail(start, "target failed", ref error);
                    c.Op = Draw9Op.SoverD;
                    break;
                }

                case Draw9Command.Poly:
                case Draw9Command.FillPoly:
                {
                    if (!Need(off, 38, len))
                        return Fail(start, "truncated polygon", ref error);
                    uint dst = Rd32(buf[off..]);
                    int n = Rd16(buf[(off + 4)..]);
                    uint end0 = Rd32(buf[(off + 6)..]);
                    uint end1 = Rd32(buf[(off + 10)..]);
                    uint radius = command == Draw9Command.Poly
                        ? Rd32(buf[(off + 14)..])
                        : 0;
                    uint src = Rd32(buf[(off + 18)..]);
                    Draw9Point sp = RdPoint(buf[(off + 22)..]);
                    Draw9Point first = RdPoint(buf[(off + 30)..]);
                    off += 38;

                    int npts = n + 1;
                    if (npts < 1 || npts > 65536)
                        return Fail(start, "bad polygon count", ref error);
                    var pts = new Draw9Point[npts];
                    pts[0] = first;
                    for (int i = 1; i < npts; i++)
                    {
                        if (RdCoord(buf, ref off, len, pts[i - 1].X, out int x) < 0 ||
                            RdCoord(buf, ref off, len, pts[i - 1].Y, out int y) < 0)
                            return Fail(start, "truncated polygon points", ref error);
                        pts[i] = new Draw9Point(x, y);
                    }

                    int rc = command == Draw9Command.Poly
                        ? c.Target.Poly(dst, pts, end0, end1, radius, src, sp, c.Op)
                        : c.Target.FillPoly(dst, pts, end0, src, sp, c.Op);
                    if (rc < 0)
                        return Fail(start, "target failed", ref error);
                    c.Op = Draw9Op.SoverD;
                    break;
                }

                case Draw9Command.Ellipse:
                {
                    if (!Need(off, 44, len))
                        return Fail(start, "truncated e", ref error);
                    uint dst = Rd32(buf[off..]);
                    uint src = Rd32(buf[(off + 4)..]);
                    Draw9Point center = RdPoint(buf[(off + 8)..]);
                    uint a = Rd32(buf[(off + 16)..]);
                    uint b = Rd32(buf[(off + 20)..]);
                    uint thick = Rd32(buf[(off + 24)..]);
                    Draw9Point sp = RdPoint(buf[(off + 28)..]);
                    uint alpha = Rd32(buf[(off + 36)..]);
                    uint phi = Rd32(buf[(off + 40)..]);
                    off += 44;
                    if (c.Target.Ellipse(dst, src, center, a, b, thick, sp,
                        alpha, phi, c.Op) < 0)
                        return Fail(start, "target failed", ref error);
                    c.Op = Draw9Op.SoverD;
                    break;
                }

                case Draw9Command.Font:
                {
                    if (!Need(off, 9, len))
                        return Fail(start, "truncated i", ref error);
                    uint id = Rd32(buf[off..]);
                    uint nchars = Rd32(buf[(off + 4)..]);
                    int ascent = Rd8(buf[(off + 8)..]);
                    off += 9;
                    if (c.Target.FontInit(id, nchars, ascent) < 0)
                        return Fail(start, "target failed", ref error);
                    break;
                }

                case Draw9Command.FontChar:
                {
                    if (!Need(off, 36, len))
                        return Fail(start, "truncated l", ref error);
                    uint id = Rd32(buf[off..]);
                    uint src = Rd32(buf[(off + 4)..]);
                    int index = Rd16(buf[(off + 8)..]);
                    Draw9Rect r = RdRect(buf[(off + 10)..]);
                    Draw9Point p = RdPoint(buf[(off + 26)..]);
                    int left = (sbyte)Rd8(buf[(off + 34)..]);
                    int width = (sbyte)Rd8(buf[(off + 35)..]);
                    off += 36;
                    if (c.Target.FontChar(id, src, index, r, p, left, width) < 0)
                        return Fail(start, "target failed", ref error);
                    break;
                }

                case Draw9Command.String:
                case Draw9Command.StringBg:
                {
                    int extra = command == Draw9Command.StringBg ? 12 : 0;
                    if (!Need(off, 46 + extra, len))
                        return Fail(start, "truncated string", ref error);
                    uint dst = Rd32(buf[off..]);
                    uint src = Rd32(buf[(off + 4)..]);
                    uint font = Rd32(buf[(off + 8)..]);
                    Draw9Point p = RdPoint(buf[(off + 12)..]);
                    Draw9Rect clip = RdRect(buf[(off + 20)..]);
                    Draw9Point sp = RdPoint(buf[(off + 36)..]);
                    int n = Rd16(buf[(off + 44)..]);
                    if (!Need(off + 46, extra + n * 2, len))
                        return Fail(start, "truncated string indices", ref error);
                    uint bgid = 0;
                    Draw9Point bgpt = default;
                    if (command == Draw9Command.StringBg)
                    {
                        bgid = Rd32(buf[(off + 46)..]);
                        bgpt = RdPoint(buf[(off + 50)..]);
                    }

                    var idx = new ushort[n];
                    for (int i = 0; i < n; i++)
                        idx[i] = Rd16(buf[(off + 46 + extra + i * 2)..]);
                    off += 46 + extra + n * 2;
                    if (c.Target.String(dst, src, font, p, clip, sp, idx,
                        bgid, bgpt) < 0)
                        return Fail(start, "target failed", ref error);
                    c.Op = Draw9Op.SoverD;
                    break;
                }

                case Draw9Command.Top:
                {
                    if (!Need(off, 3, len))
                        return Fail(start, "truncated t", ref error);
                    int top = Rd8(buf[off..]);
                    int n = Rd16(buf[(off + 1)..]);
                    if (!Need(off + 3, n * 4, len))
                        return Fail(start, "truncated top ids", ref error);
                    var ids = new uint[n];
                    for (int i = 0; i < n; i++)
                        ids[i] = Rd32(buf[(off + 3 + i * 4)..]);
                    off += 3 + n * 4;
                    if (c.Target.Top(top, ids) < 0)
                        return Fail(start, "target failed", ref error);
                    break;
                }

                case Draw9Command.Visible:
                    if (c.Target.Visible() < 0)
                        return Fail(start, "target failed", ref error);
                    break;

                case Draw9Command.ImageWrite:
                case Draw9Command.ImageWriteLegacy:
                {
                    if (!Need(off, 20, len))
                        return Fail(start, "truncated y", ref error);
                    uint id = Rd32(buf[off..]);
                    Draw9Rect r = RdRect(buf[(off + 4)..]);
                    off += 20;
                    if (c.Target.ImageInfo(id, out _, out uint chan) < 0)
                        return Fail(start, "target failed", ref error);
                    if (chan != Draw9Constants.RGBA32)
                        return Fail(start, "unsupported channel", ref error);
                    if (r.MaxX < r.MinX || r.MaxY < r.MinY)
                        return Fail(start, "bad image rect", ref error);
                    int bpl = 4 * (r.MaxX - r.MinX);
                    if (bpl != 0 && r.MaxY - r.MinY > int.MaxValue / bpl)
                        return Fail(start, "image write too large", ref error);
                    int dlen = bpl * (r.MaxY - r.MinY);
                    if (!Need(off, dlen, len))
                        return Fail(start, "truncated y data", ref error);
                    if (c.Target.ImageWrite(id, r, buf.Slice(off, dlen)) < 0)
                        return Fail(start, "target failed", ref error);
                    off += dlen;
                    break;
                }

                case Draw9Command.ImageRead:
                {
                    if (!Need(off, 20, len))
                        return Fail(start, "truncated r", ref error);
                    uint id = Rd32(buf[off..]);
                    Draw9Rect r = RdRect(buf[(off + 4)..]);
                    off += 20;
                    if (c.Target.ImageInfo(id, out _, out uint chan) < 0)
                        return Fail(start, "target failed", ref error);
                    if (chan != Draw9Constants.RGBA32)
                        return Fail(start, "unsupported channel", ref error);
                    if (r.MaxX < r.MinX || r.MaxY < r.MinY)
                        return Fail(start, "bad image rect", ref error);
                    int bpl = 4 * (r.MaxX - r.MinX);
                    if (bpl != 0 && r.MaxY - r.MinY > int.MaxValue / bpl)
                        return Fail(start, "image read too large", ref error);
                    int dlen = bpl * (r.MaxY - r.MinY);
                    var data = new byte[dlen > 0 ? dlen : 1];
                    if (c.Target.ImageRead(id, r, data) < 0)
                        return Fail(start, "target failed", ref error);

                    var reply = new byte[21 + dlen];
                    reply[0] = (byte)Draw9Command.ReadReply;
                    BinaryPrimitives.WriteUInt32LittleEndian(reply.AsSpan(1), id);
                    WriteRect(reply.AsSpan(5), r);
                    data.AsSpan(0, dlen).CopyTo(reply.AsSpan(21));
                    if (c.Reply is null)
                        return Fail(start, "no reply transport", ref error);
                    if (c.Reply(reply) < 0)
                        return Fail(start, "reply failed", ref error);
                    break;
                }

                case Draw9Command.ImageWriteCompressed:
                    return Fail(start, "unsupported compressed image", ref error);

                default:
                    return Fail(start, "unknown command", ref error);
            }
        }

        return 0;
    }

    private static void WriteRect(Span<byte> p, Draw9Rect r)
    {
        BinaryPrimitives.WriteInt32LittleEndian(p, r.MinX);
        BinaryPrimitives.WriteInt32LittleEndian(p[4..], r.MinY);
        BinaryPrimitives.WriteInt32LittleEndian(p[8..], r.MaxX);
        BinaryPrimitives.WriteInt32LittleEndian(p[12..], r.MaxY);
    }

    // ------------------------------ encoder ------------------------------

    public static void EncodeOp(Draw9Buffer b, Draw9Op op)
    {
        b.PutByte((int)Draw9Command.Op);
        b.PutByte((int)op);
    }

    public static void EncodeAlloc(Draw9Buffer b, uint id, uint screenId,
        int refresh, uint chan, int repl, Draw9Rect r, Draw9Rect clip,
        uint color)
    {
        b.PutByte((int)Draw9Command.Alloc);
        b.PutUInt32(id);
        b.PutUInt32(screenId);
        b.PutByte(refresh);
        b.PutUInt32(chan);
        b.PutByte(repl);
        b.PutRect(r);
        b.PutRect(clip);
        b.PutUInt32(color);
    }

    public static void EncodeScreen(Draw9Buffer b, uint id, uint imageId,
        uint fillId, int publicWindow)
    {
        b.PutByte((int)Draw9Command.Screen);
        b.PutUInt32(id);
        b.PutUInt32(imageId);
        b.PutUInt32(fillId);
        b.PutByte(publicWindow);
    }

    public static void EncodeFree(Draw9Buffer b, uint id)
    {
        b.PutByte((int)Draw9Command.Free);
        b.PutUInt32(id);
    }

    public static void EncodeClip(Draw9Buffer b, uint id, int repl, Draw9Rect clip)
    {
        b.PutByte((int)Draw9Command.Clip);
        b.PutUInt32(id);
        b.PutByte(repl);
        b.PutRect(clip);
    }

    public static void EncodeWrite(Draw9Buffer b, uint id, Draw9Rect r,
        ReadOnlySpan<byte> data)
    {
        b.PutByte((int)Draw9Command.ImageWrite);
        b.PutUInt32(id);
        b.PutRect(r);
        b.Put(data);
    }

    public static void EncodeRead(Draw9Buffer b, uint id, Draw9Rect r)
    {
        b.PutByte((int)Draw9Command.ImageRead);
        b.PutUInt32(id);
        b.PutRect(r);
    }

    public static void EncodeDraw(Draw9Buffer b, uint dst, uint src, uint mask,
        Draw9Rect r, Draw9Point sp, Draw9Point mp)
    {
        b.PutByte((int)Draw9Command.Draw);
        b.PutUInt32(dst);
        b.PutUInt32(src);
        b.PutUInt32(mask);
        b.PutRect(r);
        b.PutPoint(sp);
        b.PutPoint(mp);
    }

    public static void EncodeLine(Draw9Buffer b, uint dst, Draw9Point p0,
        Draw9Point p1, uint end0, uint end1, uint radius, uint src, Draw9Point sp)
    {
        b.PutByte((int)Draw9Command.Line);
        b.PutUInt32(dst);
        b.PutPoint(p0);
        b.PutPoint(p1);
        b.PutUInt32(end0);
        b.PutUInt32(end1);
        b.PutUInt32(radius);
        b.PutUInt32(src);
        b.PutPoint(sp);
    }

    public static void EncodePoly(Draw9Buffer b, uint dst, ReadOnlySpan<Draw9Point> pts,
        uint end0, uint end1, uint radius, uint src, Draw9Point sp)
    {
        if (pts.Length <= 0) return;
        b.PutByte((int)Draw9Command.Poly);
        b.PutUInt32(dst);
        b.PutUInt16(pts.Length - 1);
        b.PutUInt32(end0);
        b.PutUInt32(end1);
        b.PutUInt32(radius);
        b.PutUInt32(src);
        b.PutPoint(sp);
        b.PutPoint(pts[0]);
        for (int i = 1; i < pts.Length; i++)
        {
            b.PutCoord(pts[i - 1].X, pts[i].X);
            b.PutCoord(pts[i - 1].Y, pts[i].Y);
        }
    }

    public static void EncodeFillPoly(Draw9Buffer b, uint dst,
        ReadOnlySpan<Draw9Point> pts, uint wind, uint src, Draw9Point sp)
    {
        if (pts.Length <= 0) return;
        b.PutByte((int)Draw9Command.FillPoly);
        b.PutUInt32(dst);
        b.PutUInt16(pts.Length - 1);
        b.PutUInt32(wind);
        b.PutUInt32(0);
        b.PutUInt32(0);
        b.PutUInt32(src);
        b.PutPoint(sp);
        b.PutPoint(pts[0]);
        for (int i = 1; i < pts.Length; i++)
        {
            b.PutCoord(pts[i - 1].X, pts[i].X);
            b.PutCoord(pts[i - 1].Y, pts[i].Y);
        }
    }

    public static void EncodeEllipse(Draw9Buffer b, uint dst, uint src,
        Draw9Point center, uint a, uint b_, uint thick, Draw9Point sp,
        uint alpha, uint phi)
    {
        b.PutByte((int)Draw9Command.Ellipse);
        b.PutUInt32(dst);
        b.PutUInt32(src);
        b.PutPoint(center);
        b.PutUInt32(a);
        b.PutUInt32(b_);
        b.PutUInt32(thick);
        b.PutPoint(sp);
        b.PutUInt32(alpha);
        b.PutUInt32(phi);
    }

    public static void EncodeFont(Draw9Buffer b, uint id, uint nchars, int ascent)
    {
        b.PutByte((int)Draw9Command.Font);
        b.PutUInt32(id);
        b.PutUInt32(nchars);
        b.PutByte(ascent);
    }

    public static void EncodeFontChar(Draw9Buffer b, uint id, uint src,
        int index, Draw9Rect r, Draw9Point p, int left, int width)
    {
        b.PutByte((int)Draw9Command.FontChar);
        b.PutUInt32(id);
        b.PutUInt32(src);
        b.PutUInt16(index);
        b.PutRect(r);
        b.PutPoint(p);
        b.PutByte(left);
        b.PutByte(width);
    }

    public static void EncodeString(Draw9Buffer b, uint dst, uint src,
        uint font, Draw9Point p, Draw9Rect clip, Draw9Point sp,
        ReadOnlySpan<ushort> idx)
    {
        b.PutByte((int)Draw9Command.String);
        b.PutUInt32(dst);
        b.PutUInt32(src);
        b.PutUInt32(font);
        b.PutPoint(p);
        b.PutRect(clip);
        b.PutPoint(sp);
        b.PutUInt16(idx.Length);
        foreach (ushort c in idx) b.PutUInt16(c);
    }

    public static void EncodeStringBg(Draw9Buffer b, uint dst, uint src,
        uint font, Draw9Point p, Draw9Rect clip, Draw9Point sp,
        ReadOnlySpan<ushort> idx, uint bgid, Draw9Point bgpt)
    {
        b.PutByte((int)Draw9Command.StringBg);
        b.PutUInt32(dst);
        b.PutUInt32(src);
        b.PutUInt32(font);
        b.PutPoint(p);
        b.PutRect(clip);
        b.PutPoint(sp);
        b.PutUInt16(idx.Length);
        b.PutUInt32(bgid);
        b.PutPoint(bgpt);
        foreach (ushort c in idx) b.PutUInt16(c);
    }

    public static void EncodeTop(Draw9Buffer b, int top, ReadOnlySpan<uint> ids)
    {
        b.PutByte((int)Draw9Command.Top);
        b.PutByte(top);
        b.PutUInt16(ids.Length);
        foreach (uint id in ids) b.PutUInt32(id);
    }

    public static void EncodeVisible(Draw9Buffer b) =>
        b.PutByte((int)Draw9Command.Visible);
}
