# Troubleshooting { #troubleshooting }

This page helps admins fix common problems with logs, cache size, game names, the API key, and prefill.

Before you work through the entries below, open **Management → Status Check**. It tests DNS, cache reachability, and whether recent downloads used the cache, and it often names the cause.

### Logs are not processing

1. Check the log path under **Management → Logs & Cache → Log Processing**.
2. Confirm that your volume mount matches `LanCache__LogPath`.
3. On the **Log Processing** card, open the **Actions** menu and choose **Process All**.
4. If nothing is processed, read the container logs with `docker logs lancache-manager`.

When processing finishes, the card shows the read position as "(caught up)" and new entries appear on the **Downloads** page.

### The web UI says "No log sources" (but the log file exists)

Point `LanCache__LogPath` at the directory that holds `access.log`, for example `/logs`. The full file path `/logs/access.log` also works, because LANCache Manager looks in that file's directory.

LANCache Manager reads `access.log` and its numbered rotations. On a bare-metal LANCache it also reads the per-service files, such as `steam-access.log` (see [Bare-Metal LANCache](bare-metal-lancache.md)). Logs under other filenames are ignored.

Confirm each item in order:

1. Your volume mounts the host log directory into the container, for example `- /host/path/lancache/logs:/logs`.
2. `LanCache__LogPath` uses the *container* path (`/logs` or `/logs/access.log`), not the host path.
3. The file is readable from inside the container: `docker exec -it lancache-manager cat /logs/access.log | head`.

If `cat` prints log lines, permissions are not the problem. Check the configured path instead.

Network shares (NFS/SMB) are supported. A trailing `+` in `ls -la` output, such as `-rw-r--r--+`, is an NFS ACL marker and does **not** block reads.

### Cache size or disk usage is not showing on the Dashboard

`LanCache__CachePath` must point at the directory that **directly contains the hashed cache folders** (named like `00`, `1a`, `ff`), not its parent.

A standard LANCache (monolithic) layout nests the content one level down. If you mount your cache data directory to `/cache`, the hashed folders are usually at `/cache/cache`, so set `LanCache__CachePath=/cache/cache`.

If the path is one level too high, the **Dashboard** shows the drive but reports no cache usage. Network-mounted (NFS/SMB) caches behave the same way.

Check what is at the path:

```bash
docker exec -it lancache-manager ls /cache
# you should see the hashed folders (00, 1a, ... ff), not a single "cache" folder
```

### Games are not being identified

**Steam:**

1. Open **Management → Schedules**, find the **Steam Game Mapping** row, and click **Run Now** (the play icon at the end of the row).
2. If some games still have no name, sign in to your Steam account on the **Steam** card under **Management → Integrations**, then run the mapping again. Public mappings work without an account.
3. To re-import the history, open **Management → Logs & Cache**. On the **Log Processing** card, open the **Actions** menu, choose **Reposition**, and then **Start from Beginning**.
4. Choose **Process All** from the same menu. Already-processed entries are skipped, so reprocessing is safe. The exception is history you imported from another database: downloads that are also in these logs are counted twice, so process the logs first and import afterward.

If LANCache Manager cannot read the log folder, it refuses the reposition and keeps the old read position. The message is "The log count for '<datasource\>' could not be read. Check its log directory, then try again."

**Epic:**

1. Open **Management → Integrations** and click **Login with Epic Games**.
2. Open **Management → Schedules**, find the **Epic Game Mapping** row, and click **Run Now**. The mapping service queries the Epic API to identify the games in your cache.

Game names and cover art appear when the mapping run finishes.

### Lost API key

```bash
# from the host, if /data is bind-mounted (the default docker-compose.yml)
cat ./data/security/api_key.txt

# from anywhere, reading straight from inside the container (also works with named volumes)
docker exec lancache-manager cat /data/security/api_key.txt
```

On Windows Git Bash, prefix the `docker exec` form with `MSYS_NO_PATHCONV=1` (`MSYS_NO_PATHCONV=1 docker exec lancache-manager cat /data/security/api_key.txt`) or the path gets rewritten to a local Windows path.

Later container restarts print the file path and a short hint, not the full key. The full key is written to the logs only when it is first created or after you rotate it.

To rotate the key, use one of these methods:

| Method | Effect |
|---|---|
| Click **Regenerate** at **Management → Settings** as the primary administrator | Replaces the key at once. It also signs out every session, deletes the other user accounts, and clears the saved game logins. See [Access and sign-in](sign-in.md). |
| Stop the container, delete `./data/security/api_key.txt`, and start the container again | Creates a new key, prints it once in the container logs, and signs out every session. |

### Forgotten main administrator password

The password can be reset without deleting the database or account. On the host, restart the container, then run `docker exec -it lancache-manager /scripts/reset-main-admin-password.sh`. [Password Recovery](password-recovery.md) covers other container names and source installs.

