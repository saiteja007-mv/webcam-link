namespace IPhoneCam.Source;

/// <summary>CPU NV12 helpers: copy, nearest-neighbour fit scaling, BGRA to NV12 (BT.709 limited range).</summary>
internal sealed unsafe class Nv12
{
    public const byte BlackY = 16, NeutralUV = 128;

    // cached nearest-neighbour tables for one (source size, destination size) pair
    private (int sw, int sh, int dw, int dh) _tablesFor;
    private int[] _yCols = [], _yRows = [], _uvCols = [], _uvRows = [];
    private int _boxX, _boxY, _boxW, _boxH;

    /// <summary>Copies (same size) or scales (aspect-preserving, black bars) an NV12 frame into dst.</summary>
    public void Blit(ReadOnlySpan<byte> src, int sw, int sh, int srcStride, byte* dst, int pitch, int dw, int dh)
    {
        fixed (byte* s = src)
        {
            if (sw == dw && sh == dh)
            {
                for (var y = 0; y < dh; y++)
                    Buffer.MemoryCopy(s + (long)y * srcStride, dst + (long)y * pitch, dw, dw);
                var srcUv = s + (long)srcStride * sh;
                var dstUv = dst + (long)pitch * dh;
                for (var y = 0; y < dh / 2; y++)
                    Buffer.MemoryCopy(srcUv + (long)y * srcStride, dstUv + (long)y * pitch, dw, dw);
                return;
            }
            Scale(s, sw, sh, srcStride, dst, pitch, dw, dh);
        }
    }

    private void Scale(byte* s, int sw, int sh, int srcStride, byte* dst, int pitch, int dw, int dh)
    {
        if (_tablesFor != (sw, sh, dw, dh))
            BuildTables(sw, sh, dw, dh);

        Fill(dst, pitch, dw, dh, BlackY, NeutralUV); // ponytail: clears the bars every frame; fine at these sizes

        for (var y = 0; y < _boxH; y++)
        {
            var srcRow = s + (long)_yRows[y] * srcStride;
            var dstRow = dst + (long)(_boxY + y) * pitch + _boxX;
            for (var x = 0; x < _boxW; x++)
                dstRow[x] = srcRow[_yCols[x]];
        }

        var srcUv = s + (long)srcStride * sh;
        var dstUv = dst + (long)pitch * dh;
        for (var y = 0; y < _boxH / 2; y++)
        {
            var srcRow = (ushort*)(srcUv + (long)_uvRows[y] * srcStride);
            var dstRow = (ushort*)(dstUv + (long)(_boxY / 2 + y) * pitch + _boxX);
            for (var x = 0; x < _boxW / 2; x++)
                dstRow[x] = srcRow[_uvCols[x]]; // one U,V pair
        }
    }

    private void BuildTables(int sw, int sh, int dw, int dh)
    {
        // largest even-sized box with the source aspect that fits dst, centred on even offsets
        var scale = Math.Min((double)dw / sw, (double)dh / sh);
        _boxW = Math.Min(dw, (int)Math.Round(sw * scale / 2) * 2);
        _boxH = Math.Min(dh, (int)Math.Round(sh * scale / 2) * 2);
        _boxX = (dw - _boxW) / 4 * 2;
        _boxY = (dh - _boxH) / 4 * 2;

        _yCols = new int[_boxW];
        for (var x = 0; x < _boxW; x++) _yCols[x] = (int)((long)x * sw / _boxW);
        _yRows = new int[_boxH];
        for (var y = 0; y < _boxH; y++) _yRows[y] = (int)((long)y * sh / _boxH);
        _uvCols = new int[_boxW / 2];
        for (var x = 0; x < _uvCols.Length; x++) _uvCols[x] = (int)((long)x * (sw / 2) / (_boxW / 2));
        _uvRows = new int[_boxH / 2];
        for (var y = 0; y < _uvRows.Length; y++) _uvRows[y] = (int)((long)y * (sh / 2) / (_boxH / 2));
        _tablesFor = (sw, sh, dw, dh);
    }

    public static void Fill(byte* dst, int pitch, int w, int h, byte yValue, byte uvValue)
    {
        for (var y = 0; y < h; y++)
            new Span<byte>(dst + (long)y * pitch, w).Fill(yValue);
        var uv = dst + (long)pitch * h;
        for (var y = 0; y < h / 2; y++)
            new Span<byte>(uv + (long)y * pitch, w).Fill(uvValue);
    }

    /// <summary>Opaque BGRA (premultiplied, alpha ignored) to a contiguous NV12 buffer of stride w.</summary>
    public static byte[] FromBgra(byte* bgra, int bgraStride, int w, int h)
    {
        var nv12 = new byte[w * h * 3 / 2];
        for (var y = 0; y < h; y++)
        {
            var p = bgra + (long)y * bgraStride;
            var row = y * w;
            for (var x = 0; x < w; x++, p += 4)
                nv12[row + x] = (byte)(16 + ((47 * p[2] + 157 * p[1] + 16 * p[0] + 128) >> 8));
        }

        var uvBase = w * h;
        for (var y = 0; y < h / 2; y++)
        {
            var p0 = bgra + (long)(2 * y) * bgraStride;
            var p1 = p0 + bgraStride;
            for (var x = 0; x < w / 2; x++)
            {
                var i = x * 8;
                int b = p0[i] + p0[i + 4] + p1[i] + p1[i + 4];
                int g = p0[i + 1] + p0[i + 5] + p1[i + 1] + p1[i + 5];
                int r = p0[i + 2] + p0[i + 6] + p1[i + 2] + p1[i + 6];
                // sums of 4 pixels: >> 10 = average (>> 2) and fixed point (>> 8)
                nv12[uvBase + y * w + 2 * x] = Clamp(128 + ((-26 * r - 87 * g + 112 * b + 512) >> 10));
                nv12[uvBase + y * w + 2 * x + 1] = Clamp(128 + ((112 * r - 102 * g - 10 * b + 512) >> 10));
            }
        }
        return nv12;
    }

    private static byte Clamp(int v) => (byte)Math.Clamp(v, 16, 240);
}
