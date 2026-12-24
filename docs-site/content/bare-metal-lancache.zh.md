# 裸机版 LANCache { #bare-metal }

本页说明如何把 LANCache Manager 连接到 [zeropingheroes/lancache-bare-metal](https://github.com/zeropingheroes/lancache-bare-metal) 缓存，这种缓存的 nginx 直接在宿主机上运行，不使用 Docker。本页供已经在运行这种缓存的管理员使用。

裸机版 LANCache 的日志与容器安装不同：

- 它为每个服务写一个日志文件到 `/srv/lancache/logs/http/`：`steam-access.log`、`blizzard-access.log`、`epicgames-access.log`、`riot-access.log`、`windows-update-access.log` 和 `fallback-access.log`。
- 日志使用不带服务标签的 `http-detailed` 格式。

LANCache Manager 可直接读取这种布局。你只需挂载日志和缓存目录，无需改动 nginx 配置。

### 完整 Compose 示例 { #full-compose-example }

1. 将以下内容保存为 `docker-compose.yml`，并按你的宿主机调整 ID、时区和路径：

    ```yaml
    services:
      lancache-manager:
        image: ghcr.io/regix1/lancache-manager:latest
        container_name: lancache-manager
        restart: unless-stopped
        # 共享宿主机 PID 命名空间，管理器才能找到宿主机上的 nginx，
        # 并在删除或重写日志后要求它重新打开日志。
        pid: host
        # Docker 默认授予 CAP_KILL，镜像在切换到下面的非 root PUID 时会保留该能力。
        # 仅当部署使用 cap_drop 精简默认能力集时才需要取消注释。
        # cap_add:
        #   - KILL
        ports:
          - "8080:80"
        environment:
          - PUID=33          # 使用你常规的非 root ID，无需 root
          - PGID=33
          - TZ=America/Chicago
          - LanCache__LogPath=/logs
          - LanCache__CachePath=/cache
        volumes:
          - ./data:/data                       # 数据库、API 密钥、主题、预填充状态
          - /srv/lancache/logs/http:/logs:ro   # 裸机版按服务日志；去掉 :ro 可允许删除日志
          - /srv/lancache/data:/cache:ro       # 去掉 :ro 可允许清除缓存；移除游戏需要两者都不带 :ro
    ```

2. 启动容器：

    ```bash
    docker compose up -d
    ```

LANCache Manager 会检测到按服务日志布局，随后即可看到流量。

说明：

- **移除操作：** 移除游戏或服务会删除缓存文件并重写日志，因此 `/logs` 和 `/cache` 的挂载都不能带 `:ro`。
- **`docker run`：** 对应参数为 `--pid=host`，仅在使用了 `cap_drop` 后才需要 `--cap-add=KILL`。
- **上一级日志目录：** 挂载 `/srv/lancache/logs` 也可以，LANCache Manager 会自动找到其中的 `http/` 文件夹。
- **容器化 nginx 写裸机日志：** 如果 nginx 在容器中运行但写入按服务日志布局，请不要使用 `pid: host`，改为挂载 Docker 套接字（`/var/run/docker.sock:/var/run/docker.sock`）。

#### 为什么设置 `pid: host`

移除操作后，LANCache Manager 会重写日志文件。nginx 必须重新打开该文件，否则会继续写入已删除的 inode。

- 有了宿主机 PID 可见性和 `CAP_KILL`，LANCache Manager 会自动向宿主机 nginx 发送信号。
- 缺少它们时，移除操作仍会完成，但重新打开日志会报告为失败，以便你自行执行 `nginx -s reopen`。

### 日志轮转

LANCache Manager 不会截断或轮转裸机日志文件，它的定时任务只会要求 nginx 重新打开当前日志。请用宿主机的 `logrotate` 控制日志增长，并在规则中重新打开 nginx：

```text
postrotate
    nginx -s reopen
endscript
```

### 可用功能

对于裸机版缓存的五个服务，日志级和磁盘级功能全部可用：

- **监控：** 实时活动、仪表板、下载历史、客户端与服务统计、游戏识别（Steam depot、暴雪产品、Riot 域名）。
- **日志：** 按服务日志统计、日志删除、删除日志文件。
- **磁盘：** 按游戏和按服务删除缓存、重复未命中损坏扫描、淘汰跟踪、清除整个缓存。每次删除文件前都会先核对文件自身嵌入的缓存键。

**关于命中率：** 暴雪与 Windows 更新按你的安装所设的 `CACHE_SLICE_SIZE` 切片下载（默认 1 MiB，见[缓存切片大小](configuration-reference.md#cache-slice-size)），而 nginx 只记录第一个切片的缓存状态，因此这两个服务的命中率是近似值（字节数始终精确）。标准容器版同样分片，这并非裸机特有。

### 不可用的功能：Xbox

**裸机版缓存不支持 Xbox 预填充。** 它需要基于容器的 LANCache。

- 裸机版 LANCache 服务于五个服务（Steam、暴雪、Epic、Riot 和 Windows 更新）。它没有 Xbox Live 虚拟主机，因此从不写入 `xboxlive-access.log`。
- 确实到达缓存的 Xbox 流量会落入兜底的 `fallback-access.log`。LANCache Manager 从不导入该日志，因为其中的记录无法归属到某个服务。
- Xbox 预填充会话会运行到结束，但 Xbox 下载不会出现在仪表板、下载历史或服务统计中，磁盘功能也无法处理它写入的内容。

其他四个平台（Steam、Epic、Battle.net 和 Riot）都有各自的裸机日志，可以正常预填充。

### 备选方案：把裸机版切换到标准日志格式

你也可以修改裸机版 nginx 配置，改为写入容器风格的合并日志。请先阅读以下警告。

!!! warning "请勿在打过补丁的缓存上移除游戏或进行损坏扫描"
    - 使用合并日志时，LANCache Manager 会把该环境视为标准容器安装。磁盘上的文件仍使用裸机缓存键，因此移除游戏和损坏扫描会查找并不存在的文件。
    - 只要旧的按服务日志仍与合并日志并存，LANCache Manager 会拒绝这些功能。
    - **清除缓存**在任何情况下都可用。

**版本说明：** 记录 `$http_x_forwarded_for` 需要高于 v1.10.6 的 LANCache Manager 版本。v1.10.6 及更早版本会丢弃该字段有值的每一行日志。2026 年 9 月 29 日之前构建的 `:dev` 镜像虽然显示版本 1.10.7，也会丢弃这些行。

1. 在 `nginx.conf` 的 `http {}` 块中添加标准格式：

    ```nginx
    log_format cachelog '[$cacheidentifier] $remote_addr / $http_x_forwarded_for - - [$time_local] "$request" $status $body_bytes_sent "$http_referer" "$http_user_agent" "$upstream_cache_status" "$host" "$http_range"';
    ```

2. 在 `caches-available/` 下的每个站点文件中设置服务名，并用下面的共享指令替换站点原有的 `access_log` 指令（即写入该服务 `http-detailed` 日志的那一条），这样 nginx 的每个请求只会写入一个日志文件：

    ```nginx
    set $cacheidentifier steam;   # 各站点分别为 blizzard / epicgames / riot / wsus
    access_log /srv/lancache/logs/http/access.log cachelog;
    ```

3. 执行 `sudo nginx -s reload`（或 `systemctl reload nginx`）重新加载 nginx。
4. 按 [Compose 示例](#full-compose-example)挂载 `/srv/lancache/logs/http`。

此后 nginx 会把所有服务写入 `/srv/lancache/logs/http/access.log`，LANCache Manager 会将其作为标准合并日志读取。
