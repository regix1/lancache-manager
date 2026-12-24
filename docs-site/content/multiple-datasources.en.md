# Multiple Datasources { #multiple-datasources }

This page shows how to configure LANCache Manager when services are split across cache directories, or when several LANCache servers feed one instance. An installation with a single LANCache instance does not need it.

A datasource is a paired log and cache directory. Each one is processed and tracked separately, then aggregated in the **Dashboard** and **Downloads** views.

The datasource name is its durable identity. Keep the name unchanged when you move or temporarily disable a source. Downloads and log observations from disabled or retired names stay readable. Global removal can use the retained URL history, but it changes files only for active datasources whose source capture completed successfully.

Common reasons to use it:

- **Outsourced services:** Steam lives on a separate drive from everything else.
- **Multiple LANCache instances:** separate cache servers for different rooms or purposes.
- **Segmented storage:** different services on different partitions.

### Auto-discovery (recommended)

1. In your Compose file, point LANCache Manager at the parent directories and turn on discovery:

    ```yaml
    environment:
      - LanCache__LogPath=/logs
      - LanCache__CachePath=/cache
      - LanCache__AutoDiscoverDatasources=true
    ```

2. Recreate the container with `docker compose up -d`.

Each matched pair appears under **Management → Logs & Cache** with its name and log path.

#### What discovery scans

Discovery walks your cache and log paths together, level by level, to a maximum of three levels below the root. That depth is fixed and not configurable. Any level where both a cache folder and a log folder have content becomes a datasource, and finding one does not stop the search inside it:

- **Root (level 0):** if `/logs` contains `access.log` or per-service `*-access.log` files, and `/cache` contains LANCache hash directories (`00/`, `01/`, etc.), the root becomes "Default".
- **Nested folders (levels 1 to 3):** any matched cache/log pair becomes a datasource named after its cache folder (e.g. `/cache/steam` + `/logs/steam` → "Steam").
- **Level 4 and deeper:** never scanned. Move the folder up, or configure it manually.

#### Matching rules


- **Names are matched** by exact path first. Otherwise the first log folder in ordinal name order that matches case-insensitively, or after normalization, is used. Normalization removes dashes, underscores, and spaces, and drops a trailing "s" only when the name is longer than 4 characters.
- **A differently named wrapper folder does not block discovery.** If a level holds exactly one cache folder and exactly one log folder and the two don't share a name, that pair is followed anyway. Two folders that are already valid datasources in their own right are never paired with each other.
- **Skipped without stopping the scan:** folders whose names start with `.` or `_`, LANCache's two-character hash buckets, symlinks, and unreadable branches.
- **A name that collides with one already found is skipped and logged**, rather than silently shadowing the first.
- **If nothing valid turns up anywhere,** LANCache Manager falls back to a single `default` datasource built from the paths you configured.
- **The datasource for logs directly in the configured log folder keeps its spelling.** Discovery names it `Default`, and the fallback names it `default`. LANCache Manager keeps the spelling the install already uses at every later start, also after you turn discovery on or off or name it `Default` or `default` in the settings.
- **A datasource that discovery first finds at a later start** is read from the time of the first start on, if discovery was already on when you installed LANCache Manager. This holds for an install made with a version after 1.10.7. An install made with 1.10.7 or older still imports the whole log of a named folder such as `Steam`, but its `default` datasource continues from the saved line. To import older log lines too, open the **Actions** menu on the **Log Processing** card, choose **Reposition** and **Start from Beginning**, and then **Process All**.

This example layout has a grouping parent folder and still gives three datasources (Default, Steam, Epic):

```
/mnt/lancache/
├── cache/
│   ├── 00/, 01/, a1/, ff/       ← Default cache (hash dirs at root, level 0)
│   └── outsourced/
│       ├── steam/
│       │   └── 00/, 01/, ...    ← Steam, level 2
│       └── epic/
│           └── 00/, 01/, ...    ← Epic, level 2
└── logs/
    ├── access.log               ← Default log
    └── outsourced/
        ├── steam/
        │   └── access.log       ← Steam log
        └── epic/
            └── access.log       ← Epic log
```

