# 升级 { #upgrading }

本页说明如何把现有的 LANCache Manager Docker Compose 安装升级到更新的版本，并保留历史记录和设置，适合已有实例正在运行的管理员。

## 升级之前

!!! warning "从旧版 SQLite 构建升级"
    1.10.5 之后的版本不再导入旧的 SQLite 数据库，并且会在**首次启动时将其删除**。切换到 PostgreSQL 之前的所有下载记录会因此永久丢失。如果要保留这些历史记录，请不要执行下面的步骤，改为按[从旧版 SQLite 构建升级](#upgrade-from-sqlite)操作。

- **存储：** 内置模式下，数据库、API 密钥、主题、预填充状态和设置全部保存在 `/data` 数据卷中，因此请让 `/data` 保持持久化。外部模式下，请让 `/data` 和你的 PostgreSQL 存储都保持持久化。
- **更新说明：** 各版本的改动见 [Releases 页面](https://github.com/regix1/lancache-manager/releases)。

## 升级步骤 { #upgrade }

1. 拉取新镜像：

    ```bash
    docker compose pull
    ```

2. 重建容器：

    ```bash
    docker compose up -d
    ```

LANCache Manager 会以新版本启动。历史记录和设置都会保留，因为它们都不保存在容器中。

新版本的首次启动可能会执行数据库升级。升级期间，浏览器会显示**数据库升级**和**运行中**状态，并在完成后自动打开应用；升级期间容器保持健康。如果升级失败，页面会切换为**失败**，说明原因，并保持显示直到你重启容器；详情见容器日志。

## 镜像标签

| 标签 | 何时升级 |
|---|---|
| `latest` | 始终跟踪最新发布版本。 |
| 版本标签，例如 `1.10.4` | 在你修改标签之前一直停留在该版本。可用于精确控制升级时机。 |

## 检查更新

每个页面的页脚都会显示当前安装的版本，并在有新版本时添加链接：

| 镜像 | 页脚文字 | 更新链接 |
|---|---|---|
| `latest` | `LANCache 管理器 v<version>` | `有可用更新：v<version>`（链接到 GitHub 上的对应发布版本） |
| `dev` | `LANCache 管理器 dev · <commit>` | `有可用更新`（链接到 GitHub 上自当前提交以来的改动） |
| 自建镜像或分支镜像 | `LANCache 管理器 v<version>` | 无 |

对于 `latest` 和 `dev` 镜像，LANCache Manager 会在启动时检查 GitHub，之后每 6 小时检查一次；如果检查失败，则在 1 小时后重试。设置了 [`GitHubMappings__HttpsProxy`](configuration-reference.md#api-and-advanced) 时，检查请求会经由该代理发送。

## 从旧版 SQLite 构建升级 { #upgrade-from-sqlite }

要保留旧版 SQLite 构建的下载历史：

1. 把镜像标签设为 `1.10.5`。此时不要使用 `latest`，因为它会删除旧数据库。
2. 运行 `docker compose pull`，然后运行 `docker compose up -d`。导入会在首次启动时执行。
3. 打开**下载**页面，确认下载记录已存在。
4. 把标签改回 `latest` 或更新的版本，然后按[升级步骤](#upgrade)操作。

如果不需要这些历史记录，可以直接升级。应用会自动删除旧文件。

### 首次启动时删除的文件

1.10.5 之后的版本会删除以下文件：

| 路径 | 内容 | 是否记录在日志中 |
|---|---|---|
| `/data/db/LancacheManager.db` 及其 `-wal` 和 `-shm` 文件，更早的目录结构则为 `/data/LancacheManager.db` | 旧的 SQLite 数据库 | 是 |
| `/data/postgres-migration.complete` 和 `/data/postgresql/.migration_complete` | 旧导入留下的标记文件 | 否 |
| `/data/state/corruption-structural` | 旧的损坏扫描基线 | 是 |
