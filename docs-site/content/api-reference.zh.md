# API 参考

本页适合为 LANCache Manager 编写脚本或把其他工具接入它的管理员，说明在哪里查找所有端点，以及脚本如何登录。Web 界面完全构建在同一套 HTTP API 之上，因此凡是能点击完成的操作都可以脚本化。

## 下载端点列表

[下载 api-reference.txt](api-reference.txt){ download }

该文件列出每个端点的请求方法、路径、认证要求、用途，以及请求和响应结构。文件开头给出端点总数和各分组的数量。该文件由运行中的应用生成，因此描述的是代码的实际行为，而不是设计意图。

## 交互式浏览

运行中的实例在 **`/scalar`** 提供交互式参考页面，端口即你所发布的端口。如果 compose 文件映射的是 `8081:80`，地址就是 `http://<主机>:8081/scalar`。每个端点都可以对你的实例发起真实调用。

`/scalar` 需要已登录的账户。如果已登录应用，页面会直接加载，这些调用也会沿用同一个会话，无需再填写任何内容；如果尚未登录，则会跳转到登录界面。

页面顶部的 API 密钥字段接受 API 密钥，密钥打开的正是这个参考页面及其背后的文档。该字段中灰色显示的内容只是占位示例，并非可用密钥。

原始 OpenAPI 文档位于 **`/openapi/v1.json`**，同样需要已登录的账户，可供 Postman、Insomnia 或代码生成器使用。

!!! warning "`/swagger` 与 `/scaler` 无法使用"

    本应用使用 Scalar，因此没有 Swagger UI，而 `/scaler` 是拼写错误。两者都不会报错：无法识别的路径会交给单页应用，于是你会看到仪表板，看起来就像文档消失了。请先检查拼写。

## 身份验证

脚本先登录一次，之后的每个请求都带上会话 Cookie。仅凭 API 密钥无法让脚本登录。

!!! warning "v1.10.6 起的变化：仅带 `X-Api-Key` 的请求在大多数路由上返回 `401`"
    v1.10.6 之前，带上 `X-Api-Key` 的请求会以管理员身份通过所有端点。升级后，仍只用该请求头轮询 `/api/cache` 或 `/api/dashboard/batch` 的脚本会收到 `401`。请改用下面的登录步骤。

### API 密钥仍然有效的位置

| 路由 | 密钥的传递方式 |
|---|---|
| `GET /scalar` 和 `GET /openapi/v1.json` | `X-Api-Key` 请求头 |
| `/metrics`（要求密钥时，即设置了 `Security__RequireAuthForMetrics=true` 或在应用中开启了该设置） | `X-Api-Key` 请求头或 `Authorization: Bearer <key>`。Prometheus 抓取端无需改动。 |
| `POST /api/setup/credentials`、`POST /api/setup/external` | `X-Api-Key` 请求头 |
| `POST /api/account-setup/first-admin`、`POST /api/account-setup/open-main-admin-recovery`、`POST /api/account-setup/recover-main-admin` | 请求体中的 `apiKey` 字段 |
| 其他所有路由 | 不接受，返回 `401` |

初始化和恢复调用保留密钥，因为它们必须在任何账户能登录之前就可用。

### 为什么密钥不再让脚本登录

- 密钥是整个实例共用的一个密钥，在创建或轮换时会出现在容器日志中。
- 只带密钥的请求不会留下会话，应用无法记录是谁发出的。
- 泄露的密钥无法单独从某个调用方收回。唯一的办法是重新生成，这会影响所有用户。
- 已登录的会话会列在**用户**页面中，并可以在那里用**撤销**单独结束。

### 从脚本登录 { #signing-in-from-a-script }

登录调用需要的内容取决于访问模式（见[访问与登录](sign-in.md)）：

| 访问模式 | `POST /api/auth/login` 的请求体 |
|---|---|
| **用户名和密码** | `username`、`password` |
| **API 密钥、用户名和密码** | `apiKey`、`username`、`password` |
| **无需身份验证** | 无需任何内容。不需要登录，登录关闭时也不存在任何账户。 |
| **API 密钥和单点登录** | 仅限主管理员的 `apiKey`、`username`、`password` |
| **单点登录** | 仅限主管理员的 `username`、`password` |

