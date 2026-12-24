# Bare-Metal LANCache { #bare-metal }

This page connects LANCache Manager to a [zeropingheroes/lancache-bare-metal](https://github.com/zeropingheroes/lancache-bare-metal) cache, where nginx runs directly on the host instead of in Docker. It is for admins who already run that cache.

Bare-metal LANCache logs differently from a container install:

- It writes one log file per service to `/srv/lancache/logs/http/`: `steam-access.log`, `blizzard-access.log`, `epicgames-access.log`, `riot-access.log`, `windows-update-access.log`, and `fallback-access.log`.
- The logs use an `http-detailed` format with no service tag.

LANCache Manager reads this layout as-is. You mount the log and cache directories, and no nginx changes are needed.

### Full Compose example

1. Save this file as `docker-compose.yml` and adjust the IDs, time zone, and paths to your host:

    ```yaml
    services:
      lancache-manager:
        image: ghcr.io/regix1/lancache-manager:latest
        container_name: lancache-manager
        restart: unless-stopped
        # Share the host PID namespace so the manager can find the host nginx and
        # ask it to reopen its logs after a removal or rewrite.
        pid: host
        # Docker grants CAP_KILL by default and the image keeps it while dropping
        # to the non-root PUID below. Uncomment only if your deployment uses
        # cap_drop to trim the default capability set.
        # cap_add:
        #   - KILL
        ports:
          - "8080:80"
        environment:
          - PUID=33          # keep your normal non-root IDs; root is not required
          - PGID=33
          - TZ=America/Chicago
          - LanCache__LogPath=/logs
          - LanCache__CachePath=/cache
        volumes:
          - ./data:/data                       # database, API key, themes, prefill state
          - /srv/lancache/logs/http:/logs:ro   # bare-metal per-service logs; drop :ro to allow log removal
          - /srv/lancache/data:/cache:ro       # drop :ro to allow cache clearing; game removal needs both without :ro
    ```

2. Start the container:

    ```bash
    docker compose up -d
    ```

LANCache Manager detects the per-service log layout, and traffic appears.

Notes:

- **Removals:** removing a game or service deletes cache files and rewrites the logs, so both `/logs` and `/cache` must be mounted without `:ro`.
- **`docker run`:** the matching options are `--pid=host` and, only after a `cap_drop`, `--cap-add=KILL`.
- **Parent log folder:** mounting `/srv/lancache/logs` also works. LANCache Manager finds the `http/` folder on its own.
- **Containerized nginx with bare-metal logs:** if nginx runs in a container but writes the per-service log layout, skip `pid: host` and mount the Docker socket instead (`/var/run/docker.sock:/var/run/docker.sock`).

#### Why `pid: host` is set

After a removal, LANCache Manager rewrites a log file. Nginx must reopen that file, or it keeps writing to the deleted inode.

- With host PID visibility and `CAP_KILL`, LANCache Manager signals the host nginx automatically.
- Without them, removals still complete, but the reopen is reported as failed so you can run `nginx -s reopen` yourself.

### Log rotation

LANCache Manager never truncates or rotates bare-metal log files. Its scheduled job only asks nginx to reopen the current ones. Keep log growth under the host's `logrotate`, and have the rule reopen nginx afterward:

```text
postrotate
    nginx -s reopen
endscript
```

### What works

Everything log-based and disk-based, for the five services bare-metal caches:

- **Monitoring:** live activity, the dashboard, download history, client and service stats, and game naming (Steam depots, Blizzard products, Riot hosts).
- **Logs:** per-service log counts, log removal, and deleting log files.
- **Disk:** game and service removal, repeated-miss corruption scanning, eviction tracking, and clearing the whole cache. Every deletion double-checks the file's own embedded cache key first.

**A note on hit rates:** Blizzard and Windows Update downloads arrive in slices of your install's `CACHE_SLICE_SIZE` (1 MiB by default; see [Cache slice size](configuration-reference.md#cache-slice-size)), and nginx logs the cache status of only the first slice. Their hit/miss ratio is therefore an approximation (byte counts stay exact). Container installs slice the same way, so this is not bare-metal specific.

### What does not work: Xbox

**Xbox prefill is not supported on a bare-metal cache.** It needs a container-based LANCache.

- Bare-metal LANCache serves five services (Steam, Blizzard, Epic, Riot, and Windows Update). It ships no Xbox Live virtual host, so it never writes an `xboxlive-access.log`.
- Xbox traffic that does reach the cache lands in the catch-all `fallback-access.log`. LANCache Manager never ingests that log, because its records cannot be attributed to a service.
- An Xbox prefill session runs to completion, but no Xbox download reaches the dashboard, download history, or service stats, and no disk feature can act on what it wrote.

The other four platforms (Steam, Epic, Battle.net, and Riot) each have their own bare-metal log and prefill normally.

### Alternative: switch bare-metal to the standard log format

You can patch the bare-metal nginx configuration to write the container-style combined log instead. Read this warning first.

!!! warning "Do not remove games or scan for corruption on a patched cache"
    - With the combined log, LANCache Manager treats the install as a standard container. The files on disk still use bare-metal cache keys, so game removal and corruption scans look for files that do not exist.
    - While the old per-service logs sit next to the combined log, LANCache Manager refuses those features.
    - **Clear Cache** works either way.

**Version note:** logging `$http_x_forwarded_for` needs a LANCache Manager release newer than v1.10.6. Versions v1.10.6 and older drop every line where that field is filled. `:dev` images built before 29 Sep 2026 also drop those lines, even though they show version 1.10.7.

1. Add the standard format to the `http {}` block of `nginx.conf`:

    ```nginx
    log_format cachelog '[$cacheidentifier] $remote_addr / $http_x_forwarded_for - - [$time_local] "$request" $status $body_bytes_sent "$http_referer" "$http_user_agent" "$upstream_cache_status" "$host" "$http_range"';
    ```

2. In each site file under `caches-available/`, set the service name. Replace the site's existing `access_log` directive (the one that writes its per-service `http-detailed` log) with the shared one below, so nginx writes each request to one log file only:

    ```nginx
    set $cacheidentifier steam;   # blizzard / epicgames / riot / wsus per site
    access_log /srv/lancache/logs/http/access.log cachelog;
    ```

3. Reload nginx with `sudo nginx -s reload` (or `systemctl reload nginx`).
4. Mount `/srv/lancache/logs/http` as shown in the [Compose example](#full-compose-example).

Nginx then writes every service to `/srv/lancache/logs/http/access.log`, and LANCache Manager reads it as a standard combined log.
