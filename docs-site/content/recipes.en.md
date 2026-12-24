# Unraid / Recipes { #recipes }

This page shows how to install LANCache Manager on Unraid with the supplied Docker template. It is for Unraid administrators who manage containers in the Unraid web interface.

Other setups have their own guides:

- [Multiple Datasources](multiple-datasources.md): split caches or combine several LANCache servers.
- [Reverse Proxy](reverse-proxy.md): put nginx in front of LANCache Manager.
- [Prometheus Metrics](prometheus-metrics.md): scrape `/metrics` and run example queries.

## Unraid { #unraid }

The repo ships a Docker template at [`unraid/lancache-manager.xml`](https://github.com/regix1/lancache-manager/blob/main/unraid/lancache-manager.xml). It tracks the same paths and environment variables as [`docker-compose.yml`](https://github.com/regix1/lancache-manager/blob/main/docker-compose.yml), with Unraid defaults for `PUID=99` / `PGID=100` (`nobody:users`).

### Install the template

1. Save [`unraid/lancache-manager.xml`](https://github.com/regix1/lancache-manager/blob/main/unraid/lancache-manager.xml) to `/boot/config/plugins/dockerMan/templates-user/` on your Unraid server, or paste the [raw file URL](https://raw.githubusercontent.com/regix1/lancache-manager/main/unraid/lancache-manager.xml) into **Docker → Add Container → Template**.
2. Set **LANCache Logs** and **LANCache Cache** to your LANCache share paths.
3. Keep **Docker Socket** mounted if you want nginx log reopen and Steam, Epic, Battle.net, Riot, and Xbox prefill.
4. Under **Show more settings**, set **Prefill Cache Server IP** to your LANCache HTTP IP when auto-detection is unreliable (recommended for Battle.net).
5. Click **Apply** to create and start the container.
6. Read the API key, which the first-run setup asks for:

    ```bash
    docker exec lancache-manager cat /data/security/api_key.txt
    ```

    On first start the key is also printed in the container logs. Later restarts print only a hint, so use the file.

7. On the Unraid **Docker** tab, click the container icon and select **WebUI**.

LANCache Manager opens on first-run setup, where you choose how users sign in and then complete the **Setup Wizard**.

### Notes

- Required paths and variables match the Compose quick start: `/data`, `/logs`, `/cache`, `TZ`, `LanCache__LogPath`, `LanCache__CachePath`.
- Advanced settings cover PostgreSQL mode, security, all five prefill daemon images, stall timeout, nginx rotation schedule, and reverse-proxy helpers (`Security__KnownProxyNetworks`, `Security__ForceSecureCookies`). `Security__ForceSecureCookies=true` [blocks sign-in over plain HTTP](reverse-proxy.md#before-you-start).
- Host-run nginx (bare-metal) needs Extra Parameters `--pid=host` so the manager can ask nginx to reopen logs after a removal. Root (`PUID=0`) is not required.
- Full variable reference: [Configuration Reference](configuration-reference.md).