在两种单点登录模式下，只有主管理员的本地密码有效。其他账户会被拒绝，返回 `401`。

以 **API 密钥、用户名和密码** 模式为例：

1. 获取防伪令牌。登录会修改状态，因此也需要它。
2. 登录，并把 Cookie 保存到文件。
3. 之后的每个请求都带上这个 Cookie 文件。

```bash
# 1. 防伪令牌
curl -c jar.txt http://cache.lan:8080/api/auth/status

# 2. 登录。「用户名和密码」模式不传 apiKey。
curl -b jar.txt -c jar.txt -X POST http://cache.lan:8080/api/auth/login \
  -H 'Content-Type: application/json' \
  -H "X-Antiforgery-Token: $(awk '/LancacheManager.Antiforgery/ {print $7}' jar.txt)" \
  -d "{\"apiKey\":\"$LANCACHE_KEY\",\"username\":\"operator\",\"password\":\"$LANCACHE_PASSWORD\"}"

# 3. 用 Cookie 文件读取数据
curl -b jar.txt http://cache.lan:8080/api/dashboard/batch
```

把 `operator`、`$LANCACHE_KEY` 和 `$LANCACHE_PASSWORD` 换成在应用中创建的账户及其密码。最后一条命令会以 JSON 返回仪表板数据。

### 会修改数据的请求

读取只需要 Cookie 文件。`POST`、`PUT`、`PATCH` 和 `DELETE` 还需要防伪令牌：

1. 用同一个 Cookie 文件调用 `GET /api/auth/status`。
2. 取出它设置的 `LancacheManager.Antiforgery` Cookie 的值。
3. 把该值放在 `X-Antiforgery-Token` 请求头中发送。

令牌属于某一个会话，而登录会开始一个新会话。登录之后、第一个写请求之前，请重新获取令牌。

### 并发编辑

以下写路由接受可选的版本字段，防止两名管理员互相覆盖更改。不传该字段时会跳过检查，现有脚本可继续使用。

如果已保存的值自你传入的版本之后发生了变化，服务器不会保存，而是返回 `409 Conflict` 及较新的值：

| 资源 | 路由 | 传入的版本字段 | `409` 响应体 |
|---|---|---|---|
| 账户 | `PUT /api/accounts/{id}` | `expectedUpdatedAtUtc`（取自 `updatedAtUtc`；为空时取 `createdAtUtc`）和 `expectedFingerprint`（取自 `fingerprint`） | `error: "changed-elsewhere"`、`current` |
| 事件 | `PUT /api/events/{id}` | `expectedUpdatedAtUtc`（取自 `updatedAtUtc`；为空时取 `createdAtUtc`） | `error: "changed-elsewhere"`、`current` |
| 客户端分组 | `PUT /api/client-groups/{id}`、`PUT /api/client-groups/{id}/members` | `expectedUpdatedAtUtc`（取自 `updatedAtUtc`；为空时取 `createdAtUtc`） | `error: "client-group-changed"`、`currentGroup` |
| 服务自定义计划 | `PUT /api/system/schedules/{serviceKey}/customSchedule` | `expected`（`intervalHours`、`customSchedule`） | `error: "changed-elsewhere"`、`current` |
| 计划预填充计划 | `PUT /api/system/schedules/scheduledPrefill/services/{platform}/schedules/{scheduleId}` | `expected`（已保存的计划） | `error: "changed-elsewhere"`、`current` |
| 计划预填充时间 | `PUT /api/system/schedules/scheduledPrefill/services/{platform}/schedules/{scheduleId}/timing` | `expected`（`intervalHours`、`customSchedule`） | `error: "changed-elsewhere"`、`current` |
| 主题文件（TOML） | `POST /api/themes/upload` | `expectedVersion` 表单字段（取自 `GET /api/themes/{id}` 的 `X-Theme-Version` 响应头，或前一次上传返回的 `version`）；若主题文件名不是 `{id}.toml`，还需传入 `fileName` 表单字段（取自 `GET /api/themes`） | `error: "changed-elsewhere"`、`current`（`version`、`content`） |

