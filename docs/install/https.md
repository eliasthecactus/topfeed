# HTTPS and certificates

The application serves HTTPS itself. At the first start it creates a **self-signed certificate** and renews it by itself 30 days before it expires. The key stays the same.

> [!WARNING]
> **Replace the self-signed certificate before you roll out agents**
>
> Browsers show a warning for a self-signed certificate, and the push agents refuse the connection. For a test or as a stopgap the agents can skip the check (`-Insecure` / `--insecure`, see [Untrusted server certificate](../agent/server-address.md#untrusted-server-certificate)); the Agent deployment page adds the option to its commands while the certificate is self-signed. A device that skips the check cannot tell the real server from a false one. Install a certificate from a certificate authority your devices trust.

Everything is done on the **Certificates** page of the admin UI (Settings), without a restart:

| Way | Steps |
| --- | --- |
| Signing request | "Request a certificate" creates the private key and a CSR. Have the CSR signed by your certificate authority, then upload the issued certificate under "Upload a certificate" without a key. The private key never leaves TopFeed. |
| Existing certificate | "Upload a certificate": a `.pfx` or `.p12` file with its password, or the certificate as PEM, DER or `.p7b` (with the intermediate certificates if you have them) plus its private key as PEM. |
| Back to self-signed | "Self-signed certificate", optionally with other names. |

Good to know:

- An uploaded certificate is **not** renewed automatically. The page warns below 30 days and reports an expired certificate.
- The names in the self-signed certificate come from `Tls__Hostnames`, the host of `Agent__PublicUrl`, the machine name and `localhost`. In a container the machine name is the random container ID, so set `Tls__Hostnames`.
- The certificate and its private key are stored in the database, encrypted with the key ring. Keep and back up the key ring volume.
- Plain HTTP on port 8080 redirects to HTTPS, except `/health/*`. The redirect goes to the port in `Tls__PublicPort`. The compose files set it from `TOPFEED_PUBLIC_HTTPS_PORT`, or `TOPFEED_HTTPS_PORT` when that is not set.

## Certificate authorities for outbound connections

If TOPdesk, vCenter, a domain controller, the mail server or a TLS-inspecting proxy uses a certificate from a company certificate authority, the container does not know that authority: it does not see the certificate store of its host. Upload the root certificate under **Certificates > Trusted certificate authorities**. See [Trusted certificate authorities](./security.md#trusted-certificate-authorities) for what this does and does not cover.

How to do this in the web app: [Certificates](../admin/certificates.md).
