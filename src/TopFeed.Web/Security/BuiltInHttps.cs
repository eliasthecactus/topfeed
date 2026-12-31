using System.Net.Security;
using Microsoft.AspNetCore.Server.Kestrel.Https;

namespace TopFeed.Web.Security;

/// <summary>Kestrel presents the certificate that is managed on the Certificates page.</summary>
public static class BuiltInHttps
{
    /// <summary>
    /// Listens on <c>Tls:HttpPort</c> and <c>Tls:HttpsPort</c> when the built-in HTTPS is on. The plain HTTP port stays for
    /// health checks and for a TLS-terminating reverse proxy.
    /// </summary>
    /// <returns>Whether the built-in HTTPS is on.</returns>
    public static bool ConfigureWeb(this WebApplicationBuilder builder, long maxRequestBody)
    {
        var enabled = ServerCertificateService.IsEnabled(builder.Configuration, builder.Environment);
        // The ports come from Tls:HttpPort and Tls:HttpsPort; drop the base image's ASPNETCORE_HTTP_PORTS so Kestrel does not warn.
        if (enabled) builder.WebHost.UseSetting(WebHostDefaults.HttpPortsKey, string.Empty);
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.Limits.MaxRequestBodySize = maxRequestBody;
            if (!enabled) return;
            var certificates = k.ApplicationServices.GetRequiredService<ServerCertificateService>();
            k.ListenAnyIP(builder.Configuration.GetValue("Tls:HttpPort", 8080));
            k.ListenAnyIP(builder.Configuration.GetValue("Tls:HttpsPort", 8443), listen => listen.UseHttps(new TlsHandshakeCallbackOptions
            {
                OnConnection = _ => ValueTask.FromResult(new SslServerAuthenticationOptions { ServerCertificateContext = certificates.Context }),
            }));
        });
        if (builder.Configuration.GetValue<int?>("Tls:PublicPort") is { } publicHttpsPort)
            builder.Services.Configure<Microsoft.AspNetCore.HttpsPolicy.HttpsRedirectionOptions>(o => o.HttpsPort = publicHttpsPort);
        return enabled;
    }
}
