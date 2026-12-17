using System.Globalization;

namespace IPhoneCam.Media;

/// <summary>A .cube file that cannot be used; the message says why in plain words.</summary>
public sealed class CubeLutException(string message) : Exception(message);

/// <summary>
/// A 3D LUT from a Resolve / Premiere .cube file (LUT_3D_SIZE 2..65, DOMAIN_MIN / DOMAIN_MAX). It is turned once into a
/// table of YUV changes (128 x 64 x 64 entries) so that applying it costs one lookup per pixel.
/// </summary>
public sealed class CubeLut
{
    public const int MaxSize = 65;
    public string Title { get; private set; } = "";
    public int Size { get; private set; }
    public double[] DomainMin { get; private set; } = [0, 0, 0];
    public double[] DomainMax { get; private set; } = [1, 1, 1];
    float[] _data = [];

    public static CubeLut Load(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists) throw new CubeLutException("The file does not exist.");
        if (info.Length > 40_000_000) throw new CubeLutException("The file is too big for a LUT (over 40 MB).");
        return Parse(File.ReadAllText(path), Path.GetFileNameWithoutExtension(path));
    }

    public static CubeLut Parse(string text, string? fallbackTitle = null)
    {
        var lut = new CubeLut { Title = fallbackTitle ?? "" };
        int size = 0, count = 0, lineNo = 0;
        float[]? data = null;
        foreach (var raw in text.Split('\n'))
        {
            lineNo++;
            var line = raw.Trim();
            int hash = line.IndexOf('#');
            if (hash >= 0) line = line[..hash].Trim();
            if (line.Length == 0) continue;
            char first = line[0];
            if (char.IsLetter(first))
            {
                var parts = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
                switch (parts[0])
                {
                    case "TITLE":
                        var t = line[5..].Trim().Trim('"');
                        if (t.Length > 0) lut.Title = t;
                        break;
                    case "LUT_3D_SIZE":
                        if (parts.Length != 2 || !int.TryParse(parts[1], out size)) throw new CubeLutException($"Line {lineNo}: LUT_3D_SIZE needs a whole number.");
                        if (size < 2 || size > MaxSize) throw new CubeLutException($"LUT size {size} is not supported (2 to {MaxSize}).");
                        data = new float[size * size * size * 3];
                        break;
                    case "LUT_1D_SIZE":
                        throw new CubeLutException("This is a 1D LUT. Use a 3D .cube (LUT_3D_SIZE).");
                    case "DOMAIN_MIN": lut.DomainMin = Triple(parts, lineNo); break;
                    case "DOMAIN_MAX": lut.DomainMax = Triple(parts, lineNo); break;
                    case "LUT_3D_INPUT_RANGE": case "LUT_1D_INPUT_RANGE": break;
                    default: throw new CubeLutException($"Line {lineNo}: unknown keyword \"{parts[0]}\".");
                }
                continue;
            }
            if (data is null) throw new CubeLutException($"Line {lineNo}: LUT data before LUT_3D_SIZE.");
            var v = Triple(["", .. line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries)], lineNo);
            if (count >= size * size * size) throw new CubeLutException($"More than {size * size * size} entries for size {size}.");
            for (int i = 0; i < 3; i++) data[count * 3 + i] = (float)v[i];
            count++;
        }
        if (data is null) throw new CubeLutException("No LUT_3D_SIZE found. Is this a .cube file?");
        if (count != size * size * size) throw new CubeLutException($"Expected {size * size * size} entries for size {size}, found {count}.");
        for (int i = 0; i < 3; i++)
            if (!(lut.DomainMax[i] > lut.DomainMin[i])) throw new CubeLutException("DOMAIN_MAX must be larger than DOMAIN_MIN.");
        lut.Size = size; lut._data = data;
        return lut;
    }

    static double[] Triple(string[] parts, int lineNo)
    {
        if (parts.Length != 4) throw new CubeLutException($"Line {lineNo}: expected three numbers.");
        var r = new double[3];
        for (int i = 0; i < 3; i++)
            if (!double.TryParse(parts[i + 1], NumberStyles.Float, CultureInfo.InvariantCulture, out r[i]) || !double.IsFinite(r[i]))
                throw new CubeLutException($"Line {lineNo}: \"{parts[i + 1]}\" is not a number.");
        return r;
    }

    /// <summary>The LUT on one colour (rgb 0..1 in, 0..1 out), trilinear.</summary>
    public void Sample(double r, double g, double b, out double ro, out double go, out double bo)
    {
        int n = Size; var d = _data;
        double fr = Math.Clamp((r - DomainMin[0]) / (DomainMax[0] - DomainMin[0]), 0, 1) * (n - 1);
        double fg = Math.Clamp((g - DomainMin[1]) / (DomainMax[1] - DomainMin[1]), 0, 1) * (n - 1);
        double fb = Math.Clamp((b - DomainMin[2]) / (DomainMax[2] - DomainMin[2]), 0, 1) * (n - 1);
        int r0 = Math.Min(n - 2, (int)fr), g0 = Math.Min(n - 2, (int)fg), b0 = Math.Min(n - 2, (int)fb);
        double tr = fr - r0, tg = fg - g0, tb = fb - b0;
        Span<double> o = stackalloc double[3];
        for (int ch = 0; ch < 3; ch++)
        {
            double Get(int ri, int gi, int bi) => d[((bi * n + gi) * n + ri) * 3 + ch];
            double c00 = Get(r0, g0, b0) * (1 - tr) + Get(r0 + 1, g0, b0) * tr, c10 = Get(r0, g0 + 1, b0) * (1 - tr) + Get(r0 + 1, g0 + 1, b0) * tr;
            double c01 = Get(r0, g0, b0 + 1) * (1 - tr) + Get(r0 + 1, g0, b0 + 1) * tr, c11 = Get(r0, g0 + 1, b0 + 1) * (1 - tr) + Get(r0 + 1, g0 + 1, b0 + 1) * tr;
            o[ch] = (c00 * (1 - tg) + c10 * tg) * (1 - tb) + (c01 * (1 - tg) + c11 * tg) * tb;
        }
        ro = Math.Clamp(o[0], 0, 1); go = Math.Clamp(o[1], 0, 1); bo = Math.Clamp(o[2], 0, 1);
    }

    // ---------------------------------------------------------------- YUV table

    /// <summary>Luma 0..255 to its table index 0..127, chroma 0..255 to 0..63 (nearest grid point).</summary>
    internal static readonly byte[] QuantY = Enumerable.Range(0, 256).Select(i => (byte)((i * 127 + 127) / 255)).ToArray();
    internal static readonly byte[] QuantC = Enumerable.Range(0, 256).Select(i => (byte)((i * 63 + 127) / 255)).ToArray();

    short[]? _table;
    readonly object _lock = new();

    /// <summary>[(yi * 4096 + ui * 64 + vi) * 3 + k] = how much Y, U, V change at that grid point (the pixel's own value is kept, so gradients stay smooth).</summary>
    /// <summary>Builds the lookup table now (a moment for a 65-point cube), so the first frame does not pay for it.</summary>
    public void Prepare() => _ = Table;

    internal short[] Table
    {
        get { lock (_lock) return _table ??= BuildTable(); }
    }

    short[] BuildTable()
    {
        var t = new short[128 * 64 * 64 * 3];
        Parallel.For(0, 128, yi =>
        {
            double yv = yi * 255.0 / 127;
            for (int ui = 0; ui < 64; ui++)
                for (int vi = 0; vi < 64; vi++)
                {
                    double uv = ui * 255.0 / 63, vv = vi * 255.0 / 63;
                    double yn = Math.Clamp((yv - 16) / 219.0, 0, 1), cb = (uv - 128) / 224.0, cr = (vv - 128) / 224.0;
                    double r = Math.Clamp(yn + 1.5748 * cr, 0, 1), g = Math.Clamp(yn - 0.1873 * cb - 0.4681 * cr, 0, 1), b = Math.Clamp(yn + 1.8556 * cb, 0, 1);
                    Sample(r, g, b, out double ro, out double go, out double bo);
                    double y2 = 0.2126 * ro + 0.7152 * go + 0.0722 * bo;
                    double ny = 16 + 219 * y2, nu = 128 + 224 * (bo - y2) / 1.8556, nv = 128 + 224 * (ro - y2) / 1.5748;
                    int i = ((yi << 12) + ui * 64 + vi) * 3;
                    t[i] = (short)Math.Round(ny - yv); t[i + 1] = (short)Math.Round(nu - uv); t[i + 2] = (short)Math.Round(nv - vv);
                }
        });
        return t;
    }
}
