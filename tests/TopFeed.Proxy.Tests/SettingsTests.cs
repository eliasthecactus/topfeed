using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using TopFeed.Proxy.Link;

namespace TopFeed.Proxy.Tests;

public sealed class SettingsTests
{
    [Fact]
    public async Task Another_TopFeed_never_gets_the_secret_this_one_knows()
    {
        await using var proxy = new ProxyHost(new FakeTopFeed());
        var c = proxy.Connection;
        Assert.Null(c.Secret);
        await c.SaveAsync("https://topfeed.example.ch/", "OT", null, null, "admin");
        Assert.Equal("https://topfeed.example.ch", c.Settings.Url);
        var first = c.Secret;
        Assert.True(ProxyProtocol.LooksLikeSecret(first));
        await c.SaveAsync("https://TOPFEED.example.ch", "Renamed", "http://proxy.example.ch:3128", new string('a', 64), "admin");
        Assert.Equal((first, "Renamed", "admin"), (c.Secret, c.Settings.Name, c.Settings.TrustedBy));
        await c.SaveAgentsAsync(true, "https://proxy.ot.example.ch/", "admin");
        Assert.Equal(("https://proxy.ot.example.ch", first), (c.Settings.AgentAddress, c.Secret));
        await c.SaveAsync("https://topfeed.example.ch:8443", "Renamed", null, null, "admin");
        Assert.NotEqual(first, c.Secret);
        Assert.True(ProxyProtocol.LooksLikeSecret(c.Secret));
    }

    [Theory]
    [InlineData("")]
    [InlineData("topfeed.example.ch")]
    [InlineData("http://topfeed.example.ch")]
    [InlineData("https://topfeed.example.ch/login")]
    [InlineData("https://topfeed.example.ch/?a=b")]
    [InlineData("https://user@topfeed.example.ch")]
    [InlineData("ftp://topfeed.example.ch")]
    public async Task An_address_that_cannot_be_TopFeed_is_refused(string url)
    {
        await using var proxy = new ProxyHost(new FakeTopFeed());
        Assert.NotNull(proxy.Connection.CheckUrl(url));
        await Assert.ThrowsAsync<InvalidOperationException>(() => proxy.Connection.SaveAsync(url, "OT", null, null, "admin"));
        Assert.Null(proxy.Connection.Settings.Url);
    }

    [Theory]
    [InlineData("https://proxy.ot.example.ch", true)]
    [InlineData("http://10.20.0.5:8080/", true)]
    [InlineData("https://proxy.ot.example.ch/x", false)]
    [InlineData("https://proxy'; rm -rf /", false)]
    [InlineData("https://proxy.ot.example.ch\n", true)]
    [InlineData("https://$(id).example.ch", false)]
    [InlineData(null, false)]
    public void The_address_for_agents_goes_into_a_shell(string? url, bool ok) => Assert.Equal(ok, ProxyConnection.CheckAgentAddress(url) is null);

    [Fact]
    public async Task Without_its_keys_the_proxy_registers_anew_and_asks_for_the_credentials_again()
    {
        string data, first;
        await using (var proxy = new ProxyHost(new FakeTopFeed()) { KeepData = true })
        {
            data = proxy.Data;
            await proxy.ConnectAsync();
            await proxy.AddAsync();
            first = proxy.Connection.Secret!;
        }
        await using (var same = new ProxyHost(new FakeTopFeed(), data) { KeepData = true }) Assert.Equal(first, same.Connection.Secret);
        Directory.Delete(Path.Combine(data, "keys"), recursive: true);
        var topfeed = new FakeTopFeed();
        await using var again = new ProxyHost(topfeed, data);
        Assert.NotEqual(first, again.Connection.Secret);
        Assert.True(ProxyProtocol.LooksLikeSecret(again.Connection.Secret));
        Assert.Equal("https://localhost", again.Connection.Settings.Url);
        Assert.True(again.Integrations.ConfigOf(Assert.Single(again.Integrations.List)).SecretsUnreadable);
        await again.ContactAsync();
        Assert.Contains("Enter them again", again.Worker.StateOf("vcenter").Last!.Error);
        Assert.Equal(0, topfeed.Count(ProxyProtocol.Snapshots));
    }

    [Fact]
    public async Task The_rules_for_integrations_are_the_ones_of_TopFeed()
    {
        await using var proxy = new ProxyHost(new FakeTopFeed(), environment: "Production");
        var i = proxy.Integrations;
        await proxy.AddAsync("vc");
        Task SaveAsync(string id, IntegrationType type, bool isNew, bool fake = false, string name = "x") =>
            i.SaveAsync(new() { Id = id, Type = type, Name = name, UseFake = fake }, isNew, new Dictionary<string, string>(), "admin");
        await Assert.ThrowsAsync<InvalidOperationException>(() => SaveAsync("vc", IntegrationType.VCenter, true));
        await Assert.ThrowsAsync<InvalidOperationException>(() => SaveAsync("vc", IntegrationType.Intune, false));
        await Assert.ThrowsAsync<InvalidOperationException>(() => SaveAsync("gone", IntegrationType.VCenter, false));
        await Assert.ThrowsAsync<InvalidOperationException>(() => SaveAsync("Not an ID", IntegrationType.VCenter, true));
        await Assert.ThrowsAsync<InvalidOperationException>(() => SaveAsync("noname", IntegrationType.VCenter, true, name: " "));
        await Assert.ThrowsAsync<InvalidOperationException>(() => SaveAsync("demo", IntegrationType.VCenter, true, fake: true));
        foreach (var type in new[] { IntegrationType.Topdesk, IntegrationType.Lenovo, IntegrationType.PushAgent })
            await Assert.ThrowsAsync<InvalidOperationException>(() => SaveAsync("other", type, true));
        Assert.DoesNotContain(IntegrationType.Topdesk, TopFeed.Proxy.Reading.ProxyIntegrations.Types);
        Assert.Contains(IntegrationType.TenableOt, TopFeed.Proxy.Reading.ProxyIntegrations.Types);

        // A secret that is not typed again stays.
        await i.SaveAsync(i.List[0] with { Name = "One" }, false, new Dictionary<string, string> { ["password"] = "a" }, "admin");
        await i.SaveAsync(i.List[0] with { Name = "Two" }, false, new Dictionary<string, string>(), "admin");
        Assert.Equal(("Two", "a"), (i.List[0].Name, i.ConfigOf(i.List[0]).Secrets["password"]));
        await i.DeleteAsync("vc", "admin");
        Assert.Empty(i.List);
    }

    [Fact]
    public void The_keys_of_TopFeed_and_of_a_proxy_do_not_open_each_others_secrets()
    {
        var keys = Directory.CreateTempSubdirectory("topfeed-keys-").FullName;
        try
        {
            SecretProtector With(string application)
            {
                var config = new Microsoft.Extensions.Configuration.ConfigurationManager { ["DataProtection:KeyDirectory"] = keys };
                var services = new ServiceCollection();
                DataProtectionSetup.Configure(services.AddDataProtection(), config, keys, application);
                return ActivatorUtilities.CreateInstance<SecretProtector>(services.BuildServiceProvider());
            }
            var text = With("TopFeed").Protect("secret");
            Assert.Equal("secret", With("TopFeed").Unprotect(text));
            Assert.Throws<System.Security.Cryptography.CryptographicException>(() => With("TopFeed.Proxy").Unprotect(text));
        }
        finally { Directory.Delete(keys, recursive: true); }
    }
}
