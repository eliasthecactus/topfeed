using Microsoft.AspNetCore.DataProtection;

namespace TopFeed.Sources.Storage;

/// <summary>Encrypts secrets at rest (ASP.NET Data Protection).</summary>
public sealed class SecretProtector(IDataProtectionProvider provider)
{
    private readonly IDataProtector _p = provider.CreateProtector("TopFeed.Secrets.v1");
    public string Protect(string plain) => _p.Protect(plain);
    public string? Unprotect(string? protectedValue) => string.IsNullOrEmpty(protectedValue) ? null : _p.Unprotect(protectedValue);
}
