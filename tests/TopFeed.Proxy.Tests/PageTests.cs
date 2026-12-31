using System.Net;

namespace TopFeed.Proxy.Tests;

public sealed class PageTests
{
    [Theory]
    [InlineData("/", "Status")]
    [InlineData("/integrations", "Integrations")]
    [InlineData("/agents", "Push agents")]
    [InlineData("/connection", "Connection")]
    [InlineData("/certificates", "Certificates")]
    [InlineData("/account", "Account")]
    [InlineData("/audit", "Audit log")]
    public async Task Every_page_opens_for_an_admin_and_for_nobody_else(string path, string title)
    {
        await using (var proxy = new ProxyHost(new FakeTopFeed(), environment: "Development"))
        {
            await proxy.ConnectAsync();
            await proxy.AddAsync();
            await proxy.ContactAsync();
            await proxy.Connection.SaveAgentsAsync(true, "https://proxy.ot.example.ch", "admin");
            using var http = proxy.Browser();
            using var page = await http.GetAsync(path);
            Assert.Equal(HttpStatusCode.OK, page.StatusCode);
            var html = await page.Content.ReadAsStringAsync();
            Assert.Contains($"<h1>{title}</h1>", html);
            Assert.Contains($"<title>{title} · TopFeed proxy</title>", html);
        }
        await using var closed = new ProxyHost(new FakeTopFeed());
        using var stranger = closed.Browser();
        using var answer = await stranger.GetAsync(path);
        Assert.Equal((HttpStatusCode.Redirect, "/login"), (answer.StatusCode, answer.Headers.Location is { } to ? new Uri(new Uri("https://localhost"), to).AbsolutePath : null));
    }

    [Theory]
    [InlineData("/health/live")]
    [InlineData("/app.css")]
    [InlineData("/app.js")]
    [InlineData("/favicon.svg")]
    [InlineData("/lib/imask/imask.min.js")]
    public async Task What_the_sign_in_and_the_container_need_is_open(string path)
    {
        await using var proxy = new ProxyHost(new FakeTopFeed(), environment: "Development");
        using var http = proxy.Browser();
        using var answer = await http.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
    }
}
