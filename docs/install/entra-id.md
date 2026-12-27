# Entra ID sign-in

Entra ID can be added as a second way to sign in. The sign-in page then shows "Sign in with Microsoft" below the local form.

> [!WARNING]
> **Not tested with a real tenant**
>
> Sign-in, roles and sign-out are tested against a stand-in for Entra ID, not against Microsoft. Verify them in your environment, and keep the local administrator until they work.

1. Create an **app registration** in Entra ID (single tenant).
2. Add the redirect URI `https://<domain>/signin-oidc` (platform Web).
3. Under **Authentication**, "Implicit grant and hybrid flows", tick **ID tokens**. Leave "Access tokens" off. Without it Microsoft refuses the sign-in with the error AADSTS700054.
4. A client secret or a certificate is not needed: TopFeed only asks who signs in and gets the answer as a signed ID token. So nothing can expire and lock everyone out.
5. Under **App roles**, create two roles for users and groups with the values `TopFeed.Admin` and `TopFeed.Viewer`.
6. In the **enterprise application**, set "Assignment required" to yes and assign users or groups to the roles.
7. Set `AzureAd__TenantId` and `AzureAd__ClientId` in `.env` (the lines are commented out in `.env.example`) and restart.

| Role | Rights |
| --- | --- |
| `TopFeed.Viewer` | Read everything in the admin UI. |
| `TopFeed.Admin` | Everything a viewer can, plus change settings, link and unlink records, approve agents, manage keys, start runs. |

A session lasts 12 hours and is extended while in use. TopFeed reads the role only at sign-in: a role you take away, or an account you block in Entra ID, still works in TopFeed until that session ends. A sign-out in another Microsoft application does not end it either, so a front-channel logout URL has no effect.

If a sign-in is cancelled or refused, TopFeed shows the page "Sign-in failed" and writes the reason to its log.

Nested groups are not resolved for app role assignments. Assign the group that contains the users directly.

To use Entra ID only, set `LocalAdmin__Enabled=false`. There is then no local administrator, no first-start setup and no sign-in for local viewers, and the application does not start without `AzureAd__ClientId`.

## Looking at demo data

To look at the application with demo data, set these and start:

```ini
ASPNETCORE_ENVIRONMENT=Development
Seed__Demo=true
```

In Development every visitor is signed in as an admin without a password, and built-in HTTPS is off: the application listens on plain HTTP only, so open `http://127.0.0.1:8080` on the host. **Never expose such an instance to a network you do not control**, and switch back to `Production` and `Seed__Demo=false` afterwards.
