namespace IPhoneCam.Media;

/// <summary>Tightly packed NV12 picture: Y plane (Stride x Height) then interleaved UV plane (Stride x Height/2).</summary>
public sealed class Nv12Image
{
    public int Width, Height, Stride;
    public byte[] Data = Array.Empty<byte>();
    public long PtsUs;

    /// <summary>Set the size (Stride = Width) and make sure Data is big enough; the buffer is reused when it already is.</summary>
    public void EnsureSize(int width, int height)
    {
        Width = width;
        Height = height;
        Stride = width;
        int need = checked(Stride * height * 3 / 2);
        if (Data.Length < need) Data = new byte[need];
    }

    public int UvOffset => Stride * Height;
}
