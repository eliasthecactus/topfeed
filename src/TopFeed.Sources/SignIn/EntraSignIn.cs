using System.Net;
using System.Text.Json;
using Azure.Identity;
using TopFeed.Sources.Common;
using TopFeed.Sources.Intune;

namespace TopFeed.Sources.SignIn;

/// <summary>The app registration TopFeed asks Entra ID with who somebody is. Needs a client secret; signing in does not.</summary>
public sealed record EntraConnection(string TenantId, string ClientId, string Secret);

/// <summary>Finds people and groups in Entra ID (Microsoft Graph, application permissions). Only reads.</summary>
public sealed class EntraSignIn(IHttpClientFactory http, IGraphCredentialFactory credentials)
{
    public const int MaxHits = 50;
    public const string Permissions = "User.Read.All and GroupMember.Read.All";
    private const string PersonFields = "id,displayName,userPrincipalName,accountEnabled";

    /// <summary>A person waits for the answer.</summary>
    internal TimeSpan Limit { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>Users and groups whose name begins with the text. At most <see cref="MaxHits"/>.</summary>
    public Task<IReadOnlyList<DirectoryHit>> SearchAsync(EntraConnection entra, string text, CancellationToken ct = default) => RunAsync(entra, async (graph, limit) =>
    {
        // In a filter of Graph a quotation mark ends the text, and two of them stand for one.
        string Begins(params string[] fields) => Uri.EscapeDataString(string.Join(" or ", fields.Select(f => $"startswith({f},'{text.Trim().Replace("'", "''", StringComparison.Ordinal)}')")));
        var users = graph.GetAsync(Address($"users?$filter={Begins("displayName", "userPrincipalName", "mail", "surname")}&$select={PersonFields}&$top={MaxHits / 2}"), limit);
        var groups = graph.GetAsync(Address($"groups?$filter={Begins("displayName")}&$select=id,displayName,description&$top={MaxHits / 2}"), limit);
        await Task.WhenAll(users, groups).ConfigureAwait(false);
        var hits = Items(await users.ConfigureAwait(false)).Select(u => Hit(PrincipalKind.User, u, "userPrincipalName"))
            .Concat(Items(await groups.ConfigureAwait(false)).Select(g => Hit(PrincipalKind.Group, g, "description")));
        return (IReadOnlyList<DirectoryHit>)hits.OfType<DirectoryHit>().OrderBy(h => h.Kind).ThenBy(h => h.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }, ct);

    /// <summary>A person by the object ID or the user principal name; null when there is none (any more).</summary>
    public Task<DirectoryPerson?> FindAsync(EntraConnection entra, string idOrLogin, CancellationToken ct = default) => RunAsync(entra, async (graph, limit) =>
    {
        var key = Uri.EscapeDataString(idOrLogin.Trim());
        JsonElement user;
        try { user = await graph.GetAsync(Address($"users/{key}?$select={PersonFields}"), limit).ConfigureAwait(false); }
        // 400: the text is neither an ID nor a name as Entra ID knows them.
        catch (SourceApiException ex) when (ex.Status is HttpStatusCode.NotFound or HttpStatusCode.BadRequest) { return null; }
        if (Text(user, "id") is not { } id) return null;
        // Also groups the person is in through another group.
        var member = await graph.PostAsync(Address($"users/{id}/getMemberGroups"), new { securityEnabledOnly = false }, limit).ConfigureAwait(false);
        var groups = member.TryGetProperty("value", out var ids) && ids.ValueKind == JsonValueKind.Array
            ? ids.EnumerateArray().Select(g => g.GetString()).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase) : [];
        var login = Text(user, "userPrincipalName") ?? id;
        return new DirectoryPerson(id, login, Text(user, "displayName") ?? login, !(user.TryGetProperty("accountEnabled", out var on) && on.ValueKind == JsonValueKind.False), groups);
    }, ct);

    /// <summary>Whether the secret works and the permissions are there.</summary>
    public Task TestAsync(EntraConnection entra, CancellationToken ct = default) => RunAsync(entra, async (graph, limit) =>
    {
        var user = Items(await graph.GetAsync(Address("users?$select=id&$top=1"), limit).ConfigureAwait(false)).Select(u => Text(u, "id")).FirstOrDefault();
        await graph.GetAsync(Address("groups?$select=id&$top=1"), limit).ConfigureAwait(false);
        if (user is not null) await graph.PostAsync(Address($"users/{user}/getMemberGroups"), new { securityEnabledOnly = false }, limit).ConfigureAwait(false);
        return true;
    }, ct);

    private async Task<T> RunAsync<T>(EntraConnection entra, Func<GraphClient, CancellationToken, Task<T>> work, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(Limit);
        try
        {
            var graph = new GraphClient(http.CreateClient(SourceHttpClients.Graph), credentials.Create(new IntegrationConfig
            {
                Id = "sign-in", Name = "Sign-in", Type = IntegrationType.Intune,
                Settings = new Dictionary<string, string> { ["tenantId"] = entra.TenantId, ["clientId"] = entra.ClientId },
                Secrets = new Dictionary<string, string> { ["clientSecret"] = entra.Secret },
            }));
            return await work(graph, limit.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not DirectoryException && !ct.IsCancellationRequested)
        {
            throw new DirectoryException(ex switch
            {
                OperationCanceledException => "Microsoft did not answer in time.",
                AuthenticationFailedException { Message: var m } when m.Contains("AADSTS7000222", StringComparison.Ordinal) => "The client secret has expired. Create a new one in the app registration and enter it here.",
                AuthenticationFailedException => "Microsoft refused the app registration. Check the tenant ID, the client ID and the client secret (its value, not its ID).",
                SourceApiException { Status: HttpStatusCode.Forbidden } => $"The app registration may not read users and groups. Add the application permissions {Permissions} of Microsoft Graph and grant admin consent.",
                _ => "Microsoft Graph: " + SafeError.Describe(ex),
            }, ex);
        }
    }

    private static Uri Address(string path) => new(GraphClient.BaseUri, path);
    private static IEnumerable<JsonElement> Items(JsonElement page) => page.TryGetProperty("value", out var v) && v.ValueKind == JsonValueKind.Array ? v.EnumerateArray() : [];
    private static string? Text(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s ? s : null;
    private static DirectoryHit? Hit(PrincipalKind kind, JsonElement e, string detail) => Text(e, "id") is { } id ? new DirectoryHit(kind, id, Text(e, "displayName") ?? id, Text(e, detail) ?? "") : null;
}
