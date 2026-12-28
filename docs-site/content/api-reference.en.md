# API Reference

This page is for administrators who script LANCache Manager or connect other tools to it. It shows where to find every endpoint and how a script signs in. The web UI runs entirely on the same HTTP API, so anything you can click, you can script.

## Download the endpoint list

[Download api-reference.txt](api-reference.txt){ download }

The file lists every endpoint with its method, path, auth requirement, purpose, and request and response shapes. The top of the file gives the number of endpoints, in total and per group. It is generated from the running app, so it matches the code rather than an intended design.

## Browse it interactively

A running instance serves an interactive reference at **`/scalar`**, on whatever port you published. If your compose file maps `8081:80`, that is `http://<host>:8081/scalar`. Each endpoint can call your instance for real.

`/scalar` requires a signed-in account. Signed in to the app already, it loads straight away, and those calls run on that same session, so there is nothing to fill in. If you are not signed in, it sends you to the sign-in screen.

The API key field at the top of the page takes the API key, which is what opens the reference and the document behind it. The grayed-out value in that field is placeholder text, not a working key.

The raw OpenAPI document is at **`/openapi/v1.json`**, and also requires a signed-in account. Point Postman, Insomnia, or a client generator at it.

!!! warning "`/swagger` and `/scaler` do not work"

    This app uses Scalar, so there is no Swagger UI, and `/scaler` is a misspelling. Neither errors: unrecognized paths go to the single-page app, so you land on the dashboard and it looks as though the docs vanished. Check the spelling first.

## Authenticating

Scripts sign in once and send the session cookie with every request after that. The API key on its own does not sign a script in.

!!! warning "Changed in v1.10.6: `X-Api-Key` alone returns `401` on most routes"
    Before v1.10.6, sending `X-Api-Key` signed a request in as an administrator on every endpoint. A script that still polls `/api/cache` or `/api/dashboard/batch` with only that header gets `401` after the upgrade. Switch it to the sign-in steps below.

### Where the API key still works

| Route | How the key is sent |
|---|---|
| `GET /scalar` and `GET /openapi/v1.json` | `X-Api-Key` header |
| `/metrics`, when it requires the key (`Security__RequireAuthForMetrics=true`, or the setting in the app) | `X-Api-Key` header or `Authorization: Bearer <key>`. Prometheus scrapers need no change. |
| `POST /api/setup/credentials`, `POST /api/setup/external` | `X-Api-Key` header |
| `POST /api/account-setup/first-admin`, `POST /api/account-setup/open-main-admin-recovery`, `POST /api/account-setup/recover-main-admin` | `apiKey` field in the request body |
| Every other route | Not accepted. The route answers `401`. |

The setup and recovery calls keep the key because they must work before any account can sign in.

### Why the key no longer signs scripts in

- The key is one shared secret for the whole install, and it appears in the container log when it is created or rotated.
- A request that carried only the key left no session, so the app had no record of who made it.
- A leaked key could not be taken back from one caller. The only fix was to regenerate it, which affects every user.
- A signed-in session is listed on the **Users** page and can be ended there on its own with **Revoke**.

### Signing in from a script

What the sign-in call needs depends on the access mode (see [Access and sign-in](sign-in.md)):

| Access mode | Body for `POST /api/auth/login` |
|---|---|
| **Username and password** | `username`, `password` |
| **API key, username and password** | `apiKey`, `username`, `password` |
| **Unauthenticated** | Nothing. No sign-in is needed, and no account exists while sign-in is off. |
| **API key and single sign-on** | `apiKey`, `username`, `password` of the primary administrator only |
| **Single sign-on** | `username`, `password` of the primary administrator only |

In the two single sign-on modes, only the primary administrator's local password works. Any other account is refused with `401`.

The steps, for **API key, username and password**:

1. Request an antiforgery token. Signing in changes state, so it needs one.
2. Sign in and save the cookies to a file.
3. Send that cookie file with every later request.

```bash
# 1. Antiforgery token
curl -c jar.txt http://cache.lan:8080/api/auth/status

# 2. Sign in. In Username and password mode, leave out apiKey.
curl -b jar.txt -c jar.txt -X POST http://cache.lan:8080/api/auth/login \
  -H 'Content-Type: application/json' \
  -H "X-Antiforgery-Token: $(awk '/LancacheManager.Antiforgery/ {print $7}' jar.txt)" \
  -d "{\"apiKey\":\"$LANCACHE_KEY\",\"username\":\"operator\",\"password\":\"$LANCACHE_PASSWORD\"}"

# 3. Read with the cookie file
curl -b jar.txt http://cache.lan:8080/api/dashboard/batch
```

Replace `operator`, `$LANCACHE_KEY`, and `$LANCACHE_PASSWORD` with an account created in the app and its password. The last command returns the dashboard data as JSON.

