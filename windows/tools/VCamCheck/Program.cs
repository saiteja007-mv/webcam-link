using IPhoneCam.FrameChannel;
using IPhoneCam.VirtualCamera;

var slot = args.Length > 0 ? int.Parse(args[0]) : 0;
var name = args.Length > 1 ? args[1] : "iPhone Cam";

if (!VirtualCameraHost.IsSourceRegistered(slot))
{
    Console.WriteLine($"Source for slot {slot} ({FrameChannelLayout.SlotClsid(slot):B}) is not registered.");
    Console.WriteLine(@"Run scripts\register-source.ps1 first (it asks for admin once).");
    return 1;
}

try
{
    using var camera = new VirtualCameraHost(slot, name);
    camera.Start();
    Console.WriteLine($"Virtual camera \"{name}\" (slot {slot}) is running.");
    Console.WriteLine("Open the Windows Camera app and pick it: with no tray app you should see the \"Connect your phone\" card.");
    Console.WriteLine("Press Enter to remove the camera and exit.");
    Console.ReadLine();
    return 0;
}
catch (Exception e)
{
    Console.WriteLine($"Could not start the virtual camera: {e.Message}");
    return 2;
}
