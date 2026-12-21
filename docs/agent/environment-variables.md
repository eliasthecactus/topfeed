# Environment variables of the agent

Both scripts read these variables. Note that `sudo` drops the environment unless you use `sudo -E`.

| Variable | Meaning |
| --- | --- |
| `TOPFEED_SERVER` | Server address |
| `TOPFEED_ENROLLMENT_KEY` | Enrollment key |
| `TOPFEED_INTERVAL_HOURS` | Report interval |
| `TOPFEED_DRY_RUN=1` | Dry run |
| `TOPFEED_NO_SOFTWARE=1` | No software collection |
| `TOPFEED_NON_PERSISTENT_VDI=1` | Windows only: same as `-NonPersistentVdi` |
| `TOPFEED_INSECURE=1` | Accept an untrusted server certificate |
| `TOPFEED_INSECURE=0` | Check the certificate, also when the script or the installation says otherwise |
| `TOPFEED_ALLOW_UPDATE=1` / `0` | Allow (or not) updates started by TopFeed, same as `-AllowUpdate` / `--allow-update` |
| `TOPFEED_ALLOW_EXTENSIONS=1` / `0` | Run (or not) extensions from TopFeed, same as `-AllowExtensions` / `--allow-extensions` |
| `TOPFEED_COLLECT_ACCESS=1` / `0` | Collect (or not) accounts and access, same as `-CollectAccess` / `--collect-access` |
| `TOPFEED_ACTION=install|run|uninstall` | Action for the Windows one-liner, where parameters cannot be passed |

Order of precedence: parameter, then environment variable, then the installed configuration, then the configuration block inside the script.
