# Building from Source { #building-from-source }

This page shows how to run LANCache Manager from source, run the Rust tests, and build a Docker image. It is for developers and contributors. To run the app on a cache server, use [Quick Start](quick-start.md) instead.

## Prerequisites

| Tool | Version or setting |
|---|---|
| .NET SDK | 10 |
| Node.js | 22 or newer |
| Rust | 1.94 or newer |
| PostgreSQL | A server on `localhost:5432`, with a database, user, and password that are all `lancache` |
| PowerShell | 7 or newer (`pwsh`), on Linux and macOS only. The API build uses it to build the Rust programs. |

The .NET, Node.js, and Rust versions match the `Dockerfile`.

## Run the app

1. Clone the repository:

    ```bash
    git clone https://github.com/regix1/lancache-manager.git
    cd lancache-manager
    ```

2. Build the Rust processor:

    ```bash
    cd rust-processor
    cargo build --release
    ```

3. In a second terminal, start the API from the repository root:

    ```bash
    cd Api/LancacheManager
    dotnet run
    ```

4. In a third terminal, start the web interface from the repository root:

    ```bash
    cd Web
    npm install
    npm run dev
    ```

The API listens on `http://localhost:5000`. Open the web interface at `http://localhost:3000`, which forwards its requests to the API.

## Run the Rust tests

Some tests need a PostgreSQL server where they can create temporary schemas. From `rust-processor/`, set `LANCACHE_TEST_DATABASE_URL` to that server and run the tests:

```bash
LANCACHE_TEST_DATABASE_URL=postgres://lancache:lancache@127.0.0.1:5432/lancache cargo test --no-fail-fast
```

Without that variable, some database tests are skipped. Others use `DATABASE_URL` instead, and fail if it is not set either.

## Build a multi-arch Docker image

You need Docker Buildx set up for multi-platform builds, and you must be signed in to the registry you push to. Replace the image name with one from your own registry:

```bash
docker buildx build \
  --platform linux/amd64,linux/arm64 \
  -t ghcr.io/regix1/lancache-manager:latest \
  --push .
```
