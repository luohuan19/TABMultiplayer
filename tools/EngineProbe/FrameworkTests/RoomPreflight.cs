// Compile with .NET Framework for x64 in a disposable directory containing
// only our trusted JoinRoom.exe and TABMP.Multiplayer.dll. No game, room,
// account or display is needed. The launcher gets a fresh AppDomain on each
// invocation, including the separate old-version rejection check.
using System;
using System.IO;
using System.Reflection;

internal static class RoomPreflight
{
    const BindingFlags Methods = BindingFlags.Static | BindingFlags.NonPublic;

    public static int Main(string[] args)
    {
        var root = AppDomain.CurrentDomain.BaseDirectory;
        Environment.SetEnvironmentVariable("TABMP_NATIVE_ROOM", "1");
        var launcher = Assembly.LoadFrom(Path.Combine(root, "JoinRoom.exe"));
        var room = launcher.GetType("JoinRoom", true);
        if (args.Length == 0)
        {
            // Exercise the real reflection-only scan and the retry path.
            // In particular, no DXVision assembly can be preloaded here.
            var check = room.GetMethod("CheckHostComponents", Methods);
            check.Invoke(null, null);
            check.Invoke(null, null);
            Console.WriteLine("PASS  host preflight and retry " + launcher.GetName().Version);
            return 0;
        }
        if (args.Length != 2 || args[0] != "--reject")
            throw new ArgumentException("Expected no arguments or --reject previous.dll");
        var image = File.ReadAllBytes(args[1]);
        try
        {
            room.GetMethod("ModVersion", Methods).Invoke(null, new object[] { image });
        }
        catch (TargetInvocationException error)
        {
            if (!(error.InnerException is InvalidDataException)) throw;
            Console.WriteLine("PASS  incompatible component rejected");
            return 0;
        }
        throw new InvalidOperationException("Accepted an incompatible game module");
    }
}
