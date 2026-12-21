# Encrypting the key ring

Passwords and tokens of integrations and the private key of the HTTPS certificate are stored encrypted in the database. The keys for that live in the key ring: the `dp-keys` volume of the compose stack, `/data/keys` in the all-in-one image. By default the key ring itself is stored unencrypted there.

In production TopFeed writes a warning to the log at every start while the key ring is not encrypted, and another one when `DataProtection__KeyDirectory` is not set (the key ring then lies in the application folder and is lost with the container).

The simple way is a certificate file. A self-signed certificate is enough, it only has to be an RSA certificate with its key:

```bash
openssl rand -base64 32 > keyring.password
openssl req -x509 -newkey rsa:3072 -sha256 -days 3650 -nodes -subj "/CN=TopFeed key ring" -keyout ring.key -out ring.crt
openssl pkcs12 -export -inkey ring.key -in ring.crt -out keyring.pfx -passout file:keyring.password
```

Mount `keyring.pfx` and `keyring.password` into the container, readable for UID 1654, and set:

```ini
DataProtection__CertificatePath=/run/secrets/keyring.pfx
DataProtection__CertificatePasswordFile=/run/secrets/keyring.password
```

Keys created from then on are stored encrypted; keys that are already in the key ring stay readable. Keep a copy of the PFX file and its password with the backup, but not in the same place as the key ring: without the certificate the key ring cannot be read. When the certificate is replaced, keys encrypted with the old one can no longer be read, so keep using the same file.

The other way is a certificate from the certificate store. Provide a certificate and set `DataProtection__CertificateThumbprint` (not together with `DataProtection__CertificatePath`):

1. Put the certificate as a PFX **without password** at `deploy/certs/x509stores-my/<THUMBPRINT>.pfx`.
2. Put the issuing CA certificates as PEM files into `deploy/certs/ca/`.
3. Make the files readable for UID 1654 (the application user in the container).
4. Uncomment the certificate volumes and `SSL_CERT_DIR` in `docker-compose.yml`.

With the thumbprint a self-signed certificate does not work. The certificate must chain to a CA in `deploy/certs/ca/`. The certificate authorities uploaded in the admin UI are not used for this check.

These steps are for the compose stack with the separate database.
