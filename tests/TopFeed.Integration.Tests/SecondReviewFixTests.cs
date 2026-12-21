using TopFeed.Core.Matching;
using TopFeed.Core.Model;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Sync;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace TopFeed.Integration.Tests;

/// <summary>Findings of the second external review (December 2026).</summary>
[Collection("pipeline")]
public sealed class SecondReviewFixTests
{
    [Fact]
    public async Task An_SMTP_password_the_keys_cannot_open_fails_the_emails_and_not_the_run()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        var settings = p.Services.GetRequiredService<SettingsStore>();
        // As after a restore with other data protection keys: the stored text is no longer readable.
        await settings.SetAsync(SettingKeys.Notifications, await settings.NotificationsAsync() with { SmtpUsername = "topfeed", SmtpPasswordProtected = "CfDJ8-unreadable" }, "test");

        var summary = await p.Orchestrator.RunAsync("manual");
        Assert.NotEqual("failed", summary.Status);
        var emails = await p.QueryAsync(db => db.PlannedActions.Where(a => a.Kind == "Email").ToListAsync());
        Assert.NotEmpty(emails);
        Assert.All(emails, e =>
        {
            Assert.Equal("Failed", e.Status);
            Assert.Contains("data protection keys", e.Error);
        });
        Assert.Empty(p.Email.Sent);
    }

    [Fact]
    public void A_PEM_bundle_with_a_byte_order_mark_and_umlauts_in_its_headers_gives_every_certificate()
    {
        static string Pem(string cn)
        {
            using var key = System.Security.Cryptography.RSA.Create(2048);
            var req = new System.Security.Cryptography.X509Certificates.CertificateRequest($"CN={cn}", key,
                System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.RSASignaturePadding.Pkcs1);
            using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
            return cert.ExportCertificatePem();
        }
        // As openssl writes it: a "subject=" line above each certificate, here with an umlaut, and a BOM from an editor.
        var text = $"subject=C = CH, L = Zürich, CN = Root\n{Pem("Root")}\nsubject=C = CH, L = Zürich, CN = Issuing\n{Pem("Issuing")}\n";
        var bytes = new byte[] { 0xEF, 0xBB, 0xBF }.Concat(System.Text.Encoding.UTF8.GetBytes(text)).ToArray();

        Assert.True(TopFeed.Infrastructure.Security.CertificateParsing.LooksLikeText(bytes));
        var certs = TopFeed.Infrastructure.Security.CertificateParsing.ReadCertificates(bytes);
        Assert.Equal(["CN=Root", "CN=Issuing"], certs.Select(c => c.Subject));
        // DER is not text.
        Assert.False(TopFeed.Infrastructure.Security.CertificateParsing.LooksLikeText(certs[0].RawData));
    }

    [Fact]
    public async Task The_deletion_guard_compares_with_the_records_the_source_had_before_not_with_the_new_ones()
    {
        await using var p = await Pipeline.CreateAsync();
        var now = DateTimeOffset.UtcNow;
        static SourceRecord Rec(int i) => new()
        {
            Source = SourceKind.ActiveDirectory, RecordId = $"guard-{i}", LastSeen = DateTimeOffset.UtcNow,
            Ids = new Identifiers { Hostname = $"GUARD-{i}" },
        };
        Task<UpsertStats> Upsert(IEnumerable<int> ids) => p.QueryAsync(async db =>
        {
            var s = await RecordStore.UpsertAsync(db, "guard-ad", ids.Select(Rec).ToList(), true, true, new MatchSettings(), now, default);
            await db.SaveChangesAsync();
            return s;
        });
        await Upsert(Enumerable.Range(0, 100));
        // 6 of 100 are gone (more than 5 %), and 30 new ones arrive at the same time, as when a source changes its IDs.
        await Upsert(Enumerable.Range(6, 124));

        var gone = await p.QueryAsync(db => db.SourceRecords.AsNoTracking().Where(r => r.IntegrationId == "guard-ad" && r.MissingRuns > 0).ToListAsync());
        Assert.Equal(6, gone.Count);
        Assert.All(gone, r => Assert.False(r.IsDeleted));
    }
}
