using System.Globalization;

namespace Draw9.NineP;

/// <summary>
/// Minimal scene state driven by a Dis client through
/// /dev/draw/&lt;id&gt;/scene.  Coordinates are milli-units on the wire
/// (integers) so a Limbo program can emit them without a real formatter.
/// </summary>
public sealed class Draw9Scene
{
    public int Room { get; private set; }
    public string Kind { get; private set; } = "dungeon";
    public int MapW { get; private set; }
    public int MapH { get; private set; }
    public string[] MapRows { get; private set; } = [];
    private int _mapRow;
    public float X { get; private set; }
    public float Y { get; private set; } = 1.6f;
    public float Z { get; private set; } = 1.5f;
    public float Yaw { get; private set; }
    public float Pitch { get; private set; } = -0.02f;

    public float LightX { get; private set; } = -1.8f;
    public float LightY { get; private set; } = 2.3f;
    public float LightZ { get; private set; } = -4.0f;
    public float LightR { get; private set; } = 1.0f;
    public float LightG { get; private set; } = 0.55f;
    public float LightB { get; private set; } = 0.2f;
    public float LightIntensity { get; private set; } = 2.9f;

    public bool Apply(string text)
    {
        bool changed = false;
        foreach (string raw in text.Split('\n'))
        {
            string line = raw.Trim();
            if (line.Length == 0) continue;
            string[] p = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (p.Length == 0) continue;

            switch (p[0])
            {
                case "kind" when p.Length >= 2:
                {
                    string k = p[1].ToLowerInvariant();
                    changed |= k != Kind;
                    Kind = k;
                    break;
                }

                case "map" when p.Length >= 3:
                {
                    if (int.TryParse(p[1], NumberStyles.Integer,
                            CultureInfo.InvariantCulture, out int mw) &&
                        int.TryParse(p[2], NumberStyles.Integer,
                            CultureInfo.InvariantCulture, out int mh) &&
                        mw > 0 && mh > 0 && mw <= 96 && mh <= 96)
                    {
                        MapW = mw;
                        MapH = mh;
                        MapRows = new string[mh];
                        _mapRow = 0;
                        changed = true;
                    }
                    break;
                }

                case "row" when p.Length >= 2:
                {
                    if (_mapRow < MapH)
                    {
                        MapRows[_mapRow++] = p[1];
                        changed = true;
                    }
                    break;
                }

                case "room" when p.Length >= 2:
                    if (int.TryParse(p[1], NumberStyles.Integer,
                        CultureInfo.InvariantCulture, out int room))
                    {
                        changed |= room != Room;
                        Room = Math.Clamp(room, 0, 63);
                    }
                    break;

                case "camera" when p.Length >= 6:
                {
                    float x = Milli(p[1]), y = Milli(p[2]), z = Milli(p[3]);
                    float yaw = Milli(p[4]), pitch = Milli(p[5]);
                    changed |= x != X || y != Y || z != Z || yaw != Yaw || pitch != Pitch;
                    X = Math.Clamp(x, -64f, 64f);
                    Y = Math.Clamp(y, 0f, 10f);
                    Z = Math.Clamp(z, -64f, 64f);
                    Yaw = Math.Clamp(yaw, -6.3f, 6.3f);
                    Pitch = Math.Clamp(pitch, -1.2f, 1.2f);
                    break;
                }

                case "light" when p.Length >= 8:
                {
                    float x = Milli(p[1]), y = Milli(p[2]), z = Milli(p[3]);
                    float r = Milli(p[4]), g = Milli(p[5]), b = Milli(p[6]);
                    float intensity = Milli(p[7]);
                    changed |= x != LightX || y != LightY || z != LightZ ||
                        r != LightR || g != LightG || b != LightB ||
                        intensity != LightIntensity;
                    LightX = Math.Clamp(x, -100f, 100f);
                    LightY = Math.Clamp(y, -100f, 100f);
                    LightZ = Math.Clamp(z, -100f, 100f);
                    LightR = Math.Clamp(r, 0f, 4f);
                    LightG = Math.Clamp(g, 0f, 4f);
                    LightB = Math.Clamp(b, 0f, 4f);
                    LightIntensity = Math.Clamp(intensity, 0f, 20f);
                    break;
                }
            }
        }
        return changed;
    }

    private static float Milli(string s) =>
        int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v)
            ? v / 1000f
            : 0f;

    public Draw9Scene Clone() => (Draw9Scene)MemberwiseClone();

    public string ToText() =>
        $"kind {Kind}\n" +
        $"room {Room}\n" +
        $"camera {M(X)} {M(Y)} {M(Z)} {M(Yaw)} {M(Pitch)}\n" +
        $"light {M(LightX)} {M(LightY)} {M(LightZ)} {M(LightR)} {M(LightG)} {M(LightB)} {M(LightIntensity)}\n";

    private static int M(float v) => (int)MathF.Round(v * 1000f);
}
