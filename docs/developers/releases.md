# Releases

`.github/workflows/release.yml` publishes the images. Push a version tag:

```sh
git tag v1.2.3
git push origin v1.2.3
```

The workflow then:

1. runs all tests against a PostgreSQL service container, except the agent on macOS (GitHub is often short of Macs; the pull request and the push to `main` run it)
2. builds the three images, starts each one, and checks the health endpoint, the setup page and the non-root user; the proxy also has to keep its data over a restart
3. builds for `linux/amd64` and `linux/arm64` and pushes to the GitHub Container Registry as `ghcr.io/<owner>/topfeed`, `ghcr.io/<owner>/topfeed-full` and `ghcr.io/<owner>/topfeed-proxy`
4. creates the GitHub release with generated notes

| Git tag | Image tags |
| --- | --- |
| `v1.2.3` | `1.2.3`, `1.2`, `1`, `latest` |
| `v0.4.1` | `0.4.1`, `0.4`, `latest` (no major tag for `0.x`) |
| `v1.3.0-rc.1` | `1.3.0-rc.1` only, marked as pre-release |

"Run workflow" in the Actions tab runs the tests and builds the images without publishing anything. Use it to check a change to the `Dockerfile` or the workflow.

After the first release of a fork, check the visibility of the packages on GitHub: a new package can start as private, and others can only pull it without signing in once it is public.
