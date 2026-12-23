using System.Linq;

using Flower.ViewModels;

using Xunit;

namespace Flower.Tests.ViewModels.Settings;

public class ServerAddressRowTests
{
    // Plain HTTP goes without saying; HTTPS does not.
    [Theory]
    [InlineData("http://192.168.1.10:4533", "192.168.1.10:4533")]
    [InlineData("https://music.example.com", "https://music.example.com")]
    public void An_address_is_shown_without_what_goes_without_saying(string address, string shown) =>
        Assert.Equal(shown, new ServerAddressRow(address).Display);

    [Theory]
    [InlineData("http://192.168.1.10:4533", ServerAddressKind.LocalNetwork)]
    [InlineData("http://[fd42:801e::7551]:4533", ServerAddressKind.LocalNetwork)]
    [InlineData("http://lambda.local:4533", ServerAddressKind.LocalNetwork)]
    [InlineData("http://100.101.7.42:4533", ServerAddressKind.Tailscale)]
    [InlineData("http://[fd7a:115c:a1e0::1]:4533", ServerAddressKind.Tailscale)]
    [InlineData("http://lambda.tail1234.ts.net:4533", ServerAddressKind.Tailscale)]
    [InlineData("https://82.65.12.9:4534", ServerAddressKind.Internet)]
    [InlineData("https://music.example.com", ServerAddressKind.Internet)]
    public void An_address_says_which_network_it_is_on(string address, ServerAddressKind kind) =>
        Assert.Equal(kind, new ServerAddressRow(address).Kind);

    [Fact]
    public void Addresses_are_grouped_by_form_with_the_nearest_network_first()
    {
        var groups = ServerAddressGroup.From(
        [
            "https://80.43.85.189:4534", "http://[fd42:801e::1962]:4533", "http://100.101.7.42:4533",
            "https://music.example.com", "http://192.168.50.52:4533",
        ]);

        Assert.Equal(["Names", "IPv4", "IPv6"], groups.Select(g => g.Title));
        Assert.Equal(
            ["http://192.168.50.52:4533", "http://100.101.7.42:4533", "https://80.43.85.189:4534"],
            groups[1].Rows.Select(r => r.Address));
    }

    [Fact]
    public void A_form_no_address_has_is_left_out() =>
        Assert.Equal(["IPv4"], ServerAddressGroup.From(["http://192.168.50.52:4533"]).Select(g => g.Title));
}
