# Server address and certificate

How agents reach TopFeed when its certificate is not trusted yet, and when it has more than one address.

## Untrusted server certificate

A fresh TopFeed server uses a self-signed certificate, and devices do not trust it. The agents check the certificate by default and stop with a clear message when the check fails. The proper fix is a certificate from an authority your devices trust (see [HTTPS and certificates](../install/https.md)).

Until then, or for a test, the agents can skip the check:

| Platform | Option |
| --- | --- |
| Windows | `-Insecure` (alias `-SkipCertificateCheck`) |
| Linux and macOS | `--insecure` (alias `-k`) |
| Both | Environment variable `TOPFEED_INSECURE=1` |

The connection stays encrypted, but the device can no longer tell the real server from someone pretending to be it. Use it inside your own network and remove it once the server has a certificate the devices trust. Agents from 1.4 still check TopFeed's signature on updates and check-in answers (see [Signed updates and answers](./updates.md#signed-updates-and-answers)), but the inventory and the agent secret are only as safe as the connection.

- The **Agent deployment** page has a switch "Agents accept an untrusted server certificate". It is on while the server uses its self-signed certificate. The install commands and the downloadable scripts on that page then contain the option.
- An installation remembers the option (`config.json` on Windows, `agent.conf` on Linux and macOS), so the scheduled runs use it too. Every run writes a warning to the agent log.
- To switch it off, install again without the option. A new installation does not take the option over from the old one. A downloaded script that has the option built in keeps it; there, add `--no-insecure` (Linux and macOS), `-Insecure:$false` (Windows) or `TOPFEED_INSECURE=0`.

### Windows, one command

```powershell
[Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor 3072; $env:TOPFEED_INSECURE='1'; if ($PSVersionTable.PSVersion.Major -ge 6) { irm -SkipCertificateCheck https://topfeed.example.com/agent/windows | iex } else { if (-not ('TopFeedTrustAll' -as [type])) { Add-Type 'using System.Net.Security; using System.Security.Cryptography.X509Certificates; public static class TopFeedTrustAll { public static bool Accept(object sender, X509Certificate certificate, X509Chain chain, SslPolicyErrors errors) { return true; } public static RemoteCertificateValidationCallback Callback { get { return new RemoteCertificateValidationCallback(Accept); } } }' }; [Net.ServicePointManager]::ServerCertificateValidationCallback = [TopFeedTrustAll]::Callback; irm https://topfeed.example.com/agent/windows | iex }
```

### Linux and macOS, one command

```bash
curl -fsSLk https://topfeed.example.com/agent/unix | sudo bash -s -- --install --insecure
```

### Downloaded script

```
.\topfeed-agent.ps1 -Server https://topfeed.example.com -Insecure -Install
sudo bash topfeed-agent.sh --server https://topfeed.example.com --insecure --install
```

## Devices that do not reach TopFeed

An [integration proxy](../admin/integration-proxies.md#push-agents) in their network can pass on their reports. Install the agent with the command that the proxy shows: it has the address of the proxy in it.

## Several server addresses

Some devices reach TopFeed under another address, for example through a reverse proxy from outside the network. Add such addresses on the Agent deployment page under "Server address":

- Choose the address above the commands. The install commands and downloads then use it, and the agents on those devices are installed with it.
- **Also as fallback** (on by default): every agent receives the address at its check-in and tries it when its own address does not answer. A notebook installed in the office then still reports from home through the proxy. The agent sends its secret to these addresses as well, so list only addresses that lead to this TopFeed.
- The device page shows under "Reaches TopFeed at" which address the agent used last.
- Behind a reverse proxy, name the proxy on the Certificates page ("Reverse proxy") or in `ForwardedHeaders` in the [configuration](../install/configuration.md), so TopFeed sees the address of each device and not only the proxy's. Rate limits and the address on the Agent approvals page depend on it. See [Reverse proxy](../install/reverse-proxy.md#nginx) for an nginx example that lets only agents through.
