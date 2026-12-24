# 功能一览 { #screenshots }

本页展示 LANCache Manager 的主要界面及各自的用途，供想在安装前预览界面，或需要查找某项功能位置的管理员使用。所有截图均使用默认的深色主题。

### 仪表板

<div align="center" markdown>
<img alt="仪表板概览，显示节省的带宽、缓存命中率、服务分布和热门客户端" src="../../images/dashboard-overview.png" />

<em>仪表板——节省的带宽、命中率、服务分析和热门客户端，一屏尽览</em>
</div>

### 下载

<div align="center" markdown>
<img alt="下载页面标准视图，显示带缓存命中进度的按游戏下载卡片" src="../../images/downloads-normal.png" />

<em>下载——每个已缓存游戏的封面图、大小和按客户端的历史记录</em>
</div>

四种视图模式：**紧凑**、**卡片**、**标准**和**复古**。**命中**和**未命中**筛选以及按客户端筛选可以缩小列表范围。

### 客户端

<div align="center" markdown>
<img alt="客户端页面列出设备及各自的下载总量、缓存命中与未命中数、命中率" src="../../images/clients.png" />

<em>客户端——哪些设备在使用缓存，以及缓存为每个设备服务得如何</em>
</div>

想知道哪些设备下载量最大、它们的安装是否真正命中了缓存时，打开这个页面。

### 用户

<div align="center" markdown>
<img alt="用户页面显示会话和账户列表" src="../../images/users-sessions.png" />

<em>用户——会话、账户与访客访问</em>
</div>

该页面用一个列表显示会话和账户，并带有详情窗格：

- **创建账户**用于添加账户。
- **访客访问**可以发出限时的访客会话，并按平台授予**预填充**。
- **登录**设置用户如何登录。

**主管理员**账户及其会话仅对该账户自己可见。

### 事件

<div align="center" markdown>
<img alt="事件日历，显示已安排的一场 LAN 聚会活动" src="../../images/events.png" />

<em>事件——在日历上查看下载活动和 LAN 聚会</em>
</div>

把 LAN 聚会添加到日历上，即可按日期查看下载活动。

### 状态检查 { #status-check }

<div align="center" markdown>
<img alt="状态检查标签页，显示 DNS 解析结果与缓存域名验证" src="../../images/status-check.png" />

<em>状态检查——验证 DNS、缓存可达性和近期下载的路由情况</em>
</div>

无需打开终端，即可通过**管理 → 状态检查**检查你的 LANCache 是否正常工作。它会逐个域名检查：域名是否解析到你的缓存、缓存是否响应，以及近期下载是否经过了缓存。

<details markdown>
<summary><strong>"此设备"为什么无法确认缓存，以及如何解决</strong></summary>

这项探测由你的浏览器发起，而不是服务器，因此它反映的是你的客户端所看到的情况。它会请求 `http://lancache.steamcontent.com/lancache-heartbeat`，LANCache 节点会返回 `204`，并带上标明自身名称的 `X-LanCache-Processed-By` 响应头。

除非缓存主动开放，否则浏览器不允许页面跨源读取该响应头。当前的 `lancachenet/monolithic` 镜像多年来一直自带这项开放设置，所以正常情况下会得到明确结果。

如果用的是较旧的镜像或自定义的 nginx 配置，探测会退回为一次只能证明*有东西*响应、却无法得知*是什么*响应的请求。卡片会显示该结果，浏览器控制台会记录一条 CORS 错误。这不代表出现故障。**状态检查**的其他所有结果都来自服务端，不受影响。

要修复较旧或自定义的缓存，在其 nginx 配置中向 heartbeat 的 location 添加以下指令：

```nginx
location /lancache-heartbeat {
    add_header X-LanCache-Processed-By $hostname always;
    add_header Access-Control-Allow-Origin "*" always;
    add_header Access-Control-Expose-Headers "X-LanCache-Processed-By" always;
    return 204;
}
```

`Access-Control-Expose-Headers` 是最容易被遗漏的一行。缺少它时请求虽然成功，响应头依然无法读取，卡片仍会停在退回后的结果。这里使用 `*` 是安全的：该探测不发送 Cookie 或凭据，响应中也只包含节点名称。

