using System.Net.Security;
using TopFeed.Infrastructure.Integrations;
using TopFeed.Infrastructure.Sources.ActiveDirectory;
using Microsoft.Extensions.Logging.Abstractions;
using Novell.Directory.Ldap;
using Xunit.Abstractions;

namespace TopFeed.Sources.Tests;

public class ActiveDirectoryConnectionTests(ITestOutputHelper output)
{
    private static IntegrationConfig Config(Dictionary<string, string?> settings, string password = "pw") => new()
    {
        Id = "ad", Name = "AD", Type = IntegrationType.ActiveDirectory, Enabled = true,
        Settings = settings.Where(kv => kv.Value is not null).ToDictionary(kv => kv.Key, kv => kv.Value!),
        Secrets = new Dictionary<string, string> { ["password"] = password },
    };

    [Theory]
    [InlineData(null, 636, LdapSecurity.Ldaps)]
    [InlineData("ldaps", 636, LdapSecurity.Ldaps)]
    [InlineData("starttls", 389, LdapSecurity.StartTls)]
    [InlineData("none", 389, LdapSecurity.None)]
    public void Port_follows_the_connection_security(string? security, int port, LdapSecurity expected)
    {
        var t = AdTarget.From(Config(new() { ["server"] = "dc01", ["security"] = security }));
        Assert.Equal(expected, t.Security);
        Assert.Equal(port, t.Port);
    }

    [Theory]
    [InlineData("80090308: LdapErr: DSID-0C090569, comment: AcceptSecurityContext error, data 52e, v4563", "password of the bind account is wrong")]
    [InlineData("80090308: LdapErr: DSID-0C090569, comment: AcceptSecurityContext error, data 775, v4563", "locked out")]
    [InlineData("80090308: LdapErr: DSID-0C090569, comment: AcceptSecurityContext error, data 533, v4563", "disabled")]
    [InlineData("80090308: LdapErr: DSID-0C090569, comment: AcceptSecurityContext error, data 532, v4563", "password of the bind account has expired")]
    [InlineData(null, "password of the bind account is wrong")]
    public void Failed_binds_name_the_ad_reason(string? diagnostic, string expected) =>
        Assert.Contains(expected, AdErrors.Credentials(diagnostic));

    [Fact]
    public void Ldap_signing_requirement_points_to_encryption()
    {
        var msg = AdErrors.Ldap(new LdapException("x", LdapException.StrongAuthRequired, "00002028: LdapErr: DSID-0C090259, comment: The server requires binds to turn on integrity checking"),
            new AdTarget("dc01", 389, LdapSecurity.None), "DC=corp");
        Assert.Contains("Choose LDAPS or StartTLS", msg);
    }

    [Fact]
    public void A_wrong_search_base_is_named()
    {
        var msg = AdErrors.Ldap(new LdapException("x", LdapException.NoSuchObject, null), new AdTarget("dc01", 636, LdapSecurity.Ldaps), "DC=crop,DC=example");
        Assert.Contains("\"DC=crop,DC=example\" does not exist", msg);
    }

    [Fact]
    public void An_untrusted_or_mismatched_certificate_is_explained()
    {
        var probe = new TlsProbe();
        probe.Record(null, null, SslPolicyErrors.RemoteCertificateChainErrors | SslPolicyErrors.RemoteCertificateNameMismatch);
        var msg = AdErrors.Certificate(probe, "10.0.0.5");
        Assert.Contains("not to \"10.0.0.5\"", msg);
        Assert.Contains("Trusted certificate authorities", msg);
    }

    // ---------- Against a real LDAP server (skipped unless TOPFEED_TEST_LDAP is set) ----------
    // TOPFEED_TEST_LDAP=host:plainPort:ldapsPort:bindDn:password:baseDn, a server whose certificate the machine does not trust.

    private static (string Host, int Plain, int Ldaps, string BindDn, string Password, string BaseDn)? Live()
    {
        var v = Environment.GetEnvironmentVariable("TOPFEED_TEST_LDAP")?.Split(':');
        return v is { Length: 6 } ? (v[0], int.Parse(v[1]), int.Parse(v[2]), v[3], v[4], v[5]) : null;
    }

    private async Task<ConnectionTestResult> TestAsync(string host, int port, string security, string bindDn, string password, string baseDn)
    {
        var r = await new ActiveDirectoryAdapter(NullLogger<ActiveDirectoryAdapter>.Instance).TestAsync(
            Config(new() { ["server"] = host, ["port"] = port.ToString(), ["security"] = security, ["bindDn"] = bindDn, ["baseDn"] = baseDn }, password), default);
        output.WriteLine($"{security} {host}:{port} -> {r.Ok}: {r.Message}");
        return r;
    }

    [Fact]
    public async Task Live_connection_cases_give_clear_messages()
    {
        if (Live() is not { } l) return;

        var plain = await TestAsync(l.Host, l.Plain, "none", l.BindDn, l.Password, l.BaseDn);
        Assert.True(plain.Ok, plain.Message);
        Assert.Contains("without encryption", plain.Message);

        var wrongPw = await TestAsync(l.Host, l.Plain, "none", l.BindDn, "wrong", l.BaseDn);
        Assert.False(wrongPw.Ok);
        Assert.Contains("user name or password", wrongPw.Message);

        var wrongBase = await TestAsync(l.Host, l.Plain, "none", l.BindDn, l.Password, "OU=Nope," + l.BaseDn);
        Assert.False(wrongBase.Ok);
        Assert.Contains("does not exist", wrongBase.Message);

        var ldapsOnPlain = await TestAsync(l.Host, l.Plain, "ldaps", l.BindDn, l.Password, l.BaseDn);
        Assert.False(ldapsOnPlain.Ok);
        Assert.Contains(l.Plain == 389 ? "does not speak LDAPS" : "TLS handshake", ldapsOnPlain.Message);

        var untrusted = await TestAsync(l.Host, l.Ldaps, "ldaps", l.BindDn, l.Password, l.BaseDn);
        Assert.False(untrusted.Ok);
        Assert.Contains("which TopFeed does not trust", untrusted.Message);

        var startTls = await TestAsync(l.Host, l.Plain, "starttls", l.BindDn, l.Password, l.BaseDn);
        Assert.False(startTls.Ok);
        Assert.Contains("which TopFeed does not trust", startTls.Message);

        var byIp = await TestAsync("127.0.0.1", l.Ldaps, "ldaps", l.BindDn, l.Password, l.BaseDn);
        Assert.False(byIp.Ok);
        Assert.Contains("not to \"127.0.0.1\"", byIp.Message);

        var refused = await TestAsync(l.Host, 1, "none", l.BindDn, l.Password, l.BaseDn);
        Assert.False(refused.Ok);
        Assert.Contains("refuses connections on port 1", refused.Message);

        var unknownHost = await TestAsync("no-such-dc.invalid", l.Plain, "none", l.BindDn, l.Password, l.BaseDn);
        Assert.False(unknownHost.Ok);
        Assert.Contains("cannot be resolved", unknownHost.Message);
    }
}
