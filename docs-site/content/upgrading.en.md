# Upgrading { #upgrading }

This page explains how to move an existing Docker Compose installation of LANCache Manager to a newer release and keep its history and settings. It is for admins of an installation that is already running.

## Before you upgrade

!!! warning "Coming from an old SQLite build"
    Releases after 1.10.5 no longer import the old SQLite database, and they **delete it on first start**. Every download recorded before the switch to PostgreSQL is then lost permanently. To keep that history, follow [Upgrade from an old SQLite build](#upgrade-from-sqlite) instead of the steps below.

- **Storage:** in embedded mode, the database, API key, themes, prefill state, and settings all live in the `/data` volume, so keep `/data` persistent. In external mode, keep both `/data` and your PostgreSQL storage persistent.
- **Release notes:** the [Releases page](https://github.com/regix1/lancache-manager/releases) lists what changed in each version.

## Upgrade

1. Pull the newer image:

    ```bash
    docker compose pull
    ```

2. Recreate the container:

    ```bash
    docker compose up -d
    ```

LANCache Manager starts on the new version. Your history and settings are kept, because none of them are stored in the container.

The first start on a new version can run a database upgrade. While it runs, the browser shows **Database upgrade** with the **Running** status and opens the app automatically when the upgrade finishes; the container stays healthy during the upgrade. If the upgrade fails, the page switches to **Failed**, states the reason, and stays up until you restart the container; the container log has the details.

## Image tags

| Tag | When it upgrades |
|---|---|
| `latest` | Always tracks the newest release. |
| A version tag, for example `1.10.4` | Stays on that version until you change the tag. Use it to control exactly when upgrades happen. |

## Checking for updates

The footer of every page shows the installed version and adds a link when a newer version is available:

| Image | Footer text | Update link |
|---|---|---|
| `latest` | `LANCache Manager v<version>` | `Update available: v<version>` (links to the release on GitHub) |
| `dev` | `LANCache Manager dev · <commit>` | `Update available` (links to the changes since your commit on GitHub) |
| Self-built or branch image | `LANCache Manager v<version>` | None |

For `latest` and `dev` images, LANCache Manager checks GitHub when it starts, then every 6 hours, or 1 hour after a failed check. When set, the check request uses [`GitHubMappings__HttpsProxy`](configuration-reference.md#api-and-advanced).

## Upgrade from an old SQLite build { #upgrade-from-sqlite }

To keep the download history of an old SQLite build:

1. Set the image tag to `1.10.5`. Do not use `latest` yet, because it deletes the old database.
2. Run `docker compose pull`, then `docker compose up -d`. The import runs on the first start.
3. Open the **Downloads** page and confirm that your downloads are there.
4. Set the tag back to `latest`, or to a newer version, and follow the steps in [Upgrade](#upgrade).

If you do not need that history, upgrade directly. The app removes the old files for you.

### Files removed on first start

Releases after 1.10.5 remove these files:

| Path | What it is | Named in the log |
|---|---|---|
| `/data/db/LancacheManager.db` with its `-wal` and `-shm` files, or `/data/LancacheManager.db` on much older layouts | The old SQLite database | Yes |
| `/data/postgres-migration.complete` and `/data/postgresql/.migration_complete` | Markers from the old import | No |
| `/data/state/corruption-structural` | Old corruption-scan baselines | Yes |
