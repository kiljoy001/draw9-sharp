namespace Draw9.Present9;

/// <summary>present9's command line: <c>present9 [-s socket] [-d segdir] [-m WxH] [-r 0..3] [-o file]</c>.</summary>
public sealed record Present9Options(string Socket, int Width, int Height, int Rot, bool Mock, string? Output, string SegmentDir)
{
    public const string Usage = "usage: present9 [-s socket] [-d segdir] [-m WxH] [-r 0..3] [-o file]";

    public static string DefaultSocket
    {
        get
        {
            var run = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
            return Path.Combine(string.IsNullOrEmpty(run) ? Path.GetTempPath() : run, "draw9", "present9");
        }
    }

    /// <summary>The options, or null with <paramref name="error"/> saying what is wrong.</summary>
    public static Present9Options? Parse(string[] args, out string? error)
    {
        var o = new Present9Options(DefaultSocket, 1024, 768, 0, false, null, "/dev/shm");
        error = null;
        for (int i = 0; i < args.Length; i++)
        {
            string flag = args[i];
            if (flag is not ("-s" or "-d" or "-m" or "-r" or "-o"))
            {
                error = $"unknown argument '{flag}'";
                return null;
            }
            if (i + 1 >= args.Length || args[i + 1].Length == 0)
            {
                error = $"{flag} needs a value";
                return null;
            }
            string v = args[++i];
            switch (flag)
            {
                case "-s":
                    o = o with { Socket = v };
                    break;
                case "-d":
                    o = o with { SegmentDir = v };
                    break;
                case "-o":
                    o = o with { Output = v };
                    break;
                case "-r":
                    if (!int.TryParse(v, out int r) || r is < 0 or > 3)
                    {
                        error = $"-r takes 0 to 3, not '{v}'";
                        return null;
                    }
                    o = o with { Rot = r };
                    break;
                case "-m":
                    var wh = v.Split('x');
                    if (wh.Length != 2 || !int.TryParse(wh[0], out int w) || !int.TryParse(wh[1], out int h)
                        || w is <= 0 or > 16384 || h is <= 0 or > 16384)
                    {
                        error = $"-m takes WxH, not '{v}'";
                        return null;
                    }
                    o = o with { Mock = true, Width = w, Height = h };
                    break;
            }
        }
        if (o.Output is not null && !o.Mock)
        {
            error = "-o needs -m";
            return null;
        }
        return o;
    }
}
