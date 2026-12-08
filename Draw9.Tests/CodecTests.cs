using Draw9;

namespace Draw9.Tests;

public sealed class CodecTests
{
    private sealed class Recorder : Draw9Target
    {
        public List<string> Calls { get; } = [];
        public Draw9Rect LastRect { get; private set; }
        public Draw9Point LastPoint { get; private set; }
        public Draw9Point LastPoint2 { get; private set; }
        public Draw9Op LastOp { get; private set; }
        public byte[]? LastWrite { get; private set; }
        public byte[] ReadData { get; set; } = [1, 2, 3, 4];
        public List<Draw9Point> Points { get; } = [];

        public override int ImageAlloc(uint id, uint screenId, int refresh, uint chan,
            int repl, Draw9Rect r, Draw9Rect clip, uint color)
        {
            Calls.Add($"alloc {id} {screenId} {refresh} {chan:x} {repl} {color:x}");
            LastRect = r;
            return 0;
        }

        public override int ImageInfo(uint id, out Draw9Rect r, out uint chan)
        {
            r = new Draw9Rect(0, 0, 32, 32);
            chan = Draw9Constants.RGBA32;
            return 0;
        }

        public override int ImageWrite(uint id, Draw9Rect r, ReadOnlySpan<byte> data)
        {
            Calls.Add($"write {id}");
            LastRect = r;
            LastWrite = data.ToArray();
            return 0;
        }

        public override int ImageRead(uint id, Draw9Rect r, Span<byte> data)
        {
            ReadData.AsSpan().CopyTo(data);
            LastRect = r;
            return 0;
        }

        public override int Draw(uint dst, uint src, uint mask, Draw9Rect r,
            Draw9Point sp, Draw9Point mp, Draw9Op op)
        {
            Calls.Add($"draw {dst} {src} {mask}");
            LastRect = r;
            LastPoint = sp;
            LastPoint2 = mp;
            LastOp = op;
            return 0;
        }

        public override int Line(uint dst, Draw9Point p0, Draw9Point p1,
            uint end0, uint end1, uint radius, uint src, Draw9Point sp, Draw9Op op)
        {
            Calls.Add($"line {dst} {p0.X},{p0.Y} {p1.X},{p1.Y} {radius} {op}");
            LastPoint = sp;
            return 0;
        }

        public override int Poly(uint dst, ReadOnlySpan<Draw9Point> pts,
            uint end0, uint end1, uint radius, uint src, Draw9Point sp, Draw9Op op)
        {
            Calls.Add($"poly {pts.Length}");
            Points.Clear();
            Points.AddRange(pts);
            return 0;
        }

        public override int FillPoly(uint dst, ReadOnlySpan<Draw9Point> pts,
            uint wind, uint src, Draw9Point sp, Draw9Op op)
        {
            Calls.Add($"fillpoly {pts.Length} {wind}");
            Points.Clear();
            Points.AddRange(pts);
            return 0;
        }

        public override int String(uint dst, uint src, uint font, Draw9Point p,
            Draw9Rect clip, Draw9Point sp, ReadOnlySpan<ushort> idx, uint bgid,
            Draw9Point bgpt)
        {
            Calls.Add($"string {idx.Length} {bgid}");
            return 0;
        }

        public override int Visible()
        {
            Calls.Add("visible");
            return 0;
        }
    }

    [Fact]
    public void EmptyStreamSucceeds()
    {
        var c = new Draw9Connection(new Recorder());
        Assert.Equal(0, Draw9Codec.Execute(c, [], out var error));
        Assert.Null(error);
    }

    [Fact]
    public void AllocAndDrawRoundTrip()
    {
        var b = new Draw9Buffer();
        Draw9Codec.EncodeAlloc(b, 7, 0, 1, Draw9Constants.RGBA32, 0,
            new Draw9Rect(0, 0, 64, 48), new Draw9Rect(0, 0, 64, 48), 0x11223344);
        Draw9Codec.EncodeOp(b, Draw9Op.SinD);
        Draw9Codec.EncodeDraw(b, 7, 8, 0, new Draw9Rect(1, 2, 3, 4),
            new Draw9Point(5, 6), new Draw9Point(0, 0));

        var target = new Recorder();
        var c = new Draw9Connection(target);
        Assert.Equal(0, Draw9Codec.Execute(c, b.ToArray(), out var error));
        Assert.Null(error);
        Assert.Contains("alloc 7 0 1 8182848 0 11223344", target.Calls);
        Assert.Equal("draw 7 8 0", target.Calls[1]);
        Assert.Equal(new Draw9Rect(1, 2, 3, 4), target.LastRect);
        Assert.Equal(new Draw9Point(5, 6), target.LastPoint);
        Assert.Equal(Draw9Op.SinD, target.LastOp);
        Assert.Equal(Draw9Op.SoverD, c.Op);
    }

    [Fact]
    public void PolygonDeltasDecodeExactly()
    {
        var pts = new[]
        {
            new Draw9Point(0, 0), new Draw9Point(10, 5),
            new Draw9Point(-300, 400), new Draw9Point(70000, -70000),
        };
        var b = new Draw9Buffer();
        Draw9Codec.EncodeFillPoly(b, 1, pts, 1, 2, new Draw9Point(0, 0));
        var target = new Recorder();
        Assert.Equal(0, Draw9Codec.Execute(new Draw9Connection(target),
            b.ToArray(), out var error));
        Assert.Null(error);
        Assert.Equal(pts, target.Points);
    }

    [Fact]
    public void ImageWriteAndReadUseTheRgba32Boundary()
    {
        var b = new Draw9Buffer();
        Draw9Codec.EncodeWrite(b, 3, new Draw9Rect(0, 0, 2, 1),
            new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 });
        var target = new Recorder();
        Assert.Equal(0, Draw9Codec.Execute(new Draw9Connection(target),
            b.ToArray(), out _));
        Assert.Equal([1, 2, 3, 4, 5, 6, 7, 8], target.LastWrite);

        byte[]? reply = null;
        var rb = new Draw9Buffer();
        Draw9Codec.EncodeRead(rb, 3, new Draw9Rect(0, 0, 1, 1));
        var c = new Draw9Connection(target) { Reply = data => { reply = data; return 0; } };
        Assert.Equal(0, Draw9Codec.Execute(c, rb.ToArray(), out _));
        Assert.NotNull(reply);
        Assert.Equal(25, reply!.Length);
        Assert.Equal((byte)Draw9Command.ReadReply, reply[0]);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, reply[21..]);
    }

    [Fact]
    public void TruncatedCommandReportsTheOffset()
    {
        var c = new Draw9Connection(new Recorder());
        int rc = Draw9Codec.Execute(c, new byte[] { (byte)'d', 1, 2 }, out var error);
        Assert.True(rc < 0);
        Assert.Equal("truncated d", error);
    }

    [Fact]
    public void UnknownCommandIsRejected()
    {
        var c = new Draw9Connection(new Recorder());
        int rc = Draw9Codec.Execute(c, new byte[] { 0xFF }, out var error);
        Assert.Equal(-1, rc);
        Assert.Equal("unknown command", error);
    }
}
