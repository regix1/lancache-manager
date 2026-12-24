# Unraid / 常见场景 { #recipes }

本页说明如何使用项目提供的 Docker 模板在 Unraid 上安装 LANCache Manager，适合在 Unraid Web 界面中管理容器的管理员。

其他场景请看对应指南：

- [多数据源](multiple-datasources.md)：拆分缓存或合并多台 LANCache 服务器。
- [反向代理](reverse-proxy.md)：在 LANCache Manager 前使用 nginx。
- [Prometheus 指标](prometheus-metrics.md)：抓取 `/metrics` 并运行示例查询。

## Unraid { #unraid }

仓库提供了 Docker 模板：[`unraid/lancache-manager.xml`](https://github.com/regix1/lancache-manager/blob/main/unraid/lancache-manager.xml)。它与 [`docker-compose.yml`](https://github.com/regix1/lancache-manager/blob/main/docker-compose.yml) 使用相同的路径和环境变量，并采用 Unraid 默认值 `PUID=99` / `PGID=100`（`nobody:users`）。

### 安装模板

1. 将 [`unraid/lancache-manager.xml`](https://github.com/regix1/lancache-manager/blob/main/unraid/lancache-manager.xml) 保存到 Unraid 服务器上的 `/boot/config/plugins/dockerMan/templates-user/`，或把[原始文件 URL](https://raw.githubusercontent.com/regix1/lancache-manager/main/unraid/lancache-manager.xml) 粘贴到 **Docker → Add Container → Template**。
2. 将 **LANCache Logs** 和 **LANCache Cache** 指向你的 LANCache 共享路径。
3. 若需要 nginx 日志 reopen，以及 Steam、Epic、Battle.net、Riot 和 Xbox 预填充，请保留 **Docker Socket** 挂载。
4. 当自动检测不可靠时，在 **Show more settings** 中将 **Prefill Cache Server IP** 设为 LANCache 的 HTTP IP（Battle.net 建议设置）。
5. 点击 **Apply** 创建并启动容器。
6. 读取 API 密钥，首次运行设置时需要输入它：

    ```bash
    docker exec lancache-manager cat /data/security/api_key.txt
    ```

    首次启动时，密钥也会打印在容器日志中。之后的重启只打印提示，请使用该文件。

7. 在 Unraid 的 **Docker** 标签页中点击容器图标，然后选择 **WebUI**。

LANCache Manager 会打开首次运行设置。请在其中选择用户的登录方式，然后完成**设置向导**。

### 说明

- 必需路径与变量与 Compose 快速开始一致：`/data`、`/logs`、`/cache`、`TZ`、`LanCache__LogPath`、`LanCache__CachePath`。
- 高级设置涵盖 PostgreSQL 模式、安全选项、五个预填充守护进程镜像、停滞超时、nginx 轮转计划，以及反向代理辅助项（`Security__KnownProxyNetworks`、`Security__ForceSecureCookies`）。`Security__ForceSecureCookies=true` [会阻止通过纯 HTTP 登录](reverse-proxy.md#before-you-start)。
- 主机直接运行的 nginx（裸机）需要 Extra Parameters `--pid=host`，以便管理器在删除后请求 nginx reopen 日志。不需要 root（`PUID=0`）。
- 完整变量说明见[配置参考](configuration-reference.md)。