- 在界面中，对话框会保持打开并显示较新的版本，并提供**恢复我的更改**以填回之前输入的内容。**管理 → 客户端**中的昵称没有该按钮：应用会载入较新的名称和描述，你需要重新输入更改。
- `POST /api/themes/upload` 也接受 `createOnly` 表单字段；设为 `true` 时，若同名主题已存在且内容不同则返回 `409`；若 ID 已被其他名称的主题占用，则分配一个空闲 ID，并在 `themeId` 中返回。若同时将 `keepId` 设为 `true`，ID 已被占用时则返回 `409`。不传 `createOnly` 和 `expectedVersion` 上传 TOML 文件会写入 `{id}.toml`，并覆盖该文件中的现有主题；若该 ID 已被其他名称的文件占用，则返回 `409`。
- `DELETE /api/themes/{id}` 只删除一个主题。TOML 主题和 JSON 主题可以使用相同的 ID：可用 `?format=toml` 或 `?format=json` 指定；未指定时先删除 TOML 主题。不传 `fileName` 时仅指 `{id}.toml` 或 `{id}.json`；若文件使用其他名称，请用 `?fileName=` 传入 `GET /api/themes` 返回的文件名。传入 `?expectedVersion=`（取自 `X-Theme-Version` 响应头）时只删除你读取过的版本：若主题在此之后发生了变化，则不会删除，并返回 `409`，响应中不含已保存的内容。
- `/api/user-preferences` 下的 `PUT` 和 `PATCH` 路由在 `selectedTheme` 指定的主题不存在时返回 `404`。
- 请求的用户名已被占用时，`PUT /api/accounts/{id}` 也会返回 `409`。

### 脚本可能遇到的错误响应

可下载的列表只列出请求成功时的响应。以下路由会按下表拒绝请求：

| 路由 | 状态码 | 出现条件 |
|---|---|---|
| `/api` 下的所有路由 | `503` | 启动时正在运行数据库升级（`code: "databaseUpgradeRunning"`），或升级失败（`code: "databaseUpgradeFailed"`，原因见 `stageKey`）。 |
| `GET /api/system/setup` | `503` | 无法读取已保存的数据库凭据（`stageKey: "errors.setup.credentialsUnreadable"`）。 |
| `PUT /api/system/schedules/{serviceKey}` | `400` | `intervalHours` 不是 `-1`（仅启动时运行）、`0`（禁用）或不超过 `8760` 的正数。 |
| `PUT /api/depots/rebuild/config/interval`、`PUT /api/epic/game-mappings/schedule/interval` | `400` | 间隔为负数或大于 `8760`。 |
| 同上两个路由 | `404` | 映射计划未在运行，因此间隔没有保存。 |
| `PATCH /api/logs/position`、`PATCH /api/logs/position/{datasourceName}` | `503` | 无法读取某个数据源的日志（`stageKey: "errors.logs.countFailed"`，名称见 `context.datasource`）。所有位置保持不变。 |
| `PUT /api/accounts/{id}` | `403` | 请求为你自己的账户设置新密码（`stageKey: "errors.accounts.ownPassword"`）。请改用 `POST /api/auth/password`，它会要求输入当前密码。 |
| `POST /api/{platform}-daemon/sessions/{sessionId}/login` | `400` | 缺少 `loginId` 或其值为空。每次登录都应发送一个新的 GUID。 |

预填充封禁没有结束日期，在你解除之前一直有效。封禁路由会忽略 `expiresAt` 字段。

### 获取密钥

```bash
docker exec lancache-manager cat /data/security/api_key.txt
```

- **管理 → 设置**中的**重新生成**会替换密钥，旧密钥立即失效。
- 完整密钥只在创建或轮换时出现在容器日志中，之后的启动只打印提示。
- 如果主管理员密码丢失，请在主机上重启容器，然后运行 `docker exec -it lancache-manager /scripts/reset-main-admin-password.sh`。见[密码恢复](password-recovery.md)。

