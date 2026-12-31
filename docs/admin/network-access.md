# Network access

Path `/network-access`. Which IP addresses and networks may open which part of TopFeed: the web interface, the cards inside TOPdesk, the dashboards behind a link and more. Off by default.

It is meant for an installation without a [reverse proxy](../install/reverse-proxy.md) that decides this. Behind a proxy it works too, see [below](#behind-a-reverse-proxy). The rules come before sign-in, keys and links and replace none of them: whoever is let in still has to sign in or needs the key.

This is about addresses, not people. What a person may do after signing in depends on the role, see [Admin UI](../install/security.md#admin-ui).

## Set it up

1. Open **Network access** under System. The page says as which address TopFeed sees you. If it adds a warning, read [In a container](#in-a-container) or [Behind a reverse proxy](#behind-a-reverse-proxy) first.
2. Under "Web interface", add the networks of the people who work with TopFeed, for example `10.0.10.0/24 Admins`. What comes after the space is a note for you.
3. Look through the other parts and choose who may open each of them.
4. Switch on "Limit access by address" and save.

The rules apply at once, without a restart. A page that is open at an address that is no longer allowed loses its connection. TopFeed does not save rules that would keep out the address you are working from. The same goes for the setting of the reverse proxy on the Certificates page while the rules are on.

## The parts

| Part | What it covers | At first |
| --- | --- | --- |
| Web interface | The sign-in, all pages, and everything that is in no other line | Only the addresses you enter |
| Card inside TOPdesk | `/embed/asset`, opened by the browsers of the people who work in TOPdesk | Same as the web interface |
| Dashboards behind a link | `/view`, opened by screens and browsers without signing in | Same as the web interface |
| Excel and Power BI | `/odata/v1/` | Same as the web interface |
| AI assistants | `/mcp` | Same as the web interface |
| Push agents | `/api/v1/agent/*`, `/api/v1/ingest/*` and the scripts under `/agent/*` | Everyone |
| Integration proxies | `/api/v1/proxy/*`, opened by the [proxies](./integration-proxies.md) in other networks | Everyone |
| Monitoring | `/health/*` and `/api/v1/health` | Everyone |

For each part you choose one of these:

| Choice | Who gets in |
| --- | --- |
| Same as the web interface | Whoever may open the web interface |
| Everyone | Every address |
| Only these addresses | The addresses and networks in the list of this part. The list of the web interface does not count here in addition. |
| Nobody | No address |

- **Push agents, integration proxies and monitoring start with "Everyone"**, so that switching the rules on does not cut off your devices. Agents have a credential of their own. If you limit them, remember the devices at home and on the road: a device that is kept out reports nothing any more.
- Push agents that report through an integration proxy are not limited by the rule for push agents: the proxy has to be allowed.
- The agent scripts are also open to whoever may open the web interface, and the style sheets to whoever may open the web interface, the cards or the dashboards.
- The health check of the container itself always works.

An entry is an IP address (`10.0.10.5`) or a network (`10.0.10.0/24`, `fd12:3456::/48`). Host names do not work. If your clients also use IPv6, enter those networks as well.

## Who was refused

A refused address gets the answer 403 with a short text. The table "Refused" shows the addresses since the start of TopFeed, with the part they wanted. Look there when somebody cannot get in: it has the address TopFeed sees, which is not always the one the computer shows. The table keeps the latest 100. The log has a warning for each address and part, at most once an hour, and not more than 100 an hour in all.

Inside TOPdesk the browser does not show the text of a refused card, only that it could not load it.

A refused push agent writes "This device was rejected by an administrator" to its log, because older agents know no other reason for this answer. It keeps its credential and reports again once its address is allowed.

## In a container

On a Linux server with Docker, TopFeed sees the real address of a client that connects over IPv4 to a published port. In these cases it does not, because Docker accepts the connection and opens a new one to the container:

- Docker Desktop (Windows, macOS)
- rootless Docker
- a client that connects over IPv6, when the network of the container has no IPv6 (as in the compose files)
- a connection from the Docker host itself

TopFeed then sees the gateway of the container's network, for example `172.30.50.1`, for every such client. It cannot tell them apart, so this address **only counts when it is in a list itself**. A network around it, such as `172.16.0.0/12`, does not let it in: otherwise everybody would be internal whose connection Docker forwards. If you add the gateway itself, you open the part to everybody who comes in this way.

What helps instead:

- Publish the port for IPv4 only: `TOPFEED_HTTPS_BIND=0.0.0.0` in the compose stack, which is the default. Remove the `AAAA` record of TopFeed's name if there is one.
- Put a reverse proxy in front that sees the real addresses, and trust it.
- Limit access in a firewall in front of the server.

> [!NOTE]
> Some versions of Docker Desktop use another address, such as `192.168.65.1`, which TopFeed cannot recognise. On Docker Desktop, check with a second computer that the page shows its real address before you rely on the rules.

## Behind a reverse proxy

If your proxy already decides who gets where, you need nothing here. If you want both, or want to decide it in TopFeed only:

1. Trust the proxy on the [Certificates](./certificates.md) page under "Reverse proxy", or in the [configuration](../install/configuration.md). Only then does TopFeed see the clients and not the proxy.
2. The proxy has to send `X-Forwarded-For` with the address of its client, **in place of what the client sent itself**. The bundled Caddy does. In nginx it is `proxy_set_header X-Forwarded-For $remote_addr;`: without that line nginx passes on the header of the client, and anybody could write an allowed address into it.
3. Enter the addresses of the clients, not that of the proxy.

With several proxies in a row, TopFeed takes the client from the last one only, so that one has to pass on the address of the real client.

A proxy that is trusted but does not say who its client is, and one that is not trusted, stand for everybody behind them. As with the gateway of a container, such an address only counts when it is in a list itself, and the page and the table "Refused" say so.

> [!WARNING]
> TopFeed recognises a proxy that is not trusted by the headers it adds (`X-Forwarded-*`, `X-Real-IP`, `Forwarded` or `Via`). nginx with nothing but `proxy_pass`, or a load balancer that passes on the bare connection, adds none and looks like a client. If its address lies in a network you allow, **everybody behind it gets in**. Trust the proxy, or allow no network it is in.

> [!WARNING]
> Whoever reaches TopFeed from an address you trust as a proxy can claim to be any client. With "Also trust the networks of this container" that includes every connection Docker forwards. Publish TopFeed's own port only on `127.0.0.1` then, so that the proxy is the only way in: see [Reverse proxy](../install/reverse-proxy.md).

## Locked out

If nobody can open TopFeed any more, for example because your network has new addresses or another proxy in front, switch the rules off in the configuration and create the container again:

| Installation | How |
| --- | --- |
| Compose stack | `NetworkAccess__Enabled=false` in `.env`, then `docker compose up -d` |
| All-in-one stack | The same in `.env`, then `docker compose -f docker-compose.full.yml up -d`. A compose file from before this version does not pass it on: add `NetworkAccess__Enabled: "false"` under `environment`. |
| `docker run` | Remove the container and start it again with the same options and `-e NetworkAccess__Enabled=false`. The data is in the volume. |

The rules are then ignored and every part is open. Correct them on the page, remove the setting and create the container again.

TopFeed does not start when the stored rules cannot be read, instead of being open to everybody. The same setting helps.

## Where it is stored

In the database, with every change in the [audit log](./audit-log.md). "Reset the data" keeps the rules. "Reset everything" removes them: after that TopFeed is open to every address, as after the installation.
