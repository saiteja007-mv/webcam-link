using System.Collections.Concurrent;
using IPhoneCam.Media;

namespace IPhoneCam.Tray;

/// <summary>An imported LUT as the gallery lists it. <see cref="Id"/> is "lut:" + file name.</summary>
public sealed record LutEntry(string Id, string Name);

/// <summary>
/// The user's .cube LUTs: copies in <c>%LOCALAPPDATA%\WebcamLink\luts\</c>. Import checks the file first (clear message when it is
/// not usable), listing needs no parsing (the name is the TITLE line or the file name), and a LUT is parsed once, when first used.
/// </summary>
public sealed class LutLibrary
{
    readonly ConcurrentDictionary<string, Lazy<CubeLut?>> _cache = new();

    public LutLibrary(string dir) => Dir = dir;

    public string Dir { get; }

    /// <summary>The list changed (import or remove).</summary>
    public event Action? Changed;

    public IReadOnlyList<LutEntry> Entries()
    {
        if (!Directory.Exists(Dir)) return [];
        return Directory.GetFiles(Dir, "*.cube").OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .Select(f => new LutEntry(FrameFilter.LutPrefix + Path.GetFileName(f), PeekTitle(f))).ToList();
    }

    /// <summary>Checks and copies a .cube file in. Throws <see cref="CubeLutException"/> with a message for the user.</summary>
    public LutEntry Import(string path)
    {
        if (!string.Equals(Path.GetExtension(path), ".cube", StringComparison.OrdinalIgnoreCase)) throw new CubeLutException("Pick a .cube file.");
        var lut = CubeLut.Load(path);                                      // throws with the reason
        Directory.CreateDirectory(Dir);
        var stem = string.Concat(Path.GetFileNameWithoutExtension(path).Where(ch => !Path.GetInvalidFileNameChars().Contains(ch)));
        if (stem.Length == 0) stem = "LUT";
        var name = stem + ".cube";
        for (int i = 2; File.Exists(Path.Combine(Dir, name)); i++) name = $"{stem} ({i}).cube";
        File.Copy(path, Path.Combine(Dir, name));
        var id = FrameFilter.LutPrefix + name;
        _cache[id] = new Lazy<CubeLut?>(lut);
        Changed?.Invoke();
        return new LutEntry(id, string.IsNullOrWhiteSpace(lut.Title) ? stem : lut.Title);
    }

    public void Remove(string id)
    {
        var file = FileOf(id);
        if (file is null) return;
        _cache.TryRemove(id, out _);
        try { File.Delete(file); } catch (IOException) { }
        Changed?.Invoke();
    }

    /// <summary>The parsed LUT, null when the file is gone or no longer valid.</summary>
    public CubeLut? Get(string id)
    {
        var file = FileOf(id);
        if (file is null || !File.Exists(file)) return null;
        return _cache.GetOrAdd(id, _ => new Lazy<CubeLut?>(() =>
        {
            try { return CubeLut.Load(file); }
            catch (Exception e) { Log.Warn($"LUT {id}: {e.Message}"); return null; }
        })).Value;
    }

    string? FileOf(string id)
    {
        if (!id.StartsWith(FrameFilter.LutPrefix, StringComparison.Ordinal)) return null;
        var name = id[FrameFilter.LutPrefix.Length..];
        return name.Length == 0 || name != Path.GetFileName(name) ? null : Path.Combine(Dir, name);   // never leaves the folder
    }

    static string PeekTitle(string file)
    {
        var fallback = Path.GetFileNameWithoutExtension(file);
        try
        {
            foreach (var raw in File.ReadLines(file).Take(60))
            {
                var line = raw.Trim();
                if (line.StartsWith("TITLE", StringComparison.Ordinal))
                {
                    var t = line[5..].Trim().Trim('"');
                    if (t.Length > 0) return t;
                }
                else if (line.Length > 0 && !line.StartsWith('#') && !char.IsLetter(line[0])) break;
            }
        }
        catch (IOException) { }
        return fallback;
    }
}