### Permission issues

Make sure `PUID` and `PGID` match the owner of your cache and log files:

```bash
ls -n /path/to/cache
```

### Database upgrade failed

The browser shows **Database upgrade** with the **Failed** status and a message that names the cause and what to do. The page has no retry button and stays up until you restart the container; the container log (`docker logs lancache-manager`) has the error details.

If a database command timed out, the container log notes that one database command may take 30 minutes at most.

### The container stops with "could not check ... for an existing database"

This applies to embedded mode. The start script looks for a database in `/data/postgresql` first, and in `/var/lib/postgresql/data` when the first folder holds none. If one of these folders cannot be read, the container stops and creates or changes no database, so an existing database is not replaced by an empty one.

1. Read the reason with `docker logs lancache-manager`. The line starts with `[postgres] ERROR: could not check` and names the folder.
2. Check the disk, the mount, and the permissions of that folder.
3. Start the container again.

### Prefill does not run

The checklist is the same for all five platforms. Check each item in order:

1. Confirm that the Docker socket (`/var/run/docker.sock`) is mounted.
2. Confirm that you are signed in as **Primary admin** or **User** (see [Access Levels](configuration-reference.md#security)).
3. Search the container logs for `PREFILL CONTAINER NETWORK DIAGNOSTICS`. That block shows whether the prefill container has internet access and where CDN domains resolve.
4. Match what you see to this table:

    | Problem | Cause | Fix |
    |---|---|---|
    | No internet inside the prefill container | The container cannot reach the platform's servers. | Set `Prefill__NetworkMode=bridge`, which works for most setups. Confirm that your Docker network has outbound internet, and check the firewall rules for outbound traffic. |
    | Downloads fail during a run | The container often cannot resolve CDN domains to your cache. | Set `Prefill__LancacheIp=<your-cache-ip>`, which bypasses DNS for CDN traffic. [Network setup](prefill.md#prefill-network) has the full decision table, including `LancacheDnsIp` and `NetworkMode`. |
    | IPv6 traffic bypasses DNS | On a network with IPv6, queries can bypass `lancache-dns`. | Use bridge mode, where LANCache Manager disables IPv6 inside the prefill container. Docker does not allow that with host networking, so handle IPv6 at the network level for a host-mode container. |
    | Epic sign-in never completes | Sign-in finishes only after you paste Epic's code into the app. | Open Epic's sign-in page, sign in there, and paste the code into LANCache Manager. |

The Epic login is kept with the prefill container. A persistent container can stay signed in across a LANCache Manager restart when **After a restart** keeps it. A temporary session starts signed out.

To find the IP of your `lancache-dns` container:

```bash
docker inspect lancache-dns | grep IPAddress
```

### A scheduled prefill skipped services

A scheduled run uses only a container that is already running and, for Steam, Epic, and Xbox, signed in. A service without such a container is skipped. See [Scheduled Prefill](prefill.md#scheduled-prefill).

To include the skipped service:

1. Open **Management → Schedules** and click **Start** on that service in the **Scheduled Prefill** card.
2. For Steam, Epic, or Xbox, click **Manage** and sign in.

The next run includes the service. The schedule keeps its interval either way. A run is reported as unsuccessful only when no service ran at all.

### Hit rate looks lower than expected after a prefill

This is usually expected, because the number includes the prefill itself. The **Dashboard** hit rate is weighted by bytes across every client that used the cache, including the prefill container. The [Prometheus](prometheus-metrics.md) `lancache_service_hit_ratio` metrics are calculated the same way.

On an empty cache, a prefill run is close to 100% MISS and the install that follows is close to 100% HIT. Together, one game comes to roughly 50%. Each reinstall moves the number toward 66%, 75%, and higher, because the MISS bytes stay fixed while every install adds more HIT bytes.

To keep prefill traffic out of the figures, choose one option:

| Option | Effect |
|---|---|
| Pick **Stats only** or **Hidden** in the **Prefill traffic** pane on **Management → Clients** | Leaves prefill runs out of the figures and out of [`/metrics`](prometheus-metrics.md), for every address and service. Needs no client address. See [Prefill traffic](#prefill-traffic-rules). |
| Filter a client out in the **Downloads** or **Dashboard** client filter | Hides its traffic from view. The data is not changed. |

To see the hit rate of one install:

1. On the **Downloads** page, switch to the **Retro** view.
2. Open the settings panel and leave **Group by game** unchecked under **Display**.
3. Read that client's own row, or search `access.log` for its IP.

LANCache Manager counts only literal `HIT` and `MISS` values from nginx's `upstream_cache_status`, so it agrees with a manual log count.

Some misses are normal even on a clean install:

- The prefill daemon downloads only Windows/x64/English depots by default.
- An interrupted earlier run without `--force` leaves gaps.
- HTTPS or IPv6 traffic that bypasses `lancache-dns` never reaches the cache.

#### Prefill traffic { #prefill-traffic-rules }

Prefill traffic is one setting, in the **Prefill traffic** pane on the **Management → Clients** page. It applies to every address and every service, and only to downloads the manager marks as coming from a prefill run. The pane has its own **Save**; nothing changes until you click it.

| Choice | Prefill runs |
|---|---|
| **Count** | Counted like any other download. This is the setting when nothing is saved. |
| **Stats only** | Left out of the figures, kept in the Downloads list (see the table below) |
| **Hidden** | Left out everywhere except **Added to Cache** (see the table below) |

The setting handles the downloads it matches like this:

| Mode | Left out | Kept |
|---|---|---|
| **Hidden** | Total served, bandwidth saved, the hit ratio, client counts, active downloads, the Downloads list and its 24-hour history, and `/metrics` | **Added to Cache** |
| **Stats only** | The dashboard figures and `/metrics` | The Downloads list, live speeds, and **Added to Cache** |

With **Stats only** or **Hidden** saved, **Total Served** no longer equals **Bandwidth Saved** plus **Added to Cache**.

- Prefill traffic is always marked, whatever the setting. Prefill runs recorded before this install was updated to record run addresses stay in the totals.
- The setting applies to every run recorded with an address. New runs are covered within one log read. After an update, earlier runs are marked oldest first as new log lines are read, so for the first minutes some older runs can still count. A cache that logs nothing marks nothing until it logs again.

##### After the upgrade to one setting

| Change | Effect |
|---|---|
| Prefill rules saved before the upgrade | Removed once at upgrade, per-address, per-service and any-address rules alike. The setting reads **Count** until you pick **Stats only** or **Hidden**. |
| A prefill rule on the server or Docker gateway address | No longer exists. Prefill runs are recorded at those addresses, so they count until you pick **Stats only** or **Hidden**. |
| A save that sends a prefill rule with an address, a service list, or a second prefill rule | Refused with "Prefill traffic is one setting now. Reload the page and pick Count, Stats only or Hidden." This reaches a browser tab opened before the upgrade and API callers. |
| All-traffic client rules (**Count**, **Stats only**, **Hidden** per client) | Unchanged |

##### How prefill runs are recognized

When a prefill run starts, it sends one small request (`/lancache-heartbeat`) to the cache it downloads from. The manager records the address the cache logged for that request as the run's address, and marks downloads from that address, for the same service, during the run.

| Setup | Recognized |
|---|---|
| Host mode (the cache logs the daemon under its `LANCACHE_IP` address) | Yes |
| Bridge mode, on the same Docker network as the cache or another one | Yes |
| Host-mode prefill with a bridge-mode cache | Yes |
| Docker Desktop | Yes, through a shared address (see below) |
| macvlan or ipvlan | Yes |
| Rootless Docker, Podman | Yes |
| A proxy in front of the cache that passes `X-Forwarded-For` | Yes |
| A cache on another machine whose log this manager reads | Yes, through a shared address (see below) |

If other devices share the run's address, their downloads of the same service during the run count as prefill too. Docker Desktop logs every device behind a published port under one gateway address, and a cache on another machine sees the Docker host's address for every container on it.

These runs are not recognized, so they count as normal downloads:

- Runs recorded before this install was updated to record run addresses. The help on the **Prefill traffic** pane gives the start of the last of them.
- Bridge runs from before this update whose Docker network no longer exists. The update rewrites older bridge runs to the gateway of the Docker network that holds their stored address; a run whose network is gone is left as it was.
- A run whose start request failed. The daemon log names the failure.
- A run whose start request was answered by a cache whose log this manager does not read. Nothing is logged where the manager looks; check that the cache's log is a datasource of this manager.
- A run whose start request was answered by a proxy that answers `/lancache-heartbeat` itself. The cache never sees the request, so nothing is logged.
- Bridge runs from prefill images older than this release, unless the cache logs the container's own address.

### Debug logging

Turn on debug logging when path auto-detection fails, prefill containers do not start, volume mounts look wrong, or you are on an unusual platform. The logs then add detail on:

- Path resolution (container and host paths)
- File system operations and permission checks
- Docker socket communication and container detection
- Volume mount detection
- Linux/Windows platform differences

To collect debug logs:

1. Add this variable to the service in your Compose file:

    ```yaml
    environment:
      - Logging__LogLevel__LancacheManager.Infrastructure.Platform=Debug
    ```

2. Run `docker compose up -d` to recreate the container.
3. Reproduce the problem.
4. Read the output with `docker logs lancache-manager`.
5. Remove the variable and run `docker compose up -d` again, because debug logging writes many lines.