有两点需要注意：

- 如果你通过 HTTPS 提供 LANCache Manager，浏览器会阻止这个明文 HTTP 探测，无论 CORS 如何配置，该卡片都无法工作。
- 任何不是带缓存响应头的 `204` 的响应（例如 `403`），都会得到同样的"无法确认"结果。

</details>

### 日志与缓存

<div align="center" markdown>
<img alt="日志与缓存管理页面，显示日志处理和缓存操作控件" src="../../images/management-logs-cache.png" />

<em>管理 → 日志与缓存：处理日志、管理磁盘缓存，并检测损坏或已淘汰的文件</em>
</div>

**损坏扫描。** 两种扫描，对应两类不同的问题：

| 扫描 | 检查内容 |
|---|---|
| 重复未命中 | 读取日志，找出磁盘上存在却反复未命中的文件。这通常意味着缓存副本已损坏。 |
| 结构性 | 打开缓存文件，检查 nginx 响应头、载荷偏移和记录的长度。只标记确凿的失败项。 |

结构性扫描有两种模式：

- **全面扫描**检查所有符合条件的文件，并重建基线。
- **增量扫描**只检查新增、变更或此前未解决的文件。

要移除扫描发现的文件，`/cache` 挂载不能带 `:ro`。移除重复未命中扫描发现的文件还会重写日志，因此 `/logs` 挂载也不能带 `:ro`。

以上是日常会用到的部分。展开下方内容，查看**管理**的其他标签页。

<details markdown>
<summary><strong>查看全部管理页面</strong></summary>

#### 设置

<div align="center" markdown>
<img alt="管理设置标签页，包含 API 认证、演示模式和显示偏好设置" src="../../images/management-settings.png" />

<em>设置——认证、演示模式和显示偏好设置。</em>
</div>

**演示模式**会用模拟数据填充界面，让你在还没有任何真实缓存历史时就能先试用 UI。

#### 集成

<div align="center" markdown>
<img alt="集成标签页，显示全部五个游戏平台的登录卡片和 Prometheus 端点面板" src="../../images/management-integrations.png" />

<em>集成——Steam、Epic 和 Xbox 的登录，无需账号的 Battle.net 和 Riot，以及 Prometheus 端点。</em>
</div>

#### 数据

<div align="center" markdown>
<img alt="数据标签页，显示数据导入和数据库管理" src="../../images/management-data.png" />

<em>数据——**数据导入**和**数据库管理**。</em>
</div>

#### 计划任务

<div align="center" markdown>
<img alt="计划任务标签页，显示每个后台服务的计划卡片" src="../../images/management-schedules-system.png" />

<em>计划任务：每个后台服务都有自己的运行间隔。映射行使用**立即运行**。页面底部的**计划预填充**卡片使用**全部运行**。</em>
</div>

#### 主题

<div align="center" markdown>
<img alt="主题图库，包含已安装主题、社区主题和自定义主题上传区域" src="../../images/management-theme.png" />

<em>主题——在已安装的主题间切换、导入社区主题，或上传你自己的主题。</em>
</div>

#### 客户端（昵称与规则）

<div align="center" markdown>
<img alt="管理客户端页面，左侧为客户端列表，右侧为所选客户端的窗格" src="../../images/management-client-aliases.png" />

<em>客户端：从列表中选择一个客户端，为它设置昵称和规则（**计入**、**仅统计**或**隐藏**）。**预填充流量**和**主机名查询**两行会打开各自的窗格。</em>
</div>

一个昵称可以覆盖多个 IP 地址。当一台机器双系统启动，或在有线与无线之间切换，因而会被识别为多个客户端时，可以使用此功能。

#### 预填充会话

<div align="center" markdown>
<img alt="预填充会话标签页，显示实时、持久和历史预填充容器会话" src="../../images/management-prefill-sessions.png" />

<em>预填充会话——查看实时和持久预填充容器，并回顾历史运行记录。</em>
</div>

</details>
