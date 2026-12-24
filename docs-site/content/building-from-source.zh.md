# 从源码构建 { #building-from-source }

本页说明如何从源码运行 LANCache Manager、运行 Rust 测试以及构建 Docker 镜像。适用于开发者和贡献者。要在缓存服务器上运行本应用，请改用[快速开始](quick-start.md)。

## 前提条件

| 工具 | 版本或设置 |
|---|---|
| .NET SDK | 10 |
| Node.js | 22 或更高版本 |
| Rust | 1.94 或更高版本 |
| PostgreSQL | 位于 `localhost:5432` 的服务器，数据库名、用户名和密码均为 `lancache` |
| PowerShell | 7 或更高版本（`pwsh`），仅 Linux 和 macOS 需要。API 构建时用它来构建 Rust 程序。 |

.NET、Node.js 和 Rust 的版本与 `Dockerfile` 一致。

## 运行应用

1. 克隆仓库：

    ```bash
    git clone https://github.com/regix1/lancache-manager.git
    cd lancache-manager
    ```

2. 构建 Rust 处理器：

    ```bash
    cd rust-processor
    cargo build --release
    ```

3. 在第二个终端中，从仓库根目录启动 API：

    ```bash
    cd Api/LancacheManager
    dotnet run
    ```

4. 在第三个终端中，从仓库根目录启动 Web 界面：

    ```bash
    cd Web
    npm install
    npm run dev
    ```

API 监听 `http://localhost:5000`。在 `http://localhost:3000` 打开 Web 界面，它会把请求转发给 API。

## 运行 Rust 测试

部分测试需要一个允许其创建临时 schema 的 PostgreSQL 服务器。在 `rust-processor/` 目录下，将 `LANCACHE_TEST_DATABASE_URL` 设置为该服务器并运行测试：

```bash
LANCACHE_TEST_DATABASE_URL=postgres://lancache:lancache@127.0.0.1:5432/lancache cargo test --no-fail-fast
```

未设置该变量时，部分数据库测试会被跳过。其他测试会改用 `DATABASE_URL`，如果该变量也未设置，则会失败。

## 构建多架构 Docker 镜像

你需要已配置多平台构建的 Docker Buildx，并已登录要推送到的镜像仓库。请把镜像名称替换为你自己仓库中的名称：

```bash
docker buildx build \
  --platform linux/amd64,linux/arm64 \
  -t ghcr.io/regix1/lancache-manager:latest \
  --push .
```
