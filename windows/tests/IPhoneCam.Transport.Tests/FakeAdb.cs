namespace IPhoneCam.Transport.Tests;

/// <summary>A stand-in adb: a .cmd that answers from files, so the code under test runs a real process.</summary>
sealed class FakeAdb : IDisposable
{
    public string Dir { get; } = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "fakeadb-" + Guid.NewGuid().ToString("N")[..8])).FullName;
    public string Exe => Path.Combine(Dir, "adb.cmd");
    public string[] Calls => File.Exists(Path.Combine(Dir, "calls.log")) ? File.ReadAllLines(Path.Combine(Dir, "calls.log")) : [];

    public FakeAdb()
    {
        File.WriteAllText(Exe, """
            @echo off
            (echo %*)>>"%~dp0calls.log"
            if "%1"=="devices" goto devices
            if "%1"=="-s" goto serial
            if "%1"=="forward" goto list
            exit /b 1
            :devices
            echo * daemon not running; starting now at tcp:5037
            echo List of devices attached
            type "%~dp0devices.txt"
            exit /b 0
            :list
            if exist "%~dp0forwards.txt" type "%~dp0forwards.txt"
            exit /b 0
            :serial
            if not "%3"=="forward" exit /b 1
            if "%4"=="--remove" exit /b 0
            set /p P=<"%~dp0port.%2.txt"
            (echo %2 tcp:%P% %5)>>"%~dp0forwards.txt"
            echo %P%
            exit /b 0
            """);
        Devices();
    }

    /// <summary>Lines exactly as adb prints them, e.g. "SER1 device product:x model:Pixel_8".</summary>
    public void Devices(params string[] lines) => File.WriteAllText(Path.Combine(Dir, "devices.txt"), string.Concat(lines.Select(l => l + "\r\n")));
    public void PortFor(string serial, int port) => File.WriteAllText(Path.Combine(Dir, $"port.{serial}.txt"), port.ToString());

    public void Dispose() { try { Directory.Delete(Dir, true); } catch { } }
}
