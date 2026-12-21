# Syslog

On the **Syslog** page (System) TopFeed sends what matters for security and operation to a syslog server or SIEM, in the format of RFC 5424:

| MSGID | What | Severity |
| --- | --- | --- |
| `audit` | Every entry of the audit log, when it is stored: changed settings and integrations, decisions on devices and alerts, approved and revoked agents, the local administrator | notice |
| `alert` | An alert raised or raised again; resolved | warning; informational |
| `log` | Errors from TopFeed's log (optionally warnings), for example a failed sync run or a source that cannot be reached | error, critical for a crash, warning |
| `test` | The test message of the page | notice |

The details are structured data with the SD-ID `topfeed@32473` (32473 is the enterprise number RFC 5612 sets aside for examples, as TopFeed has none of its own):

```
<133>1 2026-12-21T13:30:00.000000Z topfeed-01 topfeed 1 audit [topfeed@32473 user="admin" area="settings" key="rules" old="..." new="..."] admin changed settings: rules
<132>1 2026-12-21T13:45:10.120000Z topfeed-01 topfeed 1 alert [topfeed@32473 event="raised" type="Stale" key="stale:..." device="..." count="1" details="..."] NB-0045: not seen for 40 days
```

- **UDP** sends each message as one datagram of at most 2'048 bytes; nothing confirms it arrived. **TCP** and **TLS** (RFC 6587 and RFC 5425, octet counting) send messages of up to 8 KiB, notice when the server is gone and send the waiting messages later. Long values (old and new settings) are cut to fit.
- **TLS** checks the certificate of the syslog server like every other connection of TopFeed: valid for the server name and trusted by the system or by a certificate authority on the Certificates page.
- While the server cannot be reached, TopFeed tries again after 5 seconds, then less often, up to every minute. Up to 10'000 messages wait in memory; beyond that the oldest are dropped, and the page counts them. Messages that wait are lost when TopFeed restarts.
- A message is sent only for what was really stored: an audit entry of a change that failed is not sent.
- A change of the syslog settings themselves goes to the server of before and to the new one, so switching forwarding off or moving it elsewhere shows up on the server that was used until then.
- The log keeps TopFeed's own warnings about the syslog server; they are not sent to it.

## The Syslog page

Path `/syslog`. Sends the audit log, alerts and errors to a syslog server, for example a SIEM. Off by default; changes apply at once and are in the audit log.

- **Syslog server**: on or off, server name or IP address, protocol (UDP, TCP, TLS), port (empty: 514, with TLS 6514), facility (local0 by default) and the server name the messages carry (empty: the name of the machine or container).
- **What TopFeed sends**: audit log, alerts, errors, and optionally warnings.
- **Test and status**: "Send test message" sends one message with the settings on the page, also before you save them; over UDP it cannot tell whether it arrived. Below: messages sent since the start, the last one, how many wait, how many were dropped, and the last error.
