namespace Draw9;

/// <summary>Wire commands from Plan 9 dev/draw and Wada's draw9.</summary>
public enum Draw9Command : byte
{
    Alloc = (byte)'b',
    Screen = (byte)'A',
    Free = (byte)'f',
    Clip = (byte)'c',
    Op = (byte)'O',
    Draw = (byte)'d',
    Line = (byte)'L',
    Poly = (byte)'p',
    FillPoly = (byte)'P',
    Ellipse = (byte)'e',
    Font = (byte)'i',
    FontChar = (byte)'l',
    String = (byte)'s',
    StringBg = (byte)'x',
    Top = (byte)'t',
    Visible = (byte)'v',
    ImageWrite = (byte)'y',
    /// <summary>Vaultfall's draw9 dialect spells image write "w"; same body as "y".</summary>
    ImageWriteLegacy = (byte)'w',
    ImageWriteCompressed = (byte)'Y',
    ImageRead = (byte)'r',
    ReadReply = (byte)'R',
}

/// <summary>Porter-Duff draw operations, as in Plan 9 draw.h.</summary>
public enum Draw9Op
{
    Clear = 0,
    SinD = 8,
    DinS = 4,
    SoutD = 2,
    DoutS = 1,
    S = 10,
    SoverD = 11,
    SatopD = 9,
    SxorD = 3,
    D = 5,
    DoverS = 7,
    DatopS = 6,
    DxorS = 3,
}

public static class Draw9Constants
{
    /// <summary>Plan 9 channel descriptor for 8-bit RGBA.</summary>
    public const uint RGBA32 = 0x08182848;

    public const uint EndSquare = 0;
    public const uint EndDisc = 1;
    public const uint EndArrow = 2;
    public const uint EndMask = 0x1F;
}

public readonly record struct Draw9Point(int X, int Y);

public readonly record struct Draw9Rect(int MinX, int MinY, int MaxX, int MaxY)
{
    public int Width => MaxX - MinX;
    public int Height => MaxY - MinY;
}

/// <summary>
/// The whole backend boundary.  A method returning -1 means the target
/// does not implement that command; the decoder reports "unsupported".
/// </summary>
public abstract class Draw9Target
{
    public virtual int ImageAlloc(uint id, uint screenId, int refresh, uint chan,
        int repl, Draw9Rect r, Draw9Rect clip, uint color) => -1;

    public virtual int ImageFree(uint id) => -1;

    public virtual int ImageClip(uint id, int repl, Draw9Rect clip) => -1;

    public virtual int ImageInfo(uint id, out Draw9Rect r, out uint chan)
    {
        r = default;
        chan = 0;
        return -1;
    }

    public virtual int ImageWrite(uint id, Draw9Rect r, ReadOnlySpan<byte> data) => -1;

    public virtual int ImageRead(uint id, Draw9Rect r, Span<byte> data) => -1;

    public virtual int Screen(uint id, uint imageId, uint fillId, int publicWindow) => -1;

    public virtual int Draw(uint dst, uint src, uint mask, Draw9Rect r,
        Draw9Point sp, Draw9Point mp, Draw9Op op) => -1;

    public virtual int Line(uint dst, Draw9Point p0, Draw9Point p1,
        uint end0, uint end1, uint radius, uint src, Draw9Point sp,
        Draw9Op op) => -1;

    public virtual int Poly(uint dst, ReadOnlySpan<Draw9Point> pts,
        uint end0, uint end1, uint radius, uint src, Draw9Point sp,
        Draw9Op op) => -1;

    public virtual int FillPoly(uint dst, ReadOnlySpan<Draw9Point> pts,
        uint wind, uint src, Draw9Point sp, Draw9Op op) => -1;

    public virtual int Ellipse(uint dst, uint src, Draw9Point center,
        uint a, uint b, uint thick, Draw9Point sp, uint alpha, uint phi,
        Draw9Op op) => -1;

    public virtual int FontInit(uint id, uint nchars, int ascent) => -1;

    public virtual int FontChar(uint id, uint src, int index, Draw9Rect r,
        Draw9Point p, int left, int width) => -1;

    public virtual int String(uint dst, uint src, uint font, Draw9Point p,
        Draw9Rect clip, Draw9Point sp, ReadOnlySpan<ushort> idx,
        uint bgid, Draw9Point bgpt) => -1;

    public virtual int Top(int top, ReadOnlySpan<uint> ids) => -1;

    public virtual int Visible() => -1;
}

public delegate int Draw9Reply(byte[] data);

/// <summary>One draw9 connection: target, current drawop, reply transport.</summary>
public sealed class Draw9Connection
{
    public Draw9Connection(Draw9Target target)
    {
        Target = target;
        Op = Draw9Op.SoverD;
    }

    public Draw9Target Target { get; }
    public Draw9Op Op { get; set; }
    public Draw9Reply? Reply { get; set; }
}

/// <summary>Growable encoder buffer.</summary>
public sealed class Draw9Buffer
{
    private readonly List<byte> _bytes = [];

    public bool Error { get; private set; }
    public int Length => _bytes.Count;

    public bool Ok => !Error;

    public void Put(ReadOnlySpan<byte> data)
    {
        if (Error) return;
        foreach (byte b in data) _bytes.Add(b);
    }

    public void PutByte(int value) => _bytes.Add((byte)value);

    public void PutUInt16(int value)
    {
        PutByte(value);
        PutByte(value >> 8);
    }

    public void PutUInt32(uint value)
    {
        PutByte((int)value);
        PutByte((int)(value >> 8));
        PutByte((int)(value >> 16));
        PutByte((int)(value >> 24));
    }

    public void PutPoint(Draw9Point p)
    {
        PutUInt32(unchecked((uint)p.X));
        PutUInt32(unchecked((uint)p.Y));
    }

    public void PutRect(Draw9Rect r)
    {
        PutUInt32(unchecked((uint)r.MinX));
        PutUInt32(unchecked((uint)r.MinY));
        PutUInt32(unchecked((uint)r.MaxX));
        PutUInt32(unchecked((uint)r.MaxY));
    }

    public void PutCoord(int oldValue, int newValue)
    {
        int dx = newValue - oldValue;
        if (unchecked((uint)(dx + 0x40)) <= 0x7F)
        {
            PutByte(dx & 0x7F);
            return;
        }

        PutByte(0x80 | (newValue & 0x7F));
        PutByte((newValue >> 7) & 0xFF);
        PutByte((newValue >> 15) & 0xFF);
    }

    public void Reset()
    {
        _bytes.Clear();
        Error = false;
    }

    public byte[] ToArray() => _bytes.ToArray();
}
