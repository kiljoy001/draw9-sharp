using System.Text;

namespace Draw9;

public delegate int Draw9ClientWrite(ReadOnlySpan<byte> data);

/// <summary>
/// Client side of draw9: batches messages, tracks font widths and
/// screen clipping, and flushes to a transport.  It knows nothing
/// about how the server stores images.
/// </summary>
public sealed class Draw9Client
{
    private sealed class ClientFont
    {
        public uint Id;
        public int Ascent;
        public int NChars;
        public int[] Width = [];
        public bool[] Valid = [];
    }

    private readonly Draw9ClientWrite _write;
    private readonly Draw9Buffer _out = new();
    private readonly List<ClientFont> _fonts = [];
    private readonly uint[] _palColor = new uint[64];
    private readonly bool[] _palSet = new bool[64];
    private Draw9Rect _clip;
    private bool _haveClip;

    public Draw9Client(Draw9ClientWrite write)
    {
        _write = write ?? throw new ArgumentNullException(nameof(write));
        Op = Draw9Op.SoverD;
    }

    public Draw9Op Op { get; private set; }

    public static int Hello(Draw9ClientWrite write, string name, int flags)
    {
        if (write is null) return -1;
        name ??= "";
        var bytes = Encoding.UTF8.GetBytes(name);
        int n = Math.Min(bytes.Length, 255);
        var buf = new byte[4 + n];
        buf[0] = (byte)'H';
        buf[1] = (byte)flags;
        buf[2] = (byte)(n & 0xFF);
        buf[3] = (byte)((n >> 8) & 0xFF);
        bytes.AsSpan(0, n).CopyTo(buf.AsSpan(4));
        return write(buf) < 0 ? -1 : 0;
    }

    public int Flush()
    {
        if (_out.Length == 0) return 0;
        var data = _out.ToArray();
        // Reset only after a successful write.
        if (_write(data) < 0) return -1;
        _out.Reset();
        return 0;
    }

    public int Alloc(uint id, Draw9Rect r, int repl, uint color)
    {
        if (id < 64 && r.Width == 1 && r.Height == 1)
        {
            if (_palSet[id] && _palColor[id] == color) return 0;
            _palColor[id] = color;
            _palSet[id] = true;
        }
        Draw9Codec.EncodeAlloc(_out, id, 0, 0, Draw9Constants.RGBA32, repl, r, r, color);
        return 0;
    }

    public int FreeImage(uint id)
    {
        Draw9Codec.EncodeFree(_out, id);
        return 0;
    }

    public int Clip(uint id, int repl, Draw9Rect clip)
    {
        if (id == 0)
        {
            _clip = clip;
            _haveClip = true;
        }
        Draw9Codec.EncodeClip(_out, id, repl, clip);
        return 0;
    }

    public int Write(uint id, Draw9Rect r, ReadOnlySpan<byte> data)
    {
        Draw9Codec.EncodeWrite(_out, id, r, data);
        return 0;
    }

    public int SetOp(Draw9Op op)
    {
        Op = op;
        Draw9Codec.EncodeOp(_out, op);
        return 0;
    }

    private bool OnScreen(uint dst, Draw9Rect r)
    {
        if (dst != 0 || !_haveClip) return true;
        if (r.MaxX <= _clip.MinX || r.MinX >= _clip.MaxX) return false;
        if (r.MaxY <= _clip.MinY || r.MinY >= _clip.MaxY) return false;
        return true;
    }

    public int Draw(uint dst, uint src, uint mask, Draw9Rect r,
        Draw9Point sp, Draw9Point mp)
    {
        if (!OnScreen(dst, r)) return 0;
        Draw9Codec.EncodeDraw(_out, dst, src, mask, r, sp, mp);
        return 0;
    }

    public int Line(uint dst, Draw9Point p0, Draw9Point p1,
        uint end0, uint end1, uint radius, uint src, Draw9Point sp)
    {
        Draw9Codec.EncodeLine(_out, dst, p0, p1, end0, end1, radius, src, sp);
        return 0;
    }

    public int Poly(uint dst, ReadOnlySpan<Draw9Point> pts,
        uint end0, uint end1, uint radius, uint src, Draw9Point sp)
    {
        if (pts.Length <= 0) return -1;
        Draw9Codec.EncodePoly(_out, dst, pts, end0, end1, radius, src, sp);
        return 0;
    }

    public int FillPoly(uint dst, ReadOnlySpan<Draw9Point> pts,
        uint wind, uint src, Draw9Point sp)
    {
        if (pts.Length <= 0) return -1;
        Draw9Codec.EncodeFillPoly(_out, dst, pts, wind, src, sp);
        return 0;
    }

    public int Ellipse(uint dst, uint src, Draw9Point center,
        uint a, uint b, uint thick, Draw9Point sp, uint alpha, uint phi)
    {
        Draw9Codec.EncodeEllipse(_out, dst, src, center, a, b, thick, sp, alpha, phi);
        return 0;
    }

    private ClientFont? Font(uint id) => _fonts.Find(f => f.Id == id);

    public int FontInit(uint id, int ascent, int nchars)
    {
        if (nchars < 0) return -1;
        var f = Font(id);
        if (f is null)
        {
            f = new ClientFont { Id = id };
            _fonts.Add(f);
        }
        f.Ascent = ascent;
        f.NChars = nchars;
        f.Width = new int[nchars];
        f.Valid = new bool[nchars];
        Draw9Codec.EncodeFont(_out, id, (uint)nchars, ascent);
        return 0;
    }

    public int FontChar(uint id, uint src, int index, Draw9Rect r,
        Draw9Point p, int left, int width)
    {
        var f = Font(id);
        if (f is null) return -1;
        Draw9Codec.EncodeFontChar(_out, id, src, index, r, p, left, width);
        if (index >= 0 && index < f.NChars)
        {
            f.Width[index] = width;
            f.Valid[index] = true;
        }
        return 0;
    }

    private static List<ushort> Utf16Index(string text)
    {
        var idx = new List<ushort>(text.Length);
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (char.IsHighSurrogate(c) && i + 1 < text.Length &&
                char.IsLowSurrogate(text[i + 1]))
            {
                i++;
                continue; // draw9 strings are 16-bit code points
            }
            idx.Add(c);
        }
        return idx;
    }

    public int String(uint dst, uint src, uint fontId, Draw9Point p,
        Draw9Rect clip, Draw9Point sp, string text)
    {
        var idx = Utf16Index(text);
        var f = Font(fontId);
        if (f is not null)
        {
            int width = 0;
            foreach (ushort c in idx)
                if (c < f.NChars && f.Valid[c]) width += f.Width[c];
            var box = new Draw9Rect(p.X, p.Y - f.Ascent, p.X + width + 1,
                p.Y + f.Ascent);
            if (!OnScreen(dst, box)) return 0;
        }
        Draw9Codec.EncodeString(_out, dst, src, fontId, p, clip, sp,
            idx.ToArray());
        return 0;
    }

    public int TextWidth(uint fontId, string text)
    {
        var f = Font(fontId);
        if (f is null) return 0;
        int width = 0;
        foreach (ushort c in Utf16Index(text))
            if (c < f.NChars && f.Valid[c]) width += f.Width[c];
        return width;
    }
}
