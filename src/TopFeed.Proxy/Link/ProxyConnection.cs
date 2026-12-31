using System.Security.Cryptography;

namespace TopFeed.Proxy.Link;

/// <summary>How the proxy reaches TopFeed, as it is stored.</summary>
public sealed record ConnectionSettings
{
    /// <summary>For example https://topfeed.example.ch. Null: not set up yet.</summary>
    public string? Url { get; init; }
    /// <summary>What this proxy is called in TopFeed when it registers.</summary>
    public string Name { get; init; } = "";
    /// <summary>An HTTP proxy on the way to TopFeed.</summary>
    public string? HttpProxy { get; init; }
    /// <summary>SHA-256 of the public key an admin confirmed, for a TopFeed whose certificate no authority vouches for.</summary>
    public string? TrustedKey { get; init; }
    public DateTimeOffset? TrustedAt { get; init; }
    public string? TrustedBy { get; init; }
    /// <summary>Requests of push agents are passed on to TopFeed.</summary>
    public bool PassesOnAgents { get; init; }
    /// <summary>The address of this proxy for push agents.</summary>
    public string? AgentAddress { get; init; }
    /// <summary>The secret this proxy made for itself, encrypted. It is who the proxy is for TopFeed.</summary>
    public string? SecretProtected { get; init; }
}

/// <summary>The connection to TopFeed, with the secret of this proxy.</summary>
public sealed class ProxyConnection(IStateStore store, SecretProtector protector, IHostEnvironment environment, ILogger<ProxyConnection> log)
{
    private const string Key = "connection", Area = "connection";
    private ConnectionSettings current = new();

    public ConnectionSettings Settings => current;
    /// <summary>The secret, or null as long as no TopFeed is set up.</summary>
    public string? Secret { get; private set; }
    /// <summary>The code an admin compares in TopFeed.</summary>
    public string? Code => Secret is null ? null : ProxyProtocol.Code(ProxyProtocol.Hash(Secret));

    /// <summary>Raised after a change.</summary>
    public event Action? Changed;

    public async Task LoadAsync(CancellationToken ct = default)
    {
        Apply(Json.TryRead<ConnectionSettings>(await store.ReadAsync(Key, ct)) ?? new());
        if (current.Url is null || Secret is not null) return;
        // The keys of the data folder were lost. TopFeed does not know the new secret, and an admin approves the proxy again.
        log.LogWarning("The secret of this proxy cannot be read (were the keys of the data folder lost?). It registers again with a new one, and an administrator of TopFeed has to approve it");
        await ChangeAsync(s => s with { SecretProtected = protector.Protect(ProxyProtocol.NewSecret()) }, null, "new secret: the old one could not be read", ct);
    }

    private void Apply(ConnectionSettings next)
    {
        try { Secret = protector.Unprotect(next.SecretProtected); }
        catch (CryptographicException) { Secret = null; }
        current = next;
    }

    private async Task ChangeAsync(Func<ConnectionSettings, ConnectionSettings> change, string? user, string what, CancellationToken ct)
    {
        ConnectionSettings? next = null;
        await store.ChangeAsync(Key, json =>
        {
            next = change(Json.TryRead<ConnectionSettings>(json) ?? new());
            return new StateChange(Json.Write(next), user, new AuditNote(user ?? "proxy", Area, "TopFeed", null, what));
        }, ct);
        Apply(next!);
        Changed?.Invoke();
    }

    /// <summary>Why the address cannot be used, or null.</summary>
    public string? CheckUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return "Enter the address of TopFeed.";
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var u) || u.Scheme is not ("https" or "http") || u.Host.Length == 0) return "Enter an address like https://topfeed.example.ch.";
        // The secret of this proxy and the inventory would be readable for everybody on the way.
        if (u.Scheme != "https" && !environment.IsDevelopment()) return "The address must start with https://.";
        return u.UserInfo.Length > 0 || u.PathAndQuery.Trim('/').Length > 0 || u.Fragment.Length > 0 ? "Only the address, without a path: https://topfeed.example.ch" : null;
    }

    public static string? CheckHttpProxy(string? url) => string.IsNullOrWhiteSpace(url) ? null
        : !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https") ? "Enter an address like http://proxy.example.ch:3128."
        : u.UserInfo.Length > 0 ? "A name and password for the HTTP proxy are not possible." : null;

    /// <param name="trustedKey">The key an admin confirmed just now; null: none is needed.</param>
    public async Task SaveAsync(string url, string name, string? httpProxy, string? trustedKey, string user, CancellationToken ct = default)
    {
        if ((CheckUrl(url) ?? CheckHttpProxy(httpProxy)) is { } wrong) throw new InvalidOperationException(wrong);
        if (string.IsNullOrWhiteSpace(name)) throw new InvalidOperationException("Enter a name for this proxy.");
        var address = new Uri(url.Trim()).GetLeftPart(UriPartial.Authority);
        await ChangeAsync(s =>
        {
            // Another TopFeed must not learn the secret this one knows.
            var same = string.Equals(s.Url, address, StringComparison.OrdinalIgnoreCase) && Secret is not null;
            return s with
            {
                Url = address, Name = name.Trim(), HttpProxy = string.IsNullOrWhiteSpace(httpProxy) ? null : httpProxy.Trim(),
                TrustedKey = trustedKey, TrustedAt = trustedKey is null ? null : trustedKey == s.TrustedKey ? s.TrustedAt : DateTimeOffset.UtcNow,
                TrustedBy = trustedKey is null ? null : trustedKey == s.TrustedKey ? s.TrustedBy : user,
                SecretProtected = same ? s.SecretProtected : protector.Protect(ProxyProtocol.NewSecret()),
            };
        }, user, $"{address}, name {name.Trim()}{(string.IsNullOrWhiteSpace(httpProxy) ? "" : $", through {httpProxy.Trim()}")}{(trustedKey is null ? "" : $", trusted key {trustedKey}")}", ct);
    }

    /// <summary>Why the address for push agents cannot be used, or null.</summary>
    public static string? CheckAgentAddress(string? url) => TopFeed.Web.Agents.AgentCommands.IsSafeUrl(url?.Trim() ?? "") && Uri.TryCreate(url!.Trim(), UriKind.Absolute, out var u) && u.PathAndQuery == "/"
        ? null : "Enter an address like https://topfeed-proxy.ot.example.ch.";

    public async Task SaveAgentsAsync(bool on, string? address, string user, CancellationToken ct = default)
    {
        if (on && CheckAgentAddress(address) is { } wrong) throw new InvalidOperationException(wrong);
        address = string.IsNullOrWhiteSpace(address) ? null : address.Trim().TrimEnd('/');
        await ChangeAsync(s => s with { PassesOnAgents = on, AgentAddress = address }, user, on ? $"passes on push agents, address {address}" : "passes on no push agents", ct);
    }
}
