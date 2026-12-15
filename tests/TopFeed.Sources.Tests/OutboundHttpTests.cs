using Microsoft.Extensions.DependencyInjection;
using TopFeed.Infrastructure.Security;
using TopFeed.Infrastructure.Sources;
using TopFeed.Infrastructure.Sources.Common;

namespace TopFeed.Sources.Tests;

public class OutboundHttpTests
{
    [Fact]
    public void Trusted_handler_keeps_no_cookies_follows_no_redirects_and_recycles_connections()
    {
        // CreateHandler does not touch the database.
        using var handler = new TrustedCaStore(null!).CreateHandler();

        Assert.False(handler.UseCookies);
        Assert.False(handler.AllowAutoRedirect);
        Assert.Equal(TrustedCaStore.ConnectionLifetime, handler.PooledConnectionLifetime);
        Assert.NotNull(handler.SslOptions.RemoteCertificateValidationCallback);
    }

    [Theory]
    [InlineData(SourceHttpClients.VCenter)]
    [InlineData(SourceHttpClients.VCenterInsecure)]
    [InlineData(SourceHttpClients.Graph)]
    [InlineData(SourceHttpClients.Azure)]
    [InlineData(SourceHttpClients.CrowdStrike)]
    [InlineData(SourceHttpClients.Splashtop)]
    public async Task Source_clients_do_not_follow_redirects(string name)
    {
        await using var services = new ServiceCollection().AddTopFeedSources().BuildServiceProvider();
        using var listener = new System.Net.HttpListener();
        var port = FreePort();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        var serve = Task.Run(async () =>
        {
            var context = await listener.GetContextAsync();
            context.Response.StatusCode = 302;
            context.Response.RedirectLocation = $"http://127.0.0.1:{port}/elsewhere";
            context.Response.Close();
        });

        using var request = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}/api");
        request.Headers.Add("vmware-api-session-id", "secret-session");
        using var response = await services.GetRequiredService<IHttpClientFactory>().CreateClient(name).SendAsync(request);
        await serve;

        Assert.Equal(System.Net.HttpStatusCode.Found, response.StatusCode);
    }

    private static int FreePort()
    {
        var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        probe.Start();
        var port = ((System.Net.IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }
}
