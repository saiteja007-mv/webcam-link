namespace IPhoneCam.Source;

/// <summary>
/// Decides what each output frame shows (docs/FRAMECHANNEL.md, "Cards"): the newest channel frame, scaled to the
/// output size if needed, or a status card. Never throws, never leaves a frame unwritten. One thread at a time.
/// </summary>
internal sealed unsafe class FrameComposer : IDisposable
{
    private const long FrameFreshUs = 1_000_000;
    private const long KeepLastFrameUs = 2_000_000; // once video showed, ride out a short gap (Wi-Fi hiccup)
    private const long ReopenEveryUs = 2_000_000;
    private const string ConnectTitle = "Connect your phone";
    private const string ConnectSub = "Open " + Product.Name + " on the phone and the " + Product.Name + " app on this PC";
    private const string PausedDefault = Product.Name + " is paused on the phone — open the app to continue";

    private readonly int _slot;
    private readonly CardRenderer _cards = new();
    private readonly Nv12 _nv12 = new();
    private FrameChannelReader? _reader;
    private long _nextOpenUs;
    private byte[] _frame = new byte[FrameChannelLayout.MaxImageBytes];   // last good frame
    private byte[] _scratch = new byte[FrameChannelLayout.MaxImageBytes]; // read target (garbage if torn)
    private FrameInfo _info;
    private bool _hasFrame;
    private bool _shownFrame; // a channel frame was shown since Begin
    private int _width, _height, _fpsNum, _fpsDen;
    private bool _streaming;

    public FrameComposer(int slot)
    {
        _slot = slot;
        EnsureReader(FrameChannelLayout.NowUs()); // create the section early so the tray app finds it
    }

    private void EnsureReader(long nowUs)
    {
        if (_reader != null || nowUs < _nextOpenUs)
            return;
        try
        {
            _reader = FrameChannelReader.CreateOrOpen(_slot);
            ComHosting.Trace($"channel {_reader.Name}");
        }
        catch (Exception e)
        {
            _nextOpenUs = nowUs + ReopenEveryUs;
            ComHosting.Trace($"channel slot {_slot}: {e.Message}");
        }
    }

    public void Begin(int width, int height, int fpsNum, int fpsDen)
    {
        (_width, _height, _fpsNum, _fpsDen) = (width, height, fpsNum, fpsDen);
        _streaming = true;
        _shownFrame = false;
        try { _reader?.PublishDemand(width, height, fpsNum, fpsDen); } catch { /* channel gone: Render retries */ }
    }

    public void End()
    {
        _streaming = false;
        try { _reader?.ClearDemand(); } catch { }
    }

    public void Render(nint dst, int pitch, int width, int height)
    {
        var p = (byte*)dst;
        try
        {
            var nowUs = FrameChannelLayout.NowUs();
            EnsureReader(nowUs);
            var reader = _reader;
            if (reader == null)
            {
                _cards.Draw(ConnectTitle, ConnectSub, p, pitch, width, height);
                return;
            }

            if (_streaming)
                reader.PublishDemand(_width, _height, _fpsNum, _fpsDen);
            if (reader.TryReadLatest(_scratch, out var info))
            {
                (_frame, _scratch) = (_scratch, _frame);
                _info = info;
                _hasFrame = true;
            }

            switch (reader.WriterState(nowUs))
            {
                case ChannelState.Live:
                    // A fresh frame, or a briefly stale one once video has shown; else the phone is still starting.
                    var age = _hasFrame ? nowUs - Math.Min(_info.PtsUs, nowUs) : long.MaxValue;
                    if (age <= FrameFreshUs || (_shownFrame && age < KeepLastFrameUs))
                    {
                        _nv12.Blit(_frame, _info.Width, _info.Height, _info.Stride, p, pitch, width, height);
                        _shownFrame = true;
                        return;
                    }
                    var device = reader.DeviceName;
                    _cards.Draw(device.Length > 0 ? $"Starting camera on {device}…" : "Starting camera…", "", p, pitch, width, height);
                    return;

                case ChannelState.Paused:
                    _cards.Draw(Paused(reader), "", p, pitch, width, height);
                    return;

                case ChannelState.Connecting:
                    var name = reader.DeviceName;
                    _cards.Draw($"Connecting to {(name.Length > 0 ? name : "your phone")}…", "", p, pitch, width, height);
                    return;

                default: // None, Disconnected, stale writer heartbeat
                    _cards.Draw(ConnectTitle, ConnectSub, p, pitch, width, height);
                    return;
            }
        }
        catch (Exception e)
        {
            ComHosting.Trace(e.ToString());
            Nv12.Fill(p, pitch, width, height, 38, Nv12.NeutralUV);
        }
    }

    private static string Paused(FrameChannelReader reader)
    {
        var text = reader.StatusText;
        return text.Length > 0 ? text : PausedDefault;
    }

    public void Dispose()
    {
        End();
        Interlocked.Exchange(ref _reader, null)?.Dispose();
        _cards.Dispose();
    }
}