!!! warning "重新生成密钥还会重置访问权限"

    - 所有会话都会结束，包括脚本正在使用的会话。
    - 已保存的 Steam、Xbox 和 Epic 登录以及已保存的 Steam Web API 密钥会被清除。
    - 登录开启时，其他所有用户账户都会被删除。主管理员保留其用户名和密码。使用独立账户登录的脚本需要重新创建该账户。

!!! note "无需会话即可应答的端点"

    部分端点必须在调用方尚无凭据时就能工作：登录、访客模式配置、首次运行初始化、密码恢复、主题、游戏封面图、版本横幅，以及容器健康检查。它们在下载的参考文件中标记为 **public**，其余端点标记为 **requires a signed-in session**。

## 各分组的内容

| 分组 | 涵盖内容 |
|---|---|
| Access | 登录、会话、账户、API 密钥、访客模式、用户级设置 |
| Cache and Games | 缓存内容、游戏与 depot 识别、损坏扫描、封面图 |
| Clients | 缓存客户端、客户端分组、主机名映射 |
| Downloads and Reporting | 下载历史、仪表板数据、统计、速度、事件、日志 |
| Prefill | Steam、Epic、Battle.net、Riot、Xbox 预填充守护进程及其计划任务 |
| System | 服务健康状况、指标、数据库维护、数据迁移、后台操作 |

## 几个可以先试试的调用

```bash
# 缓存大小与内容
curl -b jar.txt http://cache.lan:8080/api/cache

# 一次请求获取仪表板显示的全部内容
curl -b jar.txt http://cache.lan:8080/api/dashboard/batch

# 首次初始化状态，无需会话
curl http://cache.lan:8080/api/system/setup
```

预填充、缓存扫描和日志处理不会阻塞请求，而是立即返回操作 ID。可以轮询对应的状态端点，或订阅界面所使用的 SignalR hub。只带会话 Cookie 会被 hub 拒绝：每次连接前，请从 `GET /api/auth/hub-token` 读取 `token`，并通过 `X-Hub-Token` 请求头或地址中的 `access_token` 发送。

## 2.0 中将移除的内容 { #going-away-in-20 }

以下旧路由和字段目前仍然可用，将在 2.0.0 版本中一并移除。请在此之前更新使用它们的脚本。

| 旧名称 | 位置 | 替代方案 |
|---|---|---|
| `PUT /api/epic/game-mappings/schedule/interval` | 路由 | `PUT /api/system/schedules/epicMapping`，请求体带 `intervalHours` 字段 |
| `oidc` | `POST /api/auth/setup` 的请求体 | `login`，自定义服务的 `kind` 字段设为 `customOidc` |
| `oidcDisplayName` | `GET /api/auth/status` 的响应 | `loginServices` 中的 `displayName`（仅包含可用的服务） |
| `databaseError` | `GET /api/operations/{id}` 和 `GET /api/operations/runs` 的响应；实时消息 `LogProcessingComplete` 和 `OperationUpdated` | 无。错误记录在服务器日志中 |
| `databaseRecordsDeleted` | 实时消息 `LogRemovalComplete` | 无 |
| `servicesDetected` | 实时消息 `GameDetectionProgress` | `GameDetectionComplete` 中的 `totalServicesDetected` |
| `datasourcesCleared` | 实时消息 `CacheClearingComplete` | 清理成功时取 `context` 中的 `count`。应用重启后才结束的清理不发送 `context` |
| `reconnectAttempt`、`maxReconnectAttempts`、`processedMappings`、`mappingsApplied` | 实时消息 `DepotMappingProgress` 顶层字段 | `context` 中的同名字段 |
| `downloadsUpdated` | 实时消息 `DepotMappingComplete` | `context` 中的 `mappingsApplied` |

!!! note "API 不单独进行版本管理"

    端点会随功能增加，功能被替换时也会被移除。这里没有 `/v2`，也没有兼容性承诺，因此请固定所对接的镜像标签，并在升级后重新下载参考文件。

## 重新生成参考文件

面向维护者，在实例运行的前提下：

```bash
node docs-site/generate-api-reference.mjs --key "$LANCACHE_KEY" --url http://localhost:5000
```

该命令会重写 `docs-site/assets/api-reference.txt`。没有自动化流程会运行它，因此端点变化时需手动重新运行并提交结果。