### Requests that change something

Reads need only the cookie file. `POST`, `PUT`, `PATCH`, and `DELETE` also need an antiforgery token:

1. Call `GET /api/auth/status` with the same cookie file.
2. Take the value of the `LancacheManager.Antiforgery` cookie it sets.
3. Send that value in an `X-Antiforgery-Token` header.

The token belongs to one session, and signing in starts a new session. Request a fresh token after you sign in, before the first write.

### Concurrent edits

These write routes accept an optional version field so two administrators do not overwrite each other. Omitting the field skips the check, so existing scripts keep working.

When the stored value changed since the version you sent, the server returns `409 Conflict` with the newer value instead of saving:

| Resource | Route | Version field to send | `409` body |
|---|---|---|---|
| Account | `PUT /api/accounts/{id}` | `expectedUpdatedAtUtc` (from `updatedAtUtc`, or `createdAtUtc` when null) and `expectedFingerprint` (from `fingerprint`) | `error: "changed-elsewhere"`, `current` |
| Event | `PUT /api/events/{id}` | `expectedUpdatedAtUtc` (from `updatedAtUtc`, or `createdAtUtc` when null) | `error: "changed-elsewhere"`, `current` |
| Client group | `PUT /api/client-groups/{id}`, `PUT /api/client-groups/{id}/members` | `expectedUpdatedAtUtc` (from `updatedAtUtc`, or `createdAtUtc` when null) | `error: "client-group-changed"`, `currentGroup` |
| Service custom schedule | `PUT /api/system/schedules/{serviceKey}/customSchedule` | `expected` (`intervalHours`, `customSchedule`) | `error: "changed-elsewhere"`, `current` |
| Scheduled prefill schedule | `PUT /api/system/schedules/scheduledPrefill/services/{platform}/schedules/{scheduleId}` | `expected` (the stored schedule) | `error: "changed-elsewhere"`, `current` |
| Scheduled prefill timing | `PUT /api/system/schedules/scheduledPrefill/services/{platform}/schedules/{scheduleId}/timing` | `expected` (`intervalHours`, `customSchedule`) | `error: "changed-elsewhere"`, `current` |
| Theme file (TOML) | `POST /api/themes/upload` | `expectedVersion` form field (from the `X-Theme-Version` header of `GET /api/themes/{id}`, or `version` from an earlier upload); for a theme whose file is not named `{id}.toml`, also the `fileName` form field (from `GET /api/themes`) | `error: "changed-elsewhere"`, `current` (`version`, `content`) |

- In the UI, the dialog stays open showing the newer version, with **Put my changes back** to restore what you typed. A nickname under **Management → Clients** has no such button: the app loads the newer name and description, and you enter your changes again.
- `POST /api/themes/upload` also accepts the `createOnly` form field; when `true`, a theme whose name exists with different content is refused with `409`, and a theme whose ID is taken by another name gets a free ID, returned as `themeId`. With `keepId` also `true`, a taken ID is refused instead. Uploading a TOML file without `createOnly` or `expectedVersion` writes `{id}.toml` and replaces the theme in that file; when a file with another name has that ID, it is refused with `409`.
- `DELETE /api/themes/{id}` deletes one theme. A TOML and a JSON theme can have the same ID: add `?format=toml` or `?format=json` to choose, otherwise the TOML theme is deleted first. Without `fileName` it means exactly `{id}.toml` or `{id}.json`; for a file with another name, add `?fileName=` with the name from `GET /api/themes`. Add `?expectedVersion=` (from the `X-Theme-Version` header) to delete only the version you read: when the theme was changed since, nothing is deleted and the server returns `409` without the stored text.
- The `PUT` and `PATCH` routes under `/api/user-preferences` answer `404` when `selectedTheme` names a theme that does not exist.
- `PUT /api/accounts/{id}` also returns `409` when the requested username is already taken.

### Error answers that scripts can meet

The downloadable list shows only the answers of successful requests. These routes refuse a request as follows:

| Route | Status | When |
|---|---|---|
| Every route under `/api` | `503` | A database upgrade runs at startup (`code: "databaseUpgradeRunning"`) or failed (`code: "databaseUpgradeFailed"`, with the reason in `stageKey`). |
| `GET /api/system/setup` | `503` | The saved database credentials cannot be read (`stageKey: "errors.setup.credentialsUnreadable"`). |
| `PUT /api/system/schedules/{serviceKey}` | `400` | `intervalHours` is not `-1` (startup only), `0` (disabled), or a positive number up to `8760`. |
| `PUT /api/depots/rebuild/config/interval`, `PUT /api/epic/game-mappings/schedule/interval` | `400` | The interval is negative or above `8760`. |
| The same two routes | `404` | The mapping schedule is not running, so the interval was not saved. |
| `PATCH /api/logs/position`, `PATCH /api/logs/position/{datasourceName}` | `503` | The logs of a datasource cannot be read (`stageKey: "errors.logs.countFailed"`, with the name in `context.datasource`). No position changes. |
| `PUT /api/accounts/{id}` | `403` | The request sets a new password on your own account (`stageKey: "errors.accounts.ownPassword"`). Use `POST /api/auth/password`, which asks for the current one. |
| `POST /api/{platform}-daemon/sessions/{sessionId}/login` | `400` | `loginId` is missing or empty. Send a new GUID for each sign-in. |

