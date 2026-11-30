using System.Reflection;
using System.Runtime.InteropServices;

namespace Flower.Server.Services;

// This process replacing itself: with the same build, for a restart, or with
// another one, for an update.
//
// On Unix through execv, which keeps the process id. That is what makes it
// work wherever the server was started from: in a container it stays PID 1, so
// the container never stops and no restart policy is needed, and under systemd
// or in a terminal the thing that started it sees nothing. Windows has no such
// call, so there the new process is a child this one waits for.
public interface IServerProcess
{
    // Whether this is a server that was started as one; not the case inside a
    // test host, which must never be replaced.
    bool CanRelaunch { get; }

    // Runs `serverDll`, or this same build when null, in this process's place.
    // Returns only where that failed or (Windows) the replacement has ended.
    int Relaunch(string? serverDll = null);
}

public sealed class ServerProcess(string[] args) : IServerProcess
{
    // Issued once, for the start it was asked for on.
    private const string PairingCodeFlag = "--pairing-code";

    public bool CanRelaunch => Assembly.GetEntryAssembly() == typeof(ServerProcess).Assembly && Environment.ProcessPath != null;

    public int Relaunch(string? serverDll = null)
    {
        var command = Command(Environment.ProcessPath!, typeof(ServerProcess).Assembly.Location, RuntimeHost(), serverDll, args);
        return OperatingSystem.IsWindows() ? RunChild(command) : Exec(command);
    }

    // `dotnet X.dll` starts `dotnet` with the dll as its first argument; an
    // apphost is the program itself, and only ever runs its own build.
    internal static string[] Command(string processPath, string ownDll, string host, string? serverDll, string[] args)
    {
        var rest = args.Where(a => a != PairingCodeFlag);
        var isHost = Path.GetFileNameWithoutExtension(processPath).Equals("dotnet", StringComparison.OrdinalIgnoreCase);
        if (serverDll is null && !isHost)
            return [processPath, .. rest];

        return [isHost ? processPath : host, serverDll ?? ownDll, .. rest];
    }

    // The dotnet this process's runtime came with: <root>/shared/<name>/<version>/.
    private static string RuntimeHost() => Path.GetFullPath(Path.Combine(
        RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..", OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"));

    private static int Exec(string[] command)
    {
        // Ends with a null, as execv wants.
        var argv = new nint[command.Length + 1];
        for (var i = 0; i < command.Length; i++)
            argv[i] = Marshal.StringToCoTaskMemUTF8(command[i]);

        Console.Out.Flush();
        execv(command[0], argv);
        // Still here, so it failed. Exiting lets whatever started this server
        // start it again.
        Console.Error.WriteLine($"Could not start {string.Join(' ', command)}: {Marshal.GetLastPInvokeErrorMessage()}");
        return 1;
    }

    private static int RunChild(string[] command)
    {
        // Ctrl+C reaches the child too, which is the one to stop.
        Console.CancelKeyPress += (_, e) => e.Cancel = true;
        var start = new System.Diagnostics.ProcessStartInfo(command[0]) { UseShellExecute = false };
        foreach (var argument in command[1..])
            start.ArgumentList.Add(argument);
        using var child = System.Diagnostics.Process.Start(start);
        child?.WaitForExit();
        return child?.ExitCode ?? 1;
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int execv([MarshalAs(UnmanagedType.LPUTF8Str)] string path, nint[] argv);
}
