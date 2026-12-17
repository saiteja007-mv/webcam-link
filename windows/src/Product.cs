namespace IPhoneCam;

/// <summary>
/// The product's identity, in one place for all C# code (linked into the tray, the virtual camera host and the
/// camera source). Renaming the product = edit this file and the #define block at the top of installer/setup.iss.
/// Namespaces, project names, frame-channel sections, CLSIDs, the Bonjour type and protocol strings are internal
/// and keep their "IPhoneCam" names.
/// </summary>
internal static class Product
{
    public const string Name = "Webcam Link";
    public const string Publisher = "Saiteja Motukuri";

    /// <summary>Windows camera name of the first phone; later phones get " 2", " 3", " 4" (by slot, so always unique).</summary>
    public const string CameraName = "Webcam Link";
    public static string DefaultCameraName(int slot) => slot <= 0 ? CameraName : $"{CameraName} {slot + 1}";

    /// <summary>GitHub "owner/repo" whose latest release "Check for updates" looks at.</summary>
    public const string UpdateRepo = "saiteja007-mv/webcam-link";

    /// <summary>Folder name for user data (%LOCALAPPDATA%\WebcamLink) and the HKCU Run value. Changing it orphans
    /// settings and pairings unless the old name moves to <see cref="LegacyId"/> (the app copies data over once).</summary>
    public const string Id = "WebcamLink";
    /// <summary>The name before the rename: data in %LOCALAPPDATA%\IPhoneCam is copied over once, its Run value removed.</summary>
    public const string LegacyId = "IPhoneCam";
}
