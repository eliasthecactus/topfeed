# Reverse proxy

You do not need a reverse proxy: the application terminates TLS itself. Use one if you want public certificates obtained automatically, or if you already have a proxy in front of everything.

**Bundled Caddy.** With the `proxy` profile, Caddy obtains a certificate for `TOPFEED_DOMAIN` automatically and forwards to the application's plain HTTP port. Ports 80 and 443 must be reachable for the certificate challenge. Because the application itself also publishes HTTPS on 443 by default, move it away first and keep it off the network, otherwise it bypasses Caddy and any access rule in the Caddyfile:

```ini
TOPFEED_HTTPS_PORT=8443
TOPFEED_HTTPS_BIND=127.0.0.1
TOPFEED_PUBLIC_HTTPS_PORT=443
TOPFEED_DOMAIN=topfeed.example.com
ForwardedHeaders__Enabled=true
ForwardedHeaders__KnownNetworks__0=172.30.50.0/24
```

```bash
docker compose --profile proxy up -d
```

For an internal name without public DNS, use `tls internal` in `deploy/caddy/Caddyfile` or your own certificate.

**Your own proxy.** It must:

- forward to `127.0.0.1:8080` (or the address and port you configured)
- pass `X-Forwarded-For`, `X-Forwarded-Proto` and `X-Forwarded-Host`
- allow WebSockets on `/_blazor`
- allow request bodies of 10 MB

Tell the application which proxies to trust. Either on the **Certificates** page, card "Reverse proxy" (takes effect at once, no restart), or in the configuration: `ForwardedHeaders__Enabled=true` and the proxy address in `ForwardedHeaders__KnownNetworks__0` or `ForwardedHeaders__KnownProxies__0`. Both together work too: TopFeed trusts what either names. Without trusted forwarded headers the application sees plain HTTP and the proxy's address: it redirects to HTTPS (agents do not follow redirects), and rate limits and the Agent approvals page see one address for every device.

Which address to trust is the one TopFeed sees the proxy come from:

| Where the proxy runs | Trust |
| --- | --- |
| Bundled Caddy, or another container in the TopFeed stack | The stack's subnet (`TOPFEED_SUBNET`, `172.30.50.0/24`) |
| On the Docker host, connecting to a published port (`127.0.0.1:8080`) | The gateway of the stack's network, so again `172.30.50.0/24`: Docker forwards the connection from there |
| On another machine | Its IP address, for example `10.0.10.5` |

For the first two cases the Certificates page has "Also trust the networks of this container": it trusts the networks TopFeed's container is in and shows which ones. Never trust a network other machines or users can send from (a whole office network, say): anyone there could set the headers and fake their address.

If the proxy is the only way in and you want no HTTPS in the container at all, set `Tls__Enabled=false`. The application then listens on plain HTTP only (port 8080 in the image).

## Publish only what agents need

If agents report from outside your network, publish only these paths to the outside and keep the admin UI internal:

- `/api/v1/ingest/*`: the inventory
- `/api/v1/agent/*`: registration (`enroll`), the check-in every 10 minutes (`checkin`) and the download of extensions (`extensions/<name>`)
- `/agent/*`: the agent scripts, for the install command and for agents that update themselves

Without the check-in an agent reports only on its own interval and gets no update, no "Request data now" and no extensions.

### nginx

A complete `server` block that passes only the agent paths and answers everything else with 404, so the web interface is not reachable through this proxy:

```nginx
server {
    listen 443 ssl;
    http2 on;
    server_name topfeed.example.ch;

    ssl_certificate     /etc/nginx/certs/topfeed.crt;
    ssl_certificate_key /etc/nginx/certs/topfeed.key;

    # TopFeed accepts up to 10 MB of inventory; nginx's default (1 MB) refuses large software lists with 413.
    client_max_body_size 10m;

    # Agent API: registration, check-in, extensions, inventory
    location ~ ^/api/v1/(agent/(enroll|checkin|extensions/[A-Za-z0-9._-]+)|ingest/device)$ {
        proxy_pass http://127.0.0.1:8080;
        proxy_set_header Host              $host;
        proxy_set_header X-Forwarded-For   $remote_addr;
        proxy_set_header X-Forwarded-Proto https;
        proxy_set_header X-Forwarded-Host  $host;
    }

    # Agent scripts: install command and self-update
    location ~ ^/agent/(windows|unix|topfeed-agent\.ps1|topfeed-agent\.sh)$ {
        proxy_pass http://127.0.0.1:8080;
        proxy_set_header Host              $host;
        proxy_set_header X-Forwarded-For   $remote_addr;
        proxy_set_header X-Forwarded-Proto https;
        proxy_set_header X-Forwarded-Host  $host;
    }

    location / { return 404; }
}
```

Then:

1. Trust the proxy (Certificates page, "Reverse proxy"). nginx on the Docker host comes from the stack's network: tick "Also trust the networks of this container".
2. The plain HTTP port is published on `127.0.0.1` only. For nginx on another machine set `TOPFEED_BIND` to an address it can reach, and allow only nginx there in the firewall.
3. On the **Agent deployment** page add `https://topfeed.example.ch` under "Server address". Install commands then use it, and with "Also as fallback" agents installed in the office switch to it when they are away.
4. Put no sign-in page or redirect in front of these paths: agents do not follow redirects.

`X-Forwarded-For $remote_addr` replaces whatever the client sent, so nobody can pass a made-up address through nginx. The web interface stays reachable on TopFeed's own address inside your network; make sure that address is not reachable from outside.

To let some internal users reach the web interface through the same nginx, replace the 404 with an allow list and pass WebSockets:

```nginx
    location / {
        allow 10.0.10.0/24;   # admin network
        deny  all;
        proxy_pass http://127.0.0.1:8080;
        proxy_http_version 1.1;
        proxy_set_header Upgrade           $http_upgrade;
        proxy_set_header Connection        "upgrade";
        proxy_set_header Host              $host;
        proxy_set_header X-Forwarded-For   $remote_addr;
        proxy_set_header X-Forwarded-Proto https;
        proxy_set_header X-Forwarded-Host  $host;
    }
```

### Caddy

The bundled `Caddyfile` contains a commented example that does exactly this. It tells internal clients by their address and leaves out the addresses of the stack's own network (`TOPFEED_SUBNET`): a connection that Docker forwards itself (IPv6 to the IPv4-only network of the stack, rootless Docker, Docker Desktop, a connection from the Docker host) reaches Caddy from the gateway of that network, whoever the client is. Such a client gets 403 for the admin UI instead of being taken for an internal one.
