using System.Diagnostics;

namespace IPhoneCam.Tray;

/// <summary>Daily log file <c>tray-YYYYMMDD.log</c>. Silent (debug output only) until <see cref="Init"/>, so tests write nothing.</summary>
public static class Log
{
    static readonly object Lock = new();
    static string? _dir;

    public static string? Directory => _dir;

    public static void Init(string dir)
    {
        System.IO.Directory.CreateDirectory(dir);
        _dir = dir;
    }

    public static void Info(string msg) => Write("INFO ", msg);
    public static void Warn(string msg) => Write("WARN ", msg);
    public static void Error(string msg, Exception? e = null) => Write("ERROR", e is null ? msg : $"{msg}: {e.GetType().Name}: {e.Message}");

    /// <summary>Every line written (tests listen here).</summary>
    internal static event Action<string>? Written;

    static void Write(string level, string msg)
    {
        var now = DateTime.Now;
        var line = $"{now:HH:mm:ss.fff} {level} {msg}";
        Debug.WriteLine(line);
        Written?.Invoke(line);
        var dir = _dir;
        if (dir is null) return;
        lock (Lock)
        {
            try { File.AppendAllText(Path.Combine(dir, $"tray-{now:yyyyMMdd}.log"), line + Environment.NewLine); }
            catch (IOException) { }
        }
    }
}
