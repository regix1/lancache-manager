<a id="docker-compose"></a>

# 快速开始 { #quick-start }

本指南介绍如何使用 Docker Compose 安装 LANCache Manager 并完成首次运行设置，适合已经运行 LANCache 服务器、但尚未安装 LANCache Manager 的管理员。

## 前提条件

- 一套正在运行的 LANCache，其日志和缓存可从这台主机读取。
- 安装了 Compose 插件（`docker compose`）的 Docker。

## 安装

1. 创建 `docker-compose.yml` 文件，并按你的主机修改主机路径、`PUID`、`PGID` 和 `TZ`。默认镜像自带 PostgreSQL，所以这一份文件就是全部安装内容：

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
          - /var/run/docker.sock:/var/run/docker.sock  # 可选：用于预填充和日志轮转
        environment:
          - PUID=33
          - PGID=33
          - TZ=America/Chicago
          - LanCache__LogPath=/logs/access.log
          - LanCache__CachePath=/cache
    ```

2. 启动容器前先检查挂载：

    - **缓存路径：** `LanCache__CachePath` 必须指向*直接包含*哈希缓存文件夹（`00`、`1a`……`ff`）的目录。标准的整体式（monolithic）LANCache 会把它们嵌套在下一层。如果你的挂载目录下只显示一个 `cache/` 文件夹，请改用 `LanCache__CachePath=/cache/cache`。详见[故障排除](troubleshooting.md#troubleshooting)。
    - **写入权限：** 要从 UI 清除缓存，请去掉 `/cache` 挂载上的 `:ro`。移除游戏或服务、移除已淘汰的数据，以及移除重复未命中扫描发现的文件，还会重写日志，因此也要去掉 `/logs` 挂载上的 `:ro`。
    - **Docker 套接字：** 只有预填充和 nginx 日志轮转需要它。未挂载时，应用会隐藏**预填充**标签页。

3. 启动容器：

    ```bash
    docker compose up -d
    ```

## 完成首次运行设置

1. 从容器内部读取 API 密钥：

    ```bash
    docker exec lancache-manager cat /data/security/api_key.txt
    ```

    首次启动时，密钥也会打印在容器日志中。之后的重启只打印提示，请使用该文件。

2. 打开 `http://localhost:8080`。如果浏览器运行在其他设备上，请把 `localhost` 换成 Docker 主机的地址。
3. 选择用户的登录方式，然后输入 API 密钥。各模式的说明见[访问与登录](sign-in.md)。
4. 完成**设置向导**：

    | 步骤 | 作用 |
    |---|---|
    | **数据库设置** | 设置 PostgreSQL 凭据。 |
    | **管理员账户** | 创建你用于登录的账户。仅当登录模式使用用户名和密码时才会显示。 |
    | **权限检查** | 检查挂载的权限。 |
    | **导入历史数据** | 从外部数据库导入下载历史。如果没有先前安装留下的数据库，请跳过此步骤。如果你的日志中仍有相同的下载，也请跳过此步骤，先处理日志，然后在**管理 → 数据**中导入。 |
    | **平台设置** | 配置 Steam depot 映射，并可选择登录 Epic 和 Xbox。 |
    | **日志处理** | 处理已有的缓存日志，让下载记录显示游戏名称和封面图。 |

    从**权限检查**开始，只要没有操作正在运行，就可以返回上一步。

向导完成后会打开**仪表板**。**下载**页面会列出在已处理日志中找到的游戏。

## 之后重复执行设置任务

**设置向导**只运行一次。以下任务可以随时重复执行：

| 任务 | 位置 |
|---|---|
| 重新导入日志历史 | **管理 → 日志与缓存**：在**日志处理**卡片上打开**操作**菜单，选择**全部处理**。 |
| 刷新 Steam depot 映射 | **管理 → 计划任务**：在 **Steam 游戏映射**上点击**立即运行**。 |

## 使用 docker run 测试

`docker run` 的数据卷挂载需要绝对主机路径。像 `./data` 这样的相对路径只在 Compose 中有效。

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
