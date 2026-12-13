using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using TopFeed.Host.Security;
using TopFeed.Infrastructure.Sync;

namespace TopFeed.Integration.Tests;

[Collection("pipeline")]
public sealed class ReverseProxyTrustTests
{
    private static HttpContext Request(string from, string forwardedFor)
    {
        var ctx = new DefaultHttpContext();
        ctx.Connection.RemoteIpAddress = IPAddress.Parse(from);
        ctx.Request.Scheme = "http";
        ctx.Request.Headers["X-Forwarded-For"] = forwardedFor;
        ctx.Request.Headers["X-Forwarded-Proto"] = "https";
        return ctx;
    }

    [Theory]
    [InlineData("10.0.10.5", true)]
    [InlineData("172.30.50.0/24", true)]
    [InlineData("fd00::/64", true)]
    [InlineData("0.0.0.0/0", false)]
    [InlineData("0.0.0.0", false)]
    [InlineData("10.0.0.0/7", false)]
    [InlineData("proxy.example.ch", false)]
    public void Only_addresses_and_narrow_networks_are_accepted(string entry, bool valid) =>
        Assert.Equal(valid, ReverseProxyTrust.Check(entry) is null);

    [Fact]
    public async Task Headers_count_only_from_a_trusted_proxy_and_a_change_on_the_page_applies_at_once()
    {
        await using var p = await Pipeline.CreateAsync();
        var settings = p.Services.GetRequiredService<SettingsStore>();
        var trust = new ReverseProxyTrust(new ConfigurationBuilder().Build(), settings, NullLoggerFactory.Instance);
        await trust.ReloadAsync();
        Assert.False(trust.Active);

        var untrusted = Request("172.30.50.1", "203.0.113.7");
        trust.Apply(untrusted);
        Assert.Equal("172.30.50.1", untrusted.Connection.RemoteIpAddress!.ToString());
        Assert.Equal("http", untrusted.Request.Scheme);

        await settings.SetAsync(SettingKeys.ReverseProxy, new ReverseProxyConfig { Enabled = true, Trusted = ["172.30.50.0/24", "0.0.0.0/0"] }, "test");
        await trust.ReloadAsync();
        // The entry that would trust everybody is left out.
        Assert.Equal(["172.30.50.0/24"], trust.Trusted.Select(t => t.Address));

        var viaProxy = Request("172.30.50.1", "203.0.113.7");
        trust.Apply(viaProxy);
        Assert.Equal("203.0.113.7", viaProxy.Connection.RemoteIpAddress!.ToString());
        Assert.Equal("https", viaProxy.Request.Scheme);

        var elsewhere = Request("198.51.100.9", "203.0.113.7");
        trust.Apply(elsewhere);
        Assert.Equal("198.51.100.9", elsewhere.Connection.RemoteIpAddress!.ToString());

        await settings.SetAsync(SettingKeys.ReverseProxy, new ReverseProxyConfig { Enabled = false, Trusted = ["172.30.50.0/24"] }, "test");
        await trust.ReloadAsync();
        Assert.False(trust.Active);
    }

    [Fact]
    public async Task The_configuration_and_the_page_are_trusted_together()
    {
        await using var p = await Pipeline.CreateAsync();
        var settings = p.Services.GetRequiredService<SettingsStore>();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ForwardedHeaders:Enabled"] = "true", ["ForwardedHeaders:KnownProxies:0"] = "10.0.10.5",
        }).Build();
        await settings.SetAsync(SettingKeys.ReverseProxy, new ReverseProxyConfig { Enabled = true, Trusted = ["10.0.20.0/24"] }, "test");
        var trust = new ReverseProxyTrust(config, settings, NullLoggerFactory.Instance);
        await trust.ReloadAsync();
        Assert.Equal([("10.0.10.5", "configuration"), ("10.0.20.0/24", "Certificates page")], trust.Trusted.Select(t => (t.Address, t.Origin)));
        var ctx = Request("10.0.10.5", "203.0.113.7");
        trust.Apply(ctx);
        Assert.Equal("203.0.113.7", ctx.Connection.RemoteIpAddress!.ToString());
    }
}
