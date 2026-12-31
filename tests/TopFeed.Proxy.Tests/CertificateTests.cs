using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TopFeed.Proxy.Link;
using TopFeed.Sources.Security;

namespace TopFeed.Proxy.Tests;

/// <summary>Real TLS connections to a server whose certificate no authority vouches for.</summary>
public sealed class CertificateTests
{
    private static X509Certificate2 Certificate(RSA key, string name = "topfeed.example.ch")
    {
        var request = new CertificateRequest($"CN={name}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var made = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        return X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pfx), null);
    }

    private static async Task<(WebApplication Server, string Url)> ServeAsync(X509Certificate2 certificate, Action asked)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrelHttpsConfiguration().ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0, l => l.UseHttps(certificate)));
        var app = builder.Build();
        app.Run(ctx =>
        {
            if (ctx.Request.Headers.ContainsKey(ProxyProtocol.SecretHeader)) asked();
            return ctx.Response.WriteAsync("x");
        });
        await app.StartAsync();
        return (app, app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
    }

    [Fact]
    public async Task Only_the_key_an_admin_confirmed_gets_the_secret()
    {
        await using var proxy = new ProxyHost(new FakeTopFeed());
        var connections = new TopFeedConnections(proxy.Services.GetRequiredService<TrustedCaStore>());
        using var client = new TopFeedClient(proxy.Connection, connections);
        using var key = RSA.Create(2048);
        using var other = RSA.Create(2048);
        using var first = Certificate(key);
        using var renewed = Certificate(key, "another-name.example.ch");
        using var foreign = Certificate(other);
        var secrets = 0;
        void Asked() => secrets++;

        async Task<string> ContactAsync(string url, string? trusted)
        {
            await proxy.Connection.SaveAsync(url, "OT", null, trusted, "admin");
            return (await Assert.ThrowsAsync<TopFeedException>(() => client.CheckInAsync(new() { Name = "OT" }, default))).Message;
        }

        var (server, url) = await ServeAsync(first, Asked);
        SeenCertificate seen;
        await using (server)
        {
            seen = (await client.LookAsync(url, null))!;
            Assert.Equal((false, "CN=topfeed.example.ch", ServerCertificateService.Sha256(first), 0), (seen.Trusted, seen.Subject, seen.Sha256, secrets));
            Assert.Contains("not trusted", await ContactAsync(url, null));
            Assert.Contains("not trusted", await ContactAsync(url, ServerCertificateService.KeySha256(foreign)));
            Assert.Equal(0, secrets);
            Assert.Contains("unexpected way", await ContactAsync(url, seen.Key));
            Assert.Equal(1, secrets);
        }
        // TopFeed renewed its certificate, with the same key.
        (server, url) = await ServeAsync(renewed, Asked);
        await using (server) Assert.Contains("unexpected way", await ContactAsync(url, seen.Key));
        Assert.Equal(2, secrets);
        (server, url) = await ServeAsync(foreign, Asked);
        await using (server) Assert.Contains("not trusted", await ContactAsync(url, seen.Key));
        Assert.Equal(2, secrets);
        Assert.Contains("cannot be reached", (await Assert.ThrowsAsync<TopFeedException>(() => client.LookAsync(url, null))).Message);
    }
}
