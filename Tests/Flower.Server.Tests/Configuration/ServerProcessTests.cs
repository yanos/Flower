using Flower.Server.Services;

namespace Flower.Server.Tests.Configuration;

// The command a server replaces itself with.
public class ServerProcessTests
{
    private static string[] Command(string processPath, string? serverDll, params string[] args) =>
        ServerProcess.Command(processPath, "/app/Flower.Server.dll", "/usr/share/dotnet/dotnet", serverDll, args);

    [Fact]
    public void A_restart_in_the_image_runs_the_same_build() =>
        Assert.Equal(["/usr/bin/dotnet", "/app/Flower.Server.dll", "--Flower:Alias=Den"],
            Command("/usr/bin/dotnet", null, "--Flower:Alias=Den"));

    [Fact]
    public void An_update_runs_the_new_build_with_the_same_arguments() =>
        Assert.Equal(["/usr/bin/dotnet", "/data/updates/1.1.0/Flower.Server.dll", "--Flower:Alias=Den"],
            Command("/usr/bin/dotnet", "/data/updates/1.1.0/Flower.Server.dll", "--Flower:Alias=Den"));

    [Fact]
    public void A_build_started_by_its_own_executable_restarts_that() =>
        Assert.Equal(["/srv/flower/Flower.Server"], Command("/srv/flower/Flower.Server", null));

    [Fact]
    public void But_updates_through_the_runtimes_dotnet() =>
        Assert.Equal(["/usr/share/dotnet/dotnet", "/data/updates/1.1.0/Flower.Server.dll"],
            Command("/srv/flower/Flower.Server", "/data/updates/1.1.0/Flower.Server.dll"));

    // A new administrator's code is asked for once, not at every restart after.
    [Fact]
    public void The_pairing_code_flag_is_not_carried_over() =>
        Assert.Equal(["/srv/flower/Flower.Server", "--Flower:Alias=Den"],
            Command("/srv/flower/Flower.Server", null, "--Flower:Alias=Den", "--pairing-code"));
}
