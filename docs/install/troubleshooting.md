# Troubleshooting

What to do when installing, signing in or connecting fails. For problems on a device, see [Push agent troubleshooting](../agent/troubleshooting.md).

## I forgot the administrator password

Start TopFeed once with `LocalAdmin__Reset=true`. The local administrator is removed and the setup form opens again for 5 minutes. Choose the new password, then remove the setting and restart. If you leave it in place, every start removes the account again. Nothing else is lost.

## Nobody can sign in with Active Directory or Microsoft

Sign in with the local administrator, open [Sign-in](../admin/sign-in.md) and select **Test connection** or **Test**. The message names the reason: a certificate, a password or a client secret that has expired, a port that is closed. Why one person is refused is in the log of TopFeed, see [When somebody cannot sign in](../admin/sign-in.md#when-somebody-cannot-sign-in).

## "This part of TopFeed is not open to your address"

The page [Network access](../admin/network-access.md) limits who may open what, and your address is not in the list. An administrator finds the address TopFeed sees in the table "Refused" there and can add it. If nobody gets in any more, see [Locked out](../admin/network-access.md#locked-out).

## The times are one or two hours behind

The container has no time zone and shows UTC. Set `TZ`, for example `TZ=Europe/Zurich`, in `.env` (compose stack), under `environment` in a compose file of your own, or with `-e TZ=Europe/Zurich` (`docker run`), and create the container again: `docker compose up -d`, or remove it and start it with the same volume. The stored times are right, so older entries are shown correctly too.

## The setup page says the time has passed

The administrator password can only be chosen in the first 5 minutes after TopFeed starts. Restart the container (`docker restart topfeed`) and open the page again. This is deliberate: an installation nobody set up cannot be claimed later.

## The browser warns about the certificate

A fresh installation uses a self-signed certificate. That is expected. On the **Certificates** page, create a signing request and have it signed by your certificate authority, or upload an existing certificate. See [HTTPS and certificates](./https.md). Push agents refuse a self-signed certificate, so do this before the rollout. For a test they can skip the check, see [Untrusted server certificate](../agent/server-address.md#untrusted-server-certificate).

## A connection test fails with a certificate error

The system TopFeed connects to (TOPdesk, vCenter, a domain controller, the mail server under Notifications) probably uses a certificate from your company certificate authority, or a proxy inspects TLS. A container does not know that authority. Upload its root certificate on the **Certificates** page under "Trusted certificate authorities" and test again. If the error is about the name, the address in the integration does not match the names in that system's certificate. An uploaded authority does not change that.

## The Active Directory test fails

The message names the cause. The usual ones:

- **Port 389 does not speak LDAPS**: LDAPS uses port 636. For port 389 choose StartTLS, or no encryption.
- **Issued by an authority TopFeed does not trust**: upload your company root CA under [Certificates](../admin/certificates.md).
- **Issued to other names**: enter the domain controller's DNS name, not its IP address or short name.
- **Only accepts encrypted sign-ins**: the domain controller requires LDAP signing, so unencrypted LDAP is refused. Use LDAPS or StartTLS.
- **User name or password is wrong, account locked out, disabled or expired**: Active Directory reports the reason, and TopFeed shows it.

## Do I need a reverse proxy?

No. The application serves HTTPS itself. A reverse proxy is optional, see [Reverse proxy](./reverse-proxy.md).

## Can I run two instances for availability?

No. Run exactly one application container per database.
