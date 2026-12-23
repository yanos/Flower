namespace Flower.Server.Services;

// Asked for by an administrator (AdminEndpoints) or by an update that has been
// put in place (ServerUpdates). Only stops the host; Program.cs, once it has
// stopped and everything is closed, replaces the process (IServerProcess).
public sealed class ServerRestart(IHostApplicationLifetime lifetime, IServerProcess process, TimeProvider time)
{
    // So the answer to the request that asked for it is sent first.
    private static readonly TimeSpan Delay = TimeSpan.FromMilliseconds(500);

    private int _requested;

    // Tells a client that polls across a restart which side of it answered.
    public string InstanceId { get; } = Guid.NewGuid().ToString("N");

    public DateTimeOffset StartedAt { get; } = time.GetUtcNow();

    public bool CanRestart => process.CanRelaunch;

    public bool IsRequested => _requested != 0;

    public string? ServerDll { get; private set; }

    public void Request(string? serverDll = null)
    {
        if (Interlocked.Exchange(ref _requested, 1) != 0)
            return;

        ServerDll = serverDll;
        _ = Task.Run(async () =>
        {
            await Task.Delay(Delay);
            lifetime.StopApplication();
        });
    }
}
