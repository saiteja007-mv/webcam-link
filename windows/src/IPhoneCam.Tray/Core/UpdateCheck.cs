using System.Net.Http;
using System.Text.Json;

namespace IPhoneCam.Tray;

/// <summary>"Check for updates": reads the latest GitHub release of <see cref="Product.UpdateRepo"/>. Never downloads.</summary>
public static class UpdateCheck
{
    public sealed record Release(Version Version, string Url);

    /// <summary>This build's version (the tray project's &lt;Version&gt;), as major.minor.patch.</summary>
    public static Version Current { get; } = typeof(UpdateCheck).Assembly.GetName().Version is { } v
        ? new Version(v.Major, v.Minor, Math.Max(v.Build, 0)) : new Version(0, 0, 0);

    /// <summary>The latest release, or null when it can't be read (offline, private repo, rate limit). Never throws.</summary>
    public static async Task<Release?> LatestAsync(HttpMessageHandler? handler = null, CancellationToken ct = default)
    {
        try
        {
            using var http = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
            http.Timeout = TimeSpan.FromSeconds(10);
            http.DefaultRequestHeaders.UserAgent.ParseAdd($"{Product.Id}-tray/{Current}"); // GitHub requires one
            http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
            using var r = await http.GetAsync($"https://api.github.com/repos/{Product.UpdateRepo}/releases/latest", ct);
            if (!r.IsSuccessStatusCode) { Log.Info($"update check: HTTP {(int)r.StatusCode}"); return null; }
            using var doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync(ct));
            var root = doc.RootElement;
            var version = ParseVersion(root.GetProperty("tag_name").GetString());
            var url = root.GetProperty("html_url").GetString();
            return version is not null && url is not null ? new Release(version, url) : null;
        }
        catch (Exception e) { Log.Info($"update check failed: {e.Message}"); return null; } // quiet by design
    }

    /// <summary>"v1.2.3" or "1.2.3-beta" → 1.2.3; anything else → null.</summary>
    internal static Version? ParseVersion(string? tag)
    {
        var s = tag?.Trim().TrimStart('v', 'V');
        if (s is null) return null;
        int dash = s.IndexOfAny(['-', '+']);
        if (dash >= 0) s = s[..dash];
        return Version.TryParse(s, out var v) ? new Version(v.Major, v.Minor, Math.Max(v.Build, 0)) : null;
    }
}
