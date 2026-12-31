# Reverse proxy

You do not need a reverse proxy: the application terminates TLS itself. Use one if you want public certificates obtained automatically, or if you already have a proxy in front of everything. To decide which addresses may open which part of TopFeed you do not need one either: the page [Network access](../admin/network-access.md) does that.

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
- `/api/v1/proxy/*`: only if an [integration proxy](../admin/integration-proxies.md) reports from there. Allow requests of 10 MB.

Without the check-in an agent reports only on its own interval and gets no update, no "Request data now" and no extensions.

Excel and Power BI need one more path, see [Excel and Power BI](#excel-and-power-bi). So do [AI assistants](#ai-assistants), if you use them.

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

## Excel and Power BI

A proxy that passes everything on, like the bundled Caddy as delivered, needs no extra path. If yours passes only certain paths, open this one for the [feed](../guide/excel-and-power-bi.md):

| From | To | Open |
| --- | --- | --- |
| Computers with Excel or Power BI Desktop | The proxy | HTTPS (TCP 443), path `/odata/v1/` and everything below it, method `GET` |
| The computer with the on-premises data gateway, if the Power BI service refreshes on a schedule | The proxy, or TopFeed directly | The same. The gateway connects out to Microsoft by itself, so nothing has to be open from the internet to TopFeed. |

Excel and Power BI do not need the web interface, `/_blazor`, `/api/*` or `/agent/*`. Only the admin who creates the key does.

The proxy and TopFeed must also meet these conditions:

- **A certificate the computers trust.** Excel and Power BI refuse any other.
- **TopFeed trusts the proxy** (Certificates page, "Reverse proxy") and gets `X-Forwarded-Proto: https`. Otherwise the feed answers 403, because it sees plain HTTP.
- **The `Authorization` header arrives unchanged.** It carries the key. Put no sign-in page and no password of the proxy (`auth_basic` in nginx) in front of this path.
- **`X-Forwarded-Host` is the name the computer used, with the port if it is not 443.** An answer holds up to 5'000 rows, and TopFeed builds the address of the next ones from this name. If it is wrong, small tables load and large ones fail.

> [!WARNING]
> One key opens the whole feed, including personal data such as the user of a device. Open the path only for the networks that need it, or let people outside connect over your VPN, rather than opening it to the internet.

**nginx.** Add this to the `server` block above, before `location /`:

```nginx
    # Excel and Power BI: read-only feed
    location /odata/v1/ {
        allow 10.0.0.0/8;     # networks with Excel or Power BI
        deny  all;
        proxy_pass http://127.0.0.1:8080;
        proxy_http_version 1.1;
        proxy_set_header Host              $http_host;
        proxy_set_header X-Forwarded-For   $remote_addr;
        proxy_set_header X-Forwarded-Proto https;
        proxy_set_header X-Forwarded-Host  $http_host;
    }
```

`$http_host` keeps the port, `$host` drops it.

**Caddy.** In the example of the bundled `Caddyfile`, internal clients reach the feed already. For another network, add this next to `@agent`:

```txt
	@feed {
		path /odata/v1/*
		remote_ip 10.20.0.0/16
	}
	handle @feed {
		reverse_proxy topfeed:8080
	}
```

**The address.** The Excel and Power BI page shows the address your browser uses. If the proxy has another name, use that one in Excel and Power BI: `https://topfeed.example.ch/odata/v1/`.

**Test it** from a computer that will use Excel or Power BI, without a key:

```bash
curl -sS -w '\n%{http_code}\n' https://topfeed.example.ch/odata/v1/
```

| Answer | Meaning |
| --- | --- |
| 401, "A key for Excel and Power BI is needed" | Everything is open. Connect with the key. |
| 403, "The feed is only available over HTTPS" | TopFeed does not trust the proxy, or `X-Forwarded-Proto` is missing |
| 403 with another text or none | The proxy refuses this computer (`allow` in nginx, `remote_ip` in Caddy) |
| 404 | The proxy does not pass on `/odata/v1/` |
| An error about the certificate | This computer does not trust the certificate of the proxy |
| No answer | A firewall blocks port 443, or the name leads to another address |

## AI assistants

Only when an admin has switched on [AI assistants](../guide/ai-assistants.md). A proxy that passes only certain paths needs this one:

| From | To | Open |
| --- | --- | --- |
| Computers with an assistant such as Claude Code or VS Code | The proxy | HTTPS (TCP 443), path `/mcp`, method `POST` |
| An assistant in the cloud | The proxy, from the internet | The same, only for the addresses the provider names |

The conditions are those of [Excel and Power BI](#excel-and-power-bi): a certificate the computers trust, a proxy TopFeed trusts, and an `Authorization` header that arrives unchanged. `X-Forwarded-Host` has to be the name the computer used, because the links in the answers are built from it.

**nginx.** Add this to the `server` block, before `location /`:

```nginx
    # AI assistants: read-only
    location = /mcp {
        allow 10.0.0.0/8;     # networks with assistants
        deny  all;
        proxy_pass http://127.0.0.1:8080;
        proxy_http_version 1.1;
        proxy_buffering off;
        proxy_set_header Host              $http_host;
        proxy_set_header X-Forwarded-For   $remote_addr;
        proxy_set_header X-Forwarded-Proto https;
        proxy_set_header X-Forwarded-Host  $http_host;
    }
```

**Caddy.** Internal clients of the bundled example reach it already. For another network, add this next to `@agent`:

```txt
	@assistants {
		path /mcp
		remote_ip 10.20.0.0/16
	}
	handle @assistants {
		reverse_proxy topfeed:8080
	}
```

Without a key, `curl -X POST` to the address answers 401 when everything is open, and 404 while AI assistants are switched off.

## Card inside TOPdesk

A proxy that passes everything on needs no extra path. If yours passes only certain paths, open these for the [TOPdesk card](../admin/topdesk-card.md):

| From | To | Open |
| --- | --- | --- |
| Computers of the people who work in TOPdesk | The proxy | HTTPS (TCP 443), the paths `/embed/asset`, `/card.css` and `/favicon.svg`, method `GET` |

- The browser loads the card, not the TOPdesk server: nothing has to be open from TOPdesk to TopFeed.
- **Do not add headers against framing for this path.** A proxy that sets `X-Frame-Options` or a `Content-Security-Policy` of its own keeps the card empty. TopFeed sets the right ones itself.
- TopFeed must trust the proxy and get `X-Forwarded-Proto: https`, or the card answers 403.
- The link "Open in TopFeed" on the card leads to the web interface and works only where that is open.

> [!WARNING]
> The access log of the proxy can contain the card keys, because they are in the query of the address. Whoever reads it can open the cards. Protect the log, or leave out the query for this path: in nginx, log `$uri` instead of `$request` in a `log_format` of its own.

## Dashboards behind a link

The same holds for [dashboards on a screen](../guide/dashboards.md#links):

| From | To | Open |
| --- | --- | --- |
| Screens and browsers that open a link | The proxy | HTTPS (TCP 443), the paths `/view`, `/dashboard.css`, `/dashboard.js` and `/favicon.svg`, method `GET` |

- TopFeed must trust the proxy and get `X-Forwarded-Proto: https`. Otherwise it sees plain HTTP and answers with an empty 404, also for a valid link. The Dashboards page shows a notice then.
- The proxy must pass on the query (`?key=...`) and must not store the answers.
- Open the path only for the networks that need it. A link does not have to work from the internet to be on a screen in the office.

> [!WARNING]
> The access log of the proxy can contain the keys of the links, as for the TOPdesk card. Protect the log, or leave out the query for this path.
