using System.Buffers.Binary;
using System.Text;

namespace Draw9;

/// <summary>
/// Harvey's 9ring display messages (draw9ring.h): the envelope <c>len[4] type[1] tag[2] payload</c>
/// and the payload structs, little-endian and laid out as on Harvey's targets.
/// </summary>
public static class Draw9Ring
{
    public const int HeaderSize = 7;
    public const int MaxMessage = 32768;

    public const byte TInfo = 140;
    public const byte RInfo = 141;
    public const byte TDraw = 142;
    public const byte RDraw = 143;
    public const byte TPresent = 144;
    public const byte RPresent = 145;
    public const byte TResize = 146;
    public const byte RResize = 147;
    public const byte TCtl = 148;
    public const byte RCtl = 149;
    public const byte TNewClient = 150;
    public const byte RNewClient = 151;
    public const byte TFreeClient = 152;
    public const byte RFreeClient = 153;
    public const byte TGetCtl = 154;
    public const byte RGetCtl = 155;
    public const byte RError = 157;

    /// <summary>Writes one message in a single write, as d9r_send does.</summary>
    public static void Write(Stream s, byte type, ushort tag, ReadOnlySpan<byte> payload)
    {
        int total = HeaderSize + payload.Length;
        if (total > MaxMessage)
            throw new ArgumentException($"9ring message of {total} bytes exceeds {MaxMessage}", nameof(payload));
        var b = new byte[total];
        BinaryPrimitives.WriteUInt32LittleEndian(b, (uint)total);
        b[4] = type;
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(5), tag);
        payload.CopyTo(b.AsSpan(HeaderSize));
        s.Write(b);
        s.Flush();
    }

    /// <summary>
    /// Reads one message; false at end of stream or when the length is outside 7..32768, after
    /// which the stream is out of step and must be closed, as d9r_recv's caller does.
    /// </summary>
    public static bool Read(Stream s, out byte type, out ushort tag, out byte[] payload)
    {
        type = 0;
        tag = 0;
        payload = [];
        Span<byte> h = stackalloc byte[HeaderSize];
        if (!ReadAll(s, h))
            return false;
        uint total = BinaryPrimitives.ReadUInt32LittleEndian(h);
        if (total < HeaderSize || total > MaxMessage)
            return false;
        var p = new byte[total - HeaderSize];
        if (!ReadAll(s, p))
            return false;
        type = h[4];
        tag = BinaryPrimitives.ReadUInt16LittleEndian(h[5..]);
        payload = p;
        return true;
    }

    private static bool ReadAll(Stream s, Span<byte> b)
    {
        while (b.Length > 0)
        {
            int n = s.Read(b);
            if (n <= 0)
                return false;
            b = b[n..];
        }
        return true;
    }

    /// <summary>D9SurfDesc: a surface in a shared segment, 60 bytes.</summary>
    public readonly record struct SurfDesc(uint Gen, uint BufId, uint W, uint H, uint Stride, uint Chan, uint Rot, string SegName)
    {
        public const int Size = 60;
        private const int NameAt = 28;
        private const int NameSize = 32;

        public byte[] Encode()
        {
            var name = Encoding.ASCII.GetBytes(SegName ?? "");
            if (name.Length >= NameSize)
                throw new ArgumentException($"segment name longer than {NameSize - 1} bytes");
            var b = new byte[Size];
            var s = b.AsSpan();
            BinaryPrimitives.WriteUInt32LittleEndian(s, Gen);
            BinaryPrimitives.WriteUInt32LittleEndian(s[4..], BufId);
            BinaryPrimitives.WriteUInt32LittleEndian(s[8..], W);
            BinaryPrimitives.WriteUInt32LittleEndian(s[12..], H);
            BinaryPrimitives.WriteUInt32LittleEndian(s[16..], Stride);
            BinaryPrimitives.WriteUInt32LittleEndian(s[20..], Chan);
            BinaryPrimitives.WriteUInt32LittleEndian(s[24..], Rot);
            name.CopyTo(b, NameAt);
            return b;
        }

        public static bool TryDecode(ReadOnlySpan<byte> p, out SurfDesc d)
        {
            d = default;
            if (p.Length != Size)
                return false;
            var name = p.Slice(NameAt, NameSize);
            int end = name.IndexOf((byte)0);
            d = new SurfDesc(
                BinaryPrimitives.ReadUInt32LittleEndian(p),
                BinaryPrimitives.ReadUInt32LittleEndian(p[4..]),
                BinaryPrimitives.ReadUInt32LittleEndian(p[8..]),
                BinaryPrimitives.ReadUInt32LittleEndian(p[12..]),
                BinaryPrimitives.ReadUInt32LittleEndian(p[16..]),
                BinaryPrimitives.ReadUInt32LittleEndian(p[20..]),
                BinaryPrimitives.ReadUInt32LittleEndian(p[24..]),
                Encoding.Latin1.GetString(end < 0 ? name : name[..end]));
            return true;
        }
    }

    /// <summary>D9PresentMsg: the damage of a surface generation, 28 bytes.</summary>
    public readonly record struct PresentMsg(uint Gen, uint BufId, int MinX, int MinY, int MaxX, int MaxY, uint Rot)
    {
        public const int Size = 28;

        public byte[] Encode()
        {
            var b = new byte[Size];
            var s = b.AsSpan();
            BinaryPrimitives.WriteUInt32LittleEndian(s, Gen);
            BinaryPrimitives.WriteUInt32LittleEndian(s[4..], BufId);
            BinaryPrimitives.WriteInt32LittleEndian(s[8..], MinX);
            BinaryPrimitives.WriteInt32LittleEndian(s[12..], MinY);
            BinaryPrimitives.WriteInt32LittleEndian(s[16..], MaxX);
            BinaryPrimitives.WriteInt32LittleEndian(s[20..], MaxY);
            BinaryPrimitives.WriteUInt32LittleEndian(s[24..], Rot);
            return b;
        }

        public static bool TryDecode(ReadOnlySpan<byte> p, out PresentMsg m)
        {
            m = default;
            if (p.Length != Size)
                return false;
            m = new PresentMsg(
                BinaryPrimitives.ReadUInt32LittleEndian(p),
                BinaryPrimitives.ReadUInt32LittleEndian(p[4..]),
                BinaryPrimitives.ReadInt32LittleEndian(p[8..]),
                BinaryPrimitives.ReadInt32LittleEndian(p[12..]),
                BinaryPrimitives.ReadInt32LittleEndian(p[16..]),
                BinaryPrimitives.ReadInt32LittleEndian(p[20..]),
                BinaryPrimitives.ReadUInt32LittleEndian(p[24..]));
            return true;
        }
    }

    /// <summary>D9CtlMsg: a present9 control, 8 bytes.</summary>
    public readonly record struct CtlMsg(uint Op, uint Arg)
    {
        public const int Size = 8;

        public byte[] Encode()
        {
            var b = new byte[Size];
            BinaryPrimitives.WriteUInt32LittleEndian(b, Op);
            BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(4), Arg);
            return b;
        }

        public static bool TryDecode(ReadOnlySpan<byte> p, out CtlMsg m)
        {
            m = default;
            if (p.Length != Size)
                return false;
            m = new CtlMsg(BinaryPrimitives.ReadUInt32LittleEndian(p), BinaryPrimitives.ReadUInt32LittleEndian(p[4..]));
            return true;
        }
    }
}
