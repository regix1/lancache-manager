# LANCache Manager

LANCache Manager is a web UI for [LANCache](https://lancache.net/). It is for admins who want to monitor and manage a cache server from a browser instead of a terminal. This page lists what the app does and which guide to read first.

The **Dashboard** is the live view: **Bandwidth Saved**, **Cache Hit Ratio**, **Top Clients**, and **Service Analytics**. The **Downloads** page lists every cached game with its cover art, size, and per-client history. Prometheus metrics are exposed by default, including per-game bandwidth and hit rates.

The app also acts on the cache:

- Prefill Steam, Epic, Battle.net, Riot, and Xbox games before an event, by hand or on a schedule.
- Maintain the cache with **Log Processing**, **Clear Cache**, and **Corruption Detection and Removal**.
- Find the cause of a problem with **Status Check**.

!!! important "Always pull the `latest` tag"

    GitHub's package page surfaces `:dev` because dev builds publish more often, but `:dev` is for testing only and can break at any time.

    ```bash
    docker pull ghcr.io/regix1/lancache-manager:latest
    ```

## Where to start

| If you want to | Read |
|---|---|
| Get it running | [Quick Start](quick-start.md) |
| Choose how users sign in | [Access and sign-in](sign-in.md) |
| Move up from an older version | [Upgrading](upgrading.md) |
| See what each page does | [What You Get](what-you-get.md) |
| Prefill games before an event | [Prefill](prefill.md) |
| Run against a non-Docker cache | [Bare-Metal LANCache](bare-metal-lancache.md) |
| Set up on Unraid | [Unraid / Recipes](recipes.md) |
| Split or combine cache servers | [Multiple Datasources](multiple-datasources.md) |
| Tune settings and environment variables | [Configuration Reference](configuration-reference.md) |
| Fix something that is not working | [Troubleshooting](troubleshooting.md) |