A cache folder with no matching log folder at the same level (or the reverse) is skipped quietly. It never becomes a datasource, and nothing errors. For drives or layouts too asymmetric for auto-discovery to pair correctly, use [manual configuration](#manual-configuration).

### Manual configuration { #manual-configuration }

For drives in separate locations or finer control, declare each datasource explicitly. Manual configuration wins over auto-discovery if both are set.

1. Add one numbered group of `LanCache__DataSources__N__*` entries per datasource to your Compose file:

    ```yaml
    environment:
      # Main LANCache
      - LanCache__DataSources__0__Name=Default
      - LanCache__DataSources__0__CachePath=/cache
      - LanCache__DataSources__0__LogPath=/logs
      - LanCache__DataSources__0__Enabled=true

      # Steam on a separate drive
      - LanCache__DataSources__1__Name=Steam
      - LanCache__DataSources__1__CachePath=/steam-cache
      - LanCache__DataSources__1__LogPath=/steam-logs
      - LanCache__DataSources__1__Enabled=true
      # Only if auto-detection cannot tell which cache-key scheme this datasource uses:
      # - LanCache__DataSources__1__SchemeOverride=bare_metal
    ```

2. Add the matching volume mounts:

    ```yaml
    volumes:
      - /mnt/lancache/cache:/cache:ro
      - /mnt/lancache/logs:/logs:ro
      - /mnt/steam-drive/cache:/steam-cache:ro
      - /mnt/steam-drive/logs:/steam-logs:ro
    ```

3. Recreate the container with `docker compose up -d`.

Each enabled datasource appears under **Management → Logs & Cache** with its name and log path. A name that differs only in letter case from one the install already uses keeps the existing spelling and continues from its saved line. Give a datasource for different logs a new name.

### Deployment and writer setup

Choose the row that matches where LANCache Manager and the process writing the logs run. Directory layout can describe the files on disk, but it does not prove which process writes them.

| Deployment | Manager configuration | Mounts and writer proof | Apply the change |
| --- | --- | --- | --- |
| Native Windows, legacy or static logs | Set `LanCache__CachePath` and `LanCache__LogPath` in the app environment or app configuration. | Point to the existing cache and log directories. For copied logs, record how the copy is refreshed. | Restart LANCache Manager. |
| Native Linux with host nginx | Set the app environment to the host cache root and nginx log root. | Grant the manager account read access. Prove the host nginx process and its active configuration write those files. | Restart LANCache Manager. |
| Containers with one log file per service | Add explicit `LanCache__DataSources__N__*` environment values to the Manager service. | Mount each cache root and the directory containing the per-service `*-access.log` files. Confirm the cache containers or host nginx configuration write those mounted paths. | Recreate the Manager container. |
| Monolithic container | Set one legacy datasource or one explicit datasource for the monolithic cache and log mounts. | Mount the monolithic cache and `access.log` directory. Confirm the monolithic container owns the writer process. | Recreate the Manager container. |
| Static or imported logs | Declare an explicit datasource for the imported cache and log roots. | Provide a repeatable copy, sync, or export job and verify a new source record arrives. A directory that only looks valid is not writer proof. | Restart a native manager or recreate its container. |
| Native Windows Manager with a live Docker log writer | Set datasource values in the native app environment or configuration. | Use host paths that receive the container volumes and confirm the running container writes those exact paths. The current native Windows implementation does not support destructive changes to logs held by that Docker writer. | Run the Manager in a Linux environment with the same cache and log mounts, or provide a static or copied log source. |

### Behavior and limitations

- **Applying changes:** native installations read app configuration and environment variables when the process starts. Compose installations read the service environment and volume definitions when the container is created, so changing the Compose file requires container recreation.
- **Read-only and destructive work:** log ingestion, status views, and other read-only operations remain separate from destructive log changes. Cache-only clearing also remains available when it does not rewrite logs.
- **Checks before a destructive action:** before any physical work, the action checks every eligible selected log target. Clearing all caches checks every enabled cache folder first; if one does not answer, nothing is cleared and the message names that folder. The settings `GET` is advisory: it does not lock files or signal writers.
- **Docker Desktop for Windows:** a live bind-mounted log can stay attached to the old file after the file is replaced. LANCache Manager cannot safely swap the file under that writer, so it refuses this combination. For log changes that rewrite the file, use one of these instead:
    - LANCache Manager on Linux with the same mounts.
    - A static log source that nothing is still writing to.
- **`Enabled=true`:** selects a datasource for current reads, scans, and file changes. An explicit list in which every entry is disabled has zero enabled datasources and does not create a default row.
- **`sourceCount`:** reports the number of log streams found inside that one datasource. It is not a datasource count.
- **Missing roots:** missing explicit or discovered roots stay unavailable. LANCache Manager does not create them or an `http` child to make an unavailable mount look empty. The legacy single-path mode can initialize its two configured roots during startup for compatibility. A later scan never recreates a missing root.
