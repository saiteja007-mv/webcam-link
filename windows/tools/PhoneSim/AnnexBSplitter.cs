namespace PhoneSim;

/// <summary>
/// Splits an Annex-B stream into access units (start code 00 00 01 or 00 00 00 01 kept in front of every NAL).
/// Independent of IPhoneCam.Media on purpose. A new AU starts at the first VCL slice of a picture, or at a
/// parameter set / AUD / SEI that follows a VCL NAL.
/// </summary>
public static class AnnexBSplitter
{
    public sealed record AccessUnit(byte[] Data, bool Key);

    public static (List<AccessUnit> Units, bool Hevc) Split(byte[] data)
    {
        var nals = FindNals(data);
        if (nals.Count == 0) throw new InvalidDataException("no Annex-B start codes found");
        bool hevc = IsHevc(data, nals);
        var units = new List<AccessUnit>();
        int auStart = -1, auEnd = 0;
        bool hasVcl = false, key = false;

        void Flush()
        {
            if (auStart >= 0 && hasVcl) units.Add(new AccessUnit(data[auStart..auEnd], key));
            auStart = -1; hasVcl = false; key = false;
        }

        foreach (var (start, payload, end) in nals)
        {
            int type = hevc ? (data[payload] >> 1) & 0x3F : data[payload] & 0x1F;
            bool vcl = hevc ? type < 32 : type is >= 1 and <= 5;
            if (vcl)
            {
                bool first = hevc ? payload + 2 < data.Length && (data[payload + 2] & 0x80) != 0
                                  : payload + 1 < data.Length && (data[payload + 1] & 0x80) != 0;
                if (hasVcl && first) Flush();
            }
            else if (hasVcl) Flush();

            if (auStart < 0) auStart = start;
            auEnd = end;
            if (vcl) hasVcl = true;
            if (hevc ? type is >= 16 and <= 21 : type == 5) key = true;
        }
        Flush();
        return (units, hevc);
    }

    // (start of start code, first byte of NAL header, end exclusive)
    static List<(int Start, int Payload, int End)> FindNals(byte[] d)
    {
        var starts = new List<(int Sc, int Payload)>();
        for (int i = 0; i + 3 <= d.Length; i++)
        {
            if (d[i] == 0 && d[i + 1] == 0 && d[i + 2] == 1)
            {
                int sc = i > 0 && d[i - 1] == 0 ? i - 1 : i;
                if (i + 3 < d.Length) starts.Add((sc, i + 3));
                i += 2;
            }
        }
        var result = new List<(int, int, int)>();
        for (int n = 0; n < starts.Count; n++)
        {
            int end = n + 1 < starts.Count ? starts[n + 1].Sc : d.Length;
            result.Add((starts[n].Sc, starts[n].Payload, end));
        }
        return result;
    }

    static bool IsHevc(byte[] d, List<(int Start, int Payload, int End)> nals)
    {
        foreach (var (_, p, _) in nals)
        {
            int h264 = d[p] & 0x1F, hevc = (d[p] >> 1) & 0x3F;
            if (h264 is 7 or 8) return false;
            if (hevc is 32 or 33 or 34) return true;
        }
        return false;
    }
}
