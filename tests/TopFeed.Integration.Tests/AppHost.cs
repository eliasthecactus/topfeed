using System.Net;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using TopFeed.Host.Jobs;
using TopFeed.Host.Security;
using TopFeed.Infrastructure.Sync;

namespace TopFeed.Integration.Tests;

/// <summary>The whole application on the database of a <see cref="Pipeline"/>, as in production, without the scheduler.</summary>
internal sealed class AppHost(string connectionString) : WebApplicationFactory<Program>
{
    public const string AddressHeader = "X-Test-Address";

    private readonly string _keys = Directory.CreateTempSubdirectory("topfeed-keys-").FullName;

    /// <summary>The test server has no connections, so the address of the sender comes from a header.</summary>
    private sealed class AddressFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((ctx, go) =>
            {
                if (ctx.Request.Headers.TryGetValue(AddressHeader, out var address)) ctx.Connection.RemoteIpAddress = IPAddress.Parse(address.ToString());
                return go(ctx);
            });
            next(app);
        };
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Production");
        builder.UseSetting("ConnectionStrings:TopFeed", connectionString);
        builder.UseSetting("DataProtection:KeyDirectory", _keys);
        builder.UseSetting("LocalAdmin:Password", Convert.ToHexString(RandomNumberGenerator.GetBytes(16)) + "-aZ");
        builder.ConfigureTestServices(s =>
        {
            s.Remove(s.Single(d => d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(SchedulerService)));
            s.AddSingleton<IStartupFilter, AddressFilter>();
        });
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        Directory.Delete(_keys, recursive: true);
    }

    public static async Task<AppHost> StartAsync(Pipeline p)
    {
        await using var db = await p.DbFactory.CreateDbContextAsync();
        return new AppHost(db.Database.GetConnectionString()!);
    }

    public HttpClient Browser(string scheme = "https") => CreateClient(new() { BaseAddress = new Uri(scheme + "://localhost"), AllowAutoRedirect = false });
    public NetworkAccess Access => Services.GetRequiredService<NetworkAccess>();

    public async Task SetAsync(NetworkAccessConfig config)
    {
        await Services.GetRequiredService<SettingsStore>().SetAsync(SettingKeys.NetworkAccess, config, "test");
        await Access.ReloadAsync();
    }
}
