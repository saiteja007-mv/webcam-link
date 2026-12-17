namespace IPhoneCam.Media;

public static class AnnexB
{
    /// <summary>
    /// Split an Annex-B stream into access units. A new AU starts at the first VCL NAL of a new picture
    /// (HEVC first_slice_segment_in_pic_flag = 1, H.264 first_mb_in_slice = 0); non-VCL NALs
    /// (VPS/SPS/PPS/SEI/AUD) that precede it belong to that AU.
    /// </summary>
    public static List<ReadOnlyMemory<byte>> SplitAccessUnits(ReadOnlyMemory<byte> stream, bool hevc)
    {
        var result = new List<ReadOnlyMemory<byte>>();
        var s = stream.Span;
        int curStart = -1;
        bool seenVcl = false;
        int pendingStart = -1; // first non-VCL NAL after the last VCL of the current AU

        int i = FindStartCode(s, 0, out int scLen);
        while (i >= 0)
        {
            int nalStart = i; // includes the leading zero_byte of a 4-byte start code
            int hdr = i + scLen;
            int next = FindStartCode(s, hdr, out int nextLen);
            if (curStart < 0) curStart = nalStart;

            if (hdr < s.Length)
            {
                bool vcl, first;
                if (hevc)
                {
                    int type = (s[hdr] >> 1) & 0x3F;
                    vcl = type < 32;
                    first = vcl && hdr + 2 < s.Length && (s[hdr + 2] & 0x80) != 0;
                }
                else
                {
                    int type = s[hdr] & 0x1F;
                    vcl = type >= 1 && type <= 5;
                    first = vcl && hdr + 1 < s.Length && (s[hdr + 1] & 0x80) != 0;
                }

                if (vcl)
                {
                    if (first && seenVcl)
                    {
                        int cut = pendingStart >= 0 ? pendingStart : nalStart;
                        result.Add(stream.Slice(curStart, cut - curStart));
                        curStart = cut;
                    }
                    seenVcl = true;
                    pendingStart = -1;
                }
                else if (seenVcl && pendingStart < 0)
                {
                    pendingStart = nalStart;
                }
            }

            i = next;
            scLen = nextLen;
        }

        if (curStart >= 0 && seenVcl) result.Add(stream.Slice(curStart));
        return result;
    }

    /// <summary>Index of the next 00 00 01 start code at/after <paramref name="from"/> (pulled back one byte if a zero precedes it), or -1.</summary>
    private static int FindStartCode(ReadOnlySpan<byte> s, int from, out int len)
    {
        len = 3;
        while (from + 3 <= s.Length)
        {
            int k = s.Slice(from).IndexOf((byte)1);
            if (k < 0) return -1;
            int p = from + k;
            if (p >= 2 && s[p - 1] == 0 && s[p - 2] == 0)
            {
                int start = p - 2;
                if (start - 1 >= from && s[start - 1] == 0)
                {
                    len = 4; // 4-byte start code
                    return start - 1;
                }
                return start;
            }
            from = p + 1;
        }
        return -1;
    }
}
