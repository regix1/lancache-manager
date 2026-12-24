# LANCache Manager

LANCache Manager 是 [LANCache](https://lancache.net/) 的 Web 界面，适合希望在浏览器而不是终端中监控和管理缓存服务器的管理员。本页列出应用的功能，以及应先阅读哪篇指南。

**仪表板**提供实时视图：**节省带宽**、**缓存命中率**、**热门客户端**和**服务分析**。**下载**页面列出每个已缓存的游戏，包括封面图、大小和各客户端的下载历史。应用默认提供 Prometheus 指标，其中包括按游戏统计的带宽和命中率。

应用也可以直接操作缓存：

- 在活动前手动或按计划预填充 Steam、Epic、Battle.net、Riot 和 Xbox 游戏。
- 使用**日志处理**、**清除缓存**和**损坏检测与移除**维护缓存。
- 使用**状态检查**查找问题原因。

!!! important "请始终拉取 `latest` 标签"

    GitHub 的软件包页面会突出显示 `:dev`，因为开发版构建发布更频繁，但 `:dev` 仅供测试使用，随时可能出问题。

    ```bash
    docker pull ghcr.io/regix1/lancache-manager:latest
    ```

## 从这里开始

| 你想要 | 阅读 |
|---|---|
| 快速运行起来 | [快速开始](quick-start.md) |
| 选择用户的登录方式 | [访问与登录](sign-in.md) |
| 从旧版本升级 | [升级](upgrading.md) |
| 了解每个页面的功能 | [功能一览](what-you-get.md) |
| 在活动前预填充游戏 | [预填充](prefill.md) |
| 对接非 Docker 缓存 | [裸机版 LANCache](bare-metal-lancache.md) |
| 在 Unraid 上部署 | [Unraid / 常见场景](recipes.md) |
| 拆分或合并缓存服务器 | [多数据源](multiple-datasources.md) |
| 调整设置与环境变量 | [配置参考](configuration-reference.md) |
| 排查无法正常工作的问题 | [故障排除](troubleshooting.md) |
