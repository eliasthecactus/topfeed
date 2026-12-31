# Certificates

Path `/certificates`. Changes here apply at once, without a restart. Viewers see the certificate and the list of authorities, admins also the actions.

**Server certificate.** The certificate the server presents for HTTPS: type (self-signed or uploaded), issued to and by, the names it is valid for, validity with days left, SHA-256 fingerprint, chain, and who installed it when. A notice warns while the certificate is self-signed, when an uploaded certificate has less than 30 days left, and when it has expired. If built-in HTTPS is switched off, the page says so instead.

**Request a certificate.** Enter the host name, optional further names or IP addresses, organisation details and the key size (RSA 2048, 3072 or 4096 bit). TopFeed creates the private key and a signing request (CSR) that you copy or download and hand to your certificate authority. The request stays on the page until you upload the issued certificate or discard the request. Discarding also deletes its key.

**Upload a certificate.** One of:

- a `.pfx` or `.p12` file and its password
- the certificate as PEM, `.cer`, `.crt` or `.p7b` (with the intermediate certificates if you have them) plus its private key as a PEM file, with the password if the key is encrypted
- the certificate that was issued for the signing request above, without a key

A confirmation is asked before the current certificate is replaced. Uploaded certificates are not renewed automatically; the alert "Certificate expires" announces the end 30 days ahead.

**Self-signed certificate.** Go back to a certificate TopFeed creates and renews itself, optionally for further names. The key stays the same when TopFeed renews the certificate or you create one for other names; "Also create a new key" replaces it, which is only needed when the old key may have got into the wrong hands.

**Trusted certificate authorities.** Add the root certificate of your company PKI (and intermediate certificates, if a server does not send them) so that TopFeed accepts internal systems when it connects to them. The list shows name, kind (root or intermediate), expiry, fingerprint and who added it. See [Trusted certificate authorities](../install/security.md#trusted-certificate-authorities).

## Where it is stored

Edited on the **Certificates** page, stored in the database, effective at once without a restart.

| Setting | Meaning |
| --- | --- |
| Server certificate | The HTTPS certificate: self-signed (renewed automatically), uploaded, or issued for a signing request created on the page. The private key is stored encrypted. |
| Trusted certificate authorities | Up to 50 CA certificates that are trusted for outbound connections in addition to the system's public authorities. |

See [HTTPS and certificates](../install/https.md) and [Trusted certificate authorities](../install/security.md#trusted-certificate-authorities).