A prefill ban has no end date and lasts until you lift it. The ban routes ignore an `expiresAt` field.

### Getting the key

```bash
docker exec lancache-manager cat /data/security/api_key.txt
```

- **Regenerate** under **Management → Settings** replaces the key. The old key stops working at once.
- The full key appears in the container log only when it is created or rotated. Later starts print only a hint.
- If the primary administrator password is lost, restart the container and run `docker exec -it lancache-manager /scripts/reset-main-admin-password.sh` on the host. See [Password Recovery](password-recovery.md).

!!! warning "Regenerating the key also resets access"

    - Every session is ended, including the ones your scripts use.
    - The saved Steam, Xbox, and Epic sign-ins and the stored Steam Web API key are cleared.
    - When sign-in is on, every other user account is deleted. The primary administrator keeps its username and password. A script that signs in with its own account needs that account created again.

!!! note "The endpoints that answer without a session"

    Some endpoints have to work before a caller has credentials: signing in, guest-mode configuration, first-run setup, password recovery, themes, game artwork, the version banner, and the container health probe. They are marked **public** in the downloadable reference, and the rest are marked **requires a signed-in session**.

## What is in each group

| Group | What it covers |
|---|---|
| Access | Signing in, sessions, accounts, API keys, guest mode, per-user settings |
| Cache and Games | Cached content, game and depot identification, corruption scans, artwork |
| Clients | Cache clients, client groups, hostname mappings |
| Downloads and Reporting | Download history, dashboard figures, statistics, speeds, events, logs |
| Prefill | Steam, Epic, Battle.net, Riot and Xbox prefill daemons and their schedules |
| System | Service health, metrics, database maintenance, migrations, background operations |

## A few calls to start with

```bash
# Cache size and contents
curl -b jar.txt http://cache.lan:8080/api/cache

# Everything the dashboard shows, in one request
curl -b jar.txt http://cache.lan:8080/api/dashboard/batch

# First-run setup state, no session needed
curl http://cache.lan:8080/api/system/setup
```

Prefills, cache scans and log processing return an operation id immediately instead of blocking. Poll the matching status endpoint, or subscribe to the SignalR hubs the UI uses. A hub refuses the session cookie alone: before each connection, read `token` from `GET /api/auth/hub-token` and send it in the `X-Hub-Token` header, or as `access_token` in the address.

## Going away in 2.0

This route and these fields still work today and will be removed together in version 2.0.0. Update scripts that use them before upgrading.

| Old | Where | Use instead |
|---|---|---|
| `PUT /api/epic/game-mappings/schedule/interval` | Route | `PUT /api/system/schedules/epicMapping` with `intervalHours` |
| `oidc` | Body of `POST /api/auth/setup` | `login`, with `kind` set to `customOidc` for a custom service |
| `oidcDisplayName` | Answer of `GET /api/auth/status` | `displayName` in `loginServices` (holds only services that can be used) |
| `databaseError` | Answers of `GET /api/operations/{id}` and `GET /api/operations/runs`; live messages `LogProcessingComplete` and `OperationUpdated` | None. The server log has the error |
| `databaseRecordsDeleted` | Live message `LogRemovalComplete` | None |
| `servicesDetected` | Live message `GameDetectionProgress` | `totalServicesDetected` in `GameDetectionComplete` |
| `datasourcesCleared` | Live message `CacheClearingComplete` | `count` in `context` when the clear succeeded. A clear that ends after a restart of the app sends no `context` |
| `reconnectAttempt`, `maxReconnectAttempts`, `processedMappings`, `mappingsApplied` | Live message `DepotMappingProgress`, top level | The same names in `context` |
| `downloadsUpdated` | Live message `DepotMappingComplete` | `mappingsApplied` in `context` |

!!! note "The API is not separately versioned"

    Endpoints get added, and removed when a feature is replaced. There is no `/v2` and no compatibility promise, so pin the image tag you script against and re-download the reference after an upgrade.

## Regenerating the reference

For maintainers, with an instance running:

```bash
node docs-site/generate-api-reference.mjs --key "$LANCACHE_KEY" --url http://localhost:5000
```

That rewrites `docs-site/assets/api-reference.txt`. Nothing runs it automatically, so re-run it whenever endpoints change and commit the result.
