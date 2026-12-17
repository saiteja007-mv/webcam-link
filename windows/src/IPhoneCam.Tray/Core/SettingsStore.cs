using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using IPhoneCam.Protocol;

namespace IPhoneCam.Tray;

/// <summary>What the tray app remembers about one phone (docs/TRAY.md "Persistence").</summary>
public sealed class PhoneSettings
{
    public string? Name { get; set; }
    /// <summary>Virtual camera / frame channel slot 0..3; -1 = none yet.</summary>
    public int Slot { get; set; } = -1;
    /// <summary>User-given camera name; null = Product.DefaultCameraName(slot).</summary>
    public string? CameraName { get; set; }
    /// <summary>Format for preview-only use (a camera app's demand decides otherwise).</summary>
    public FormatInfo? Format { get; set; }
    /// <summary>"ip:port" typed by the user; used when no USB / Bonjour route is found.</summary>
    public string? ManualAddress { get; set; }
    public bool UseMic { get; set; } = true;
    /// <summary>Render endpoint id; null = the "CABLE Input" device if present.</summary>
    public string? AudioDeviceId { get; set; }
    public bool AutoConnect { get; set; } = true;
    /// <summary>Camera filter id (IPhoneCam.Media.FrameFilter.All); null = none.</summary>
    public string? FilterId { get; set; }
    /// <summary>0..1, how strongly the filter is applied.</summary>
    public double FilterStrength { get; set; } = 1.0;
    /// <summary>Last control command per cmd name, fields merged; re-applied on every connect.</summary>
    public ConcurrentDictionary<string, JsonElement> Controls { get; set; } = new();

    /// <summary>Merges <paramref name="command"/> into <see cref="Controls"/> under its cmd name (newer fields win).</summary>
    public void RememberControl(string cmd, JsonElement command)
    {
        Controls.AddOrUpdate(cmd, command, (_, old) =>
        {
            if (old.ValueKind != JsonValueKind.Object || command.ValueKind != JsonValueKind.Object) return command;
            var merged = JsonNode.Parse(old.GetRawText())!.AsObject();
            foreach (var p in command.EnumerateObject()) merged[p.Name] = JsonNode.Parse(p.Value.GetRawText());
            return JsonSerializer.SerializeToElement(merged, Json.Options);
        });
    }
}

public sealed class AppSettings
{
    /// <summary>2: version 1 saved formats the mouse wheel picked by accident, so loading a v1 file drops them.</summary>
    public int Version { get; set; } = 2;
    /// <summary>Start the WSL usbmux forwarder (dev convenience; off by default).</summary>
    public bool WslBridge { get; set; }
    /// <summary>The Filter card in the window is folded to one row (all phones).</summary>
    public bool FilterCollapsed { get; set; }
    public Dictionary<string, PhoneSettings> Phones { get; set; } = new();
}

/// <summary>
/// <c>%LOCALAPPDATA%\IPhoneCam\settings.json</c>. A corrupt file gives defaults and is kept as <c>settings.json.bad</c>.
/// Thread-safe; writes are atomic (tmp + move).
/// </summary>
public sealed class SettingsStore
{
    public const int MaxSlots = 4;
    readonly object _lock = new();
    Timer? _saveTimer;

    public string FilePath { get; }
    public AppSettings Data { get; }

    public SettingsStore(string dir)
    {
        Directory.CreateDirectory(dir);
        FilePath = Path.Combine(dir, "settings.json");
        Data = Load(FilePath);
    }

    /// <summary>Pre-rename builds kept their data in %LOCALAPPDATA%\IPhoneCam. When that folder exists and the new one
    /// does not, copy its files (settings, pairings) and logs over; the old folder stays as it was. The copy goes to a
    /// temporary folder first, so an interrupted copy is retried on the next start instead of leaving half the data.</summary>
    internal static bool CopyLegacyData(string oldDir, string newDir)
    {
        if (!Directory.Exists(oldDir) || Directory.Exists(newDir)) return false;
        var tmp = newDir.TrimEnd('\\') + ".copying";
        if (Directory.Exists(tmp)) Directory.Delete(tmp, recursive: true);
        foreach (var sub in new[] { "", "logs" })
        {
            var from = Path.Combine(oldDir, sub);
            if (!Directory.Exists(from)) continue;
            Directory.CreateDirectory(Path.Combine(tmp, sub));
            foreach (var f in Directory.GetFiles(from)) File.Copy(f, Path.Combine(tmp, sub, Path.GetFileName(f)));
        }
        Directory.Move(tmp, newDir);
        return true;
    }

    static AppSettings Load(string path)
    {
        if (!File.Exists(path)) return new();
        try
        {
            var data = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path), Json.Options) ?? throw new JsonException("empty");
            data.Phones ??= new();
            foreach (var p in data.Phones.Values) p.Controls ??= new();
            if (data.Version < 2)
            {
                foreach (var p in data.Phones.Values) p.Format = null; // back to the 1920×1080 @ 30 preview default
                data.Version = 2;
            }
            return data;
        }
        catch (Exception e) when (e is JsonException or NotSupportedException or IOException)
        {
            Log.Warn($"settings.json unreadable ({e.Message}): using defaults, bad copy kept as settings.json.bad");
            try { File.Copy(path, path + ".bad", overwrite: true); } catch (IOException) { }
            return new();
        }
    }

    public PhoneSettings Phone(string phoneId)
    {
        lock (_lock)
        {
            if (!Data.Phones.TryGetValue(phoneId, out var p)) Data.Phones[phoneId] = p = new PhoneSettings();
            return p;
        }
    }

    public bool TryGetPhone(string phoneId, out PhoneSettings settings)
    {
        lock (_lock) return Data.Phones.TryGetValue(phoneId, out settings!);
    }

    public void Remove(string phoneId)
    {
        lock (_lock) Data.Phones.Remove(phoneId);
        Save();
    }

    /// <summary>The phone's slot, assigning the lowest free one (0..3) the first time. -1 when all four are taken.</summary>
    public int AssignSlot(string phoneId)
    {
        lock (_lock)
        {
            var p = Phone(phoneId);
            if (p.Slot is >= 0 and < MaxSlots) return p.Slot;
            var used = Data.Phones.Where(kv => kv.Key != phoneId).Select(kv => kv.Value.Slot).ToHashSet();
            p.Slot = Enumerable.Range(0, MaxSlots).FirstOrDefault(s => !used.Contains(s), -1);
        }
        Save();
        return Phone(phoneId).Slot;
    }

    public static string DefaultCameraName(int slot) => Product.DefaultCameraName(slot);

    public void Save()
    {
        byte[] bytes;
        lock (_lock) bytes = JsonSerializer.SerializeToUtf8Bytes(Data, new JsonSerializerOptions(Json.Options) { WriteIndented = true });
        lock (FilePath)
        {
            try
            {
                var tmp = FilePath + ".tmp";
                File.WriteAllBytes(tmp, bytes);
                File.Move(tmp, FilePath, overwrite: true);
            }
            catch (IOException e) { Log.Error("saving settings failed", e); }
        }
    }

    /// <summary>Coalesces bursts (slider drags) into one write a second later.</summary>
    public void SaveSoon()
    {
        lock (_lock)
        {
            if (_saveTimer is not null) return;
            _saveTimer = new Timer(_ =>
            {
                lock (_lock) { _saveTimer?.Dispose(); _saveTimer = null; }
                Save();
            }, null, 1000, Timeout.Infinite);
        }
    }
}
