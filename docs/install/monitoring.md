# Monitoring

| Check | Use |
| --- | --- |
| `GET /health/live` | Container liveness. Used by the image's own health check. |
| `GET /health/ready` | Database reachable and migrated. Use for the proxy or an uptime monitor. |
| `GET /api/v1/health` | Overall state of the integrations. With a monitoring key (header `X-API-Key`) it returns details. |

Logs go to the container's standard output (`docker compose logs topfeed`). Set `Serilog__MinimumLevel__Default=Debug` only for troubleshooting.

The endpoints are described in the [API reference](../developers/api.md#health). To send the audit log, alerts and errors to a SIEM, see [Syslog](./syslog.md).
