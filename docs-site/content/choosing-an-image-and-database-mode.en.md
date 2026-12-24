<a id="image-variants"></a>

# Choosing an Image and Database Mode { #database-mode }

Use this page to choose between embedded and external PostgreSQL, and the image tag that goes with it. It is for admins who are setting up LANCache Manager or connecting it to their own PostgreSQL server.

This is one decision, not two: **where does PostgreSQL run?** LANCache Manager keeps its database (download history, stats, game data) in PostgreSQL, and the image tag follows from your answer.

| Mode | What it means | Image tag |
|------|---------------|-----------|
| **Embedded** (default) | PostgreSQL 17 runs *inside* the LANCache Manager container over a Unix socket. One container, nothing extra to configure. | `:latest` |
| **External** | You run PostgreSQL yourself: a sidecar container, a remote host, or a managed service (RDS, Azure DB, Cloud SQL). You upgrade the database separately from the app. | `:latest` works, or `:latest-slim` (~150 MB smaller, drops the unused embedded PostgreSQL). Requires `POSTGRES_MODE=external`. |

The same pairing applies to every tag family the CI publishes (all multi-arch, amd64 + arm64):

| Tag | What it is |
|-----|------------|
| `latest` / `latest-slim` | Latest release. Recommended. |
| `1.2.0` / `1.2.0-slim` | Version-pinned releases. Pin one if you want explicit control over upgrades. |
| `release` / `release-slim` | Alias of `latest`. |
| `dev` / `dev-slim` | Latest dev build. For testing only; it can break at any time. |

```bash
# Full - default, supports both embedded and external Postgres
docker pull ghcr.io/regix1/lancache-manager:latest

# Slim - external Postgres only
docker pull ghcr.io/regix1/lancache-manager:latest-slim
```

### Example 1: Embedded (default)

1. Start from the [Quick Start](quick-start.md#quick-start) Compose file. It has one container and no sidecar.
2. Optionally, add a database password:

    ```yaml
        environment:
          # ...everything from Quick Start, plus:
          - POSTGRES_PASSWORD=your-secure-password
    ```

3. Run `docker compose up -d`.

LANCache Manager starts its embedded PostgreSQL and keeps the data under `/data`. If `POSTGRES_PASSWORD` is unset, the first-run UI prompts for a password.

### Example 2: External (sidecar PostgreSQL)

In this example, `lancache-manager` connects over TCP to a second service, `lancache-db`.

1. Save this file as `docker-compose.yml`. `POSTGRES_PASSWORD` must match between the two services.

    ```yaml
    services:
      lancache-manager:
        image: ghcr.io/regix1/lancache-manager:latest-slim
        container_name: lancache-manager
        restart: unless-stopped
        ports:
          - "8080:80"
        volumes:
          - ./data:/data
          - /mnt/lancache/logs:/logs:ro
          - /mnt/lancache/cache:/cache:ro
          - /var/run/docker.sock:/var/run/docker.sock
        environment:
          - PUID=33
          - PGID=33
          - TZ=America/Chicago
          - LanCache__LogPath=/logs/access.log
          - LanCache__CachePath=/cache
          - POSTGRES_MODE=external
          - POSTGRES_HOST=lancache-db
          - POSTGRES_PORT=5432
          - POSTGRES_DB=lancache
          - POSTGRES_USER=lancache
          - POSTGRES_PASSWORD=change-this-password
        depends_on:
          - lancache-db

      lancache-db:
        image: postgres:17-alpine
        container_name: lancache-db
        restart: unless-stopped
        environment:
          - POSTGRES_USER=lancache
          - POSTGRES_PASSWORD=change-this-password
          - POSTGRES_DB=lancache
        volumes:
          - postgres_data:/var/lib/postgresql/data

    volumes:
      postgres_data:
    ```

2. Start both containers:

    ```bash
    docker compose up -d
    ```

`lancache-manager` connects to `lancache-db` on port 5432 and creates its database schema.

### Use a remote or managed PostgreSQL server

Start from Example 2, then change it:

1. Set `POSTGRES_HOST` to the server's hostname or IP address.
2. Remove the `lancache-db` service, the `depends_on` block, and the `postgres_data` volume.
3. Check that the database user has the [rights it needs](#database-user-rights).
4. Run `docker compose up -d`.

### Database user rights (external mode) { #database-user-rights }

The database user must own the database or hold `CREATE` on it.

- The schema installs the `citext` extension. PostgreSQL allows that only for a role with `CREATE` on the database itself.
- `CREATE` on schema `public` is not enough, even though it is the grant most admins reach for after PostgreSQL 15 stopped granting it by default.
- Example 2 already meets this. The `postgres` image makes `POSTGRES_USER` the owner of `POSTGRES_DB`.

On a server where you did not create the role, grant it:

```sql
GRANT CREATE ON DATABASE lancache TO lancache;
```

No superuser is needed, because `citext` has been a trusted extension since PostgreSQL 13. If you cannot change your own role's rights, a database administrator can install the extension for you instead. The app's role then needs nothing extra:

```sql
CREATE EXTENSION IF NOT EXISTS citext;
```

Some managed services allow-list which extensions may be installed. On Azure Database for PostgreSQL flexible server, add `citext` to the `azure.extensions` server parameter first. Until then, neither statement above works, whatever the role's rights are.

If the rights are wrong, the app does not start, and no warning page appears:

- Database setup runs before the web server opens a port, so the process stops there.
- Docker's restart policy restarts it into the same failure.
- The browser shows a refused connection instead of a setup page.
- The log shows `Database initialization failed`, followed by `permission denied to create extension "citext"`.

### Set external credentials in the UI

If you set `POSTGRES_MODE=external` without a host and password, the app starts in setup-only mode and shows a database form.

1. Enter the connection details in the form and submit it. The app saves them to `/data/config/postgres-credentials.json`.
2. Restart the container. The new connection takes effect only after the restart.

### Switch from embedded to external PostgreSQL

Existing data does not move on its own. Dump and restore it by hand before you switch: see [Migrate Embedded to External PostgreSQL](https://github.com/regix1/lancache-manager/blob/main/docs/external-postgres-migration.md).
