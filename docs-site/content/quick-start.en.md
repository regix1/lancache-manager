<a id="docker-compose"></a>

# Quick Start { #quick-start }

This guide installs LANCache Manager with Docker Compose and completes first-run setup. It is for admins who already run a LANCache server and do not have LANCache Manager installed yet.

## Prerequisites

- A running LANCache whose logs and cache this host can read.
- Docker with the Compose plugin (`docker compose`).

## Install

1. Create a `docker-compose.yml` file. Change the host paths, `PUID`, `PGID`, and `TZ` to match your host. The default image bundles its own PostgreSQL, so this one file is the whole install:

    ```yaml
    services:
      lancache-manager:
        image: ghcr.io/regix1/lancache-manager:latest
        container_name: lancache-manager
        restart: unless-stopped
        ports:
          - "8080:80"
        volumes:
          - ./data:/data
          - /mnt/lancache/logs:/logs:ro
          - /mnt/lancache/cache:/cache:ro
          - /var/run/docker.sock:/var/run/docker.sock  # Optional: for prefill and log rotation
        environment:
          - PUID=33
          - PGID=33
          - TZ=America/Chicago
          - LanCache__LogPath=/logs/access.log
          - LanCache__CachePath=/cache
    ```

2. Check the mounts before you start the container:

    - **Cache path:** `LanCache__CachePath` must point at the directory that *directly contains* the hashed cache folders (`00`, `1a`, ... `ff`). A standard monolithic LANCache nests them one level down. If your mount shows a single `cache/` folder inside, use `LanCache__CachePath=/cache/cache` instead. Details are in [Troubleshooting](troubleshooting.md#troubleshooting).
    - **Write access:** remove `:ro` from the `/cache` mount to clear the cache from the UI. Removing a game or service, evicted data, or files that the repeated-miss scan finds also rewrites the logs, so remove `:ro` from the `/logs` mount too.
    - **Docker socket:** only prefill and nginx log rotation need it. Without it, the app hides the **Prefill** tab.

3. Start the container:

    ```bash
    docker compose up -d
    ```

## Complete first-run setup

1. Read the API key from inside the container:

    ```bash
    docker exec lancache-manager cat /data/security/api_key.txt
    ```

    On first start, the key is also printed in the container logs. Later restarts print only a hint, so use the file.

2. Open `http://localhost:8080`. If the browser runs on another device, replace `localhost` with the address of the Docker host.
3. Choose how users sign in, then enter the API key. [Access and sign-in](sign-in.md) explains each mode.
4. Complete the **Setup Wizard**:

    | Step | What it does |
    |---|---|
    | **Database Setup** | Sets the PostgreSQL credentials. |
    | **Administrator Account** | Creates the account you sign in with. It appears when the sign-in mode uses a username and password. |
    | **Permissions Check** | Checks the permissions of your mounts. |
    | **Import Historical Data** | Imports download history from an external database. Skip it if you have no database from an earlier installation. If your logs still hold the same downloads, skip it too, process the logs, and import afterward from **Management → Data**. |
    | **Platform Setup** | Sets up Steam depot mapping, with optional Epic and Xbox sign-in. |
    | **Log Processing** | Processes existing cache logs so downloads show game names and cover art. |

    From **Permissions Check** onward, you can go back a step unless an operation is running.

When the wizard finishes, the **Dashboard** opens. The **Downloads** page lists the games found in the processed logs.

## Repeat setup tasks later

The **Setup Wizard** runs once. You can repeat these tasks at any time:

| Task | Where |
|---|---|
| Import log history again | **Management → Logs & Cache**: on the **Log Processing** card, open the **Actions** menu and select **Process All**. |
| Refresh Steam depot mapping | **Management → Schedules**: click **Run Now** on **Steam Game Mapping**. |

## Test with docker run

`docker run` needs absolute host paths for its volume mounts. Relative paths such as `./data` work only in Compose.

```bash
docker run -d \
  --name lancache-manager \
  -p 8080:80 \
  -v /srv/lancache-manager/data:/data \
  -v /path/to/lancache/logs:/logs:ro \
  -v /path/to/lancache/cache:/cache:ro \
  -e PUID=33 \
  -e PGID=33 \
  -e TZ=America/Chicago \
  -e LanCache__LogPath=/logs/access.log \
  -e LanCache__CachePath=/cache \
  ghcr.io/regix1/lancache-manager:latest
```
