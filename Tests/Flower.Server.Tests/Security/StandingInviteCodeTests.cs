using Flower.Server.Services;

namespace Flower.Server.Tests.Security;

// The one code that is meant to be used again and again, by a public demo
// server's visitors.
public class StandingInviteCodeTests
{
    private const string Standing = "0f8a2c5e7b914d3680ace1b2d4f69753";

    private readonly DateTimeOffset _now = DateTimeOffset.UtcNow;

    [Fact]
    public void It_pairs_any_number_of_devices_long_after_a_code_would_expire()
    {
        var codes = new PairingCodeService(Standing);

        Assert.True(codes.TryConsume(Standing, _now, out _, out _));
        Assert.True(codes.TryConsume(Standing, _now.AddDays(90), out _, out _));
    }

    [Fact]
    public void It_never_grants_administration()
    {
        var codes = new PairingCodeService(Standing);
        codes.GenerateCode(grantsAdmin: true);

        Assert.True(codes.TryConsume(Standing, _now, out var grantsAdmin, out _));
        Assert.False(grantsAdmin);
    }

    // Anyone can reach a demo server, so anyone could otherwise shut
    // reviewers out with twenty wrong codes.
    [Fact]
    public void Wrong_codes_cancel_the_others_but_not_this_one()
    {
        var codes = new PairingCodeService(Standing);
        var (oneTime, _) = codes.GenerateCode();
        for (var i = 0; i < PairingCodeService.MaxWrongCodes; i++)
            codes.TryConsume("WRONGCODE", _now, out _, out _);

        Assert.False(codes.TryConsume(oneTime, _now, out _, out _));
        Assert.True(codes.TryConsume(Standing, _now, out _, out _));
    }

    [Theory]
    [InlineData("K7QXM")]
    [InlineData("abcd-efgh-ijkl")]
    [InlineData("0f8a2c5e7b914d3680ace1b2/4f69753")]
    public void A_code_that_is_short_or_would_not_survive_a_link_is_refused(string code)
    {
        Assert.NotNull(PairingCodeService.StandingCodeProblem(code));
        Assert.False(new PairingCodeService(code).TryConsume(code, _now, out _, out _));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void With_none_configured_there_is_none(string? configured)
    {
        var codes = new PairingCodeService(configured);

        Assert.False(codes.HasStandingCode);
        Assert.Null(PairingCodeService.StandingCodeProblem(configured));
        Assert.False(codes.TryConsume(configured, _now, out _, out _));
        Assert.False(codes.TryConsume("-", _now, out _, out _));
    }
}
