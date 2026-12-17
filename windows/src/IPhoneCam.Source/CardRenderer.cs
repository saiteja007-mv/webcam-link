// Card drawing uses the Direct2D (WIC render target) + DirectWrite approach of VCamNetSampleSourceAOT's
// FrameGenerator by Simon Mourier (MIT, see LICENSE-VCamNetSample.txt).
namespace IPhoneCam.Source;

/// <summary>Draws the status cards of docs/FRAMECHANNEL.md as NV12, cached per (text, size).</summary>
internal sealed unsafe class CardRenderer : IDisposable
{
    private readonly Dictionary<(string Title, string Sub, int W, int H), byte[]> _cache = [];
    private IComObject<IDWriteFactory>? _dwrite;

    public void Draw(string title, string sub, byte* dst, int pitch, int w, int h)
    {
        var key = (title, sub, w, h);
        if (!_cache.TryGetValue(key, out var nv12))
        {
            if (_cache.Count >= 8)
                _cache.Clear();
            nv12 = Render(title, sub, w, h);
            _cache[key] = nv12;
        }

        fixed (byte* src = nv12)
        {
            for (var y = 0; y < h * 3 / 2; y++)
                Buffer.MemoryCopy(src + (long)y * w, dst + (long)y * pitch, w, w);
        }
    }

    private byte[] Render(string title, string sub, int w, int h)
    {
        try
        {
            using var factory = D2D1Functions.D2D1CreateFactory(D2D1_FACTORY_TYPE.D2D1_FACTORY_TYPE_SINGLE_THREADED);
            using var bitmap = WicImagingFactory.CreateBitmap((uint)w, (uint)h, Constants.GUID_WICPixelFormat32bppPBGRA, WICBitmapCreateCacheOption.WICBitmapCacheOnDemand);
            using var target = factory.CreateWicBitmapRenderTarget(bitmap, new D2D1_RENDER_TARGET_PROPERTIES
            {
                pixelFormat = new D2D1_PIXEL_FORMAT
                {
                    alphaMode = D2D1_ALPHA_MODE.D2D1_ALPHA_MODE_PREMULTIPLIED,
                    format = DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM,
                },
            });
            using var white = target.CreateSolidColorBrush(new D3DCOLORVALUE(1f, 1f, 1f));
            using var light = target.CreateSolidColorBrush(new D3DCOLORVALUE(0.78f, 0.78f, 0.80f));
            _dwrite ??= DWriteFunctions.DWriteCreateFactory(DWRITE_FACTORY_TYPE.DWRITE_FACTORY_TYPE_SHARED);

            // sizes relative to the frame height: 48 px title / 21 px line at 720p
            var maxWidth = w * 0.8f;
            using var titleLayout = Layout(title, h / 15f, DWRITE_FONT_WEIGHT.DWRITE_FONT_WEIGHT_SEMI_BOLD, maxWidth, h);
            titleLayout.Object.GetMetrics(out var tm).ThrowOnError();
            using var subLayout = sub.Length > 0 ? Layout(sub, h / 34f, DWRITE_FONT_WEIGHT.DWRITE_FONT_WEIGHT_NORMAL, maxWidth, h) : null;
            DWRITE_TEXT_METRICS sm = default;
            subLayout?.Object.GetMetrics(out sm).ThrowOnError();
            var gap = subLayout != null ? h / 40f : 0;
            var top = (h - (tm.height + gap + sm.height)) / 2;

            target.BeginDraw();
            target.Clear(new D3DCOLORVALUE(0.15f, 0.15f, 0.16f));
            target.DrawTextLayout(new D2D_POINT_2F(w * 0.1f, top), titleLayout, white, D2D1_DRAW_TEXT_OPTIONS.D2D1_DRAW_TEXT_OPTIONS_NONE);
            if (subLayout != null)
                target.DrawTextLayout(new D2D_POINT_2F(w * 0.1f, top + tm.height + gap), subLayout, light, D2D1_DRAW_TEXT_OPTIONS.D2D1_DRAW_TEXT_OPTIONS_NONE);
            target.EndDraw();

            using var locked = bitmap.Lock(WICBitmapLockFlags.WICBitmapLockRead);
            locked.Object.GetStride(out var stride).ThrowOnError();
            locked.Object.GetDataPointer(out _, out var pixels).ThrowOnError();
            return Nv12.FromBgra((byte*)pixels, (int)stride, w, h);
        }
        catch (Exception e)
        {
            // never fail a frame over a card: plain dark grey still reads as "no picture"
            ComHosting.Trace($"card '{title}' {w}x{h}: {e}");
            var plain = new byte[w * h * 3 / 2];
            plain.AsSpan(0, w * h).Fill(38);
            plain.AsSpan(w * h).Fill(Nv12.NeutralUV);
            return plain;
        }
    }

    private IComObject<IDWriteTextLayout> Layout(string text, float size, DWRITE_FONT_WEIGHT weight, float maxWidth, float maxHeight)
    {
        using var format = _dwrite!.CreateTextFormat("Segoe UI", size, null!, weight);
        format.Object.SetTextAlignment(DWRITE_TEXT_ALIGNMENT.DWRITE_TEXT_ALIGNMENT_CENTER).ThrowOnError();
        format.Object.SetWordWrapping(DWRITE_WORD_WRAPPING.DWRITE_WORD_WRAPPING_WRAP).ThrowOnError();
        return _dwrite!.CreateTextLayout(format, text, text.Length, maxWidth, maxHeight);
    }

    public void Dispose()
    {
        _cache.Clear();
        Interlocked.Exchange(ref _dwrite, null)?.Dispose();
    }
}
