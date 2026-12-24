# 密码恢复 { #password-recovery }

忘记**主管理员**密码时，请使用此流程。你需要能在运行 LANCache Manager 的机器上使用命令行。

!!! danger "不要删除恢复文件"

    不要通过删除数据库或 `/data/security/api_key.txt` 来恢复密码。删除 API 密钥只会创建一个新的安装密钥，不会重置任何账户密码。

重置操作会：

- 保留账户、设置、下载记录和数据库；
- 只修改主管理员的密码；
- 注销该账户的所有现有会话；
- 清除因多次登录失败造成的锁定。

此流程不能重置其他账户。

如果重启后正在执行数据库升级，恢复脚本会等待它完成；如果升级失败，脚本会退出并提示你在浏览器中打开 LANCache Manager 查看原因。

## Docker Compose { #docker-compose }

每次容器启动时，LANCache Manager 都会把恢复脚本放入持久化数据目录。主机只需要 Docker；`curl`、`jq` 以及应用对外映射的端口都由容器内部处理。API 密钥不会出现在命令中。

使用项目提供的 Compose 文件时，从下面两种用法中选一种。两种用法都会重启容器。

### 在浏览器中完成

1. 运行脚本。它会打开恢复窗口，该窗口在重启一小时后关闭：

    ```bash
    ./data/scripts/reset-main-admin-password.sh
    ```

2. 在浏览器中打开 LANCache Manager。此时会显示设置屏幕。
3. 输入主管理员的**用户名**、新的**密码**、**确认密码**和 **API 密钥**。
4. 点击**保存密码**。

新密码随即保存，此浏览器会以主管理员身份登录。

### 在命令行中完成

1. 把新密码放入 shell 变量。在 Bash 中，以下命令读取密码时不会显示它，也不会写入历史记录。输入密码后按回车键：

    ```bash
    read -rs NEW_PASSWORD
    ```

2. 运行脚本，用主管理员的用户名替换 `admin`，并通过管道传入密码：

    ```bash
    printf %s "$NEW_PASSWORD" | ./data/scripts/reset-main-admin-password.sh --username admin --password-stdin
    ```

脚本会打印 `Password reset. Sign in with the new password.`，表示密码已重置，可以用新密码登录。

密码不能作为命令行参数，因为命令行会进入 shell 历史记录，并且可以从进程列表中看到。

### 密码规则 { #password-rules }

新密码必须：

- 长度为 12 到 256 个字符；
- 至少使用以下四类字符中的三类：小写字母、大写字母、数字和其他字符；
- 不能与用户名相同。

## 容器使用了其他名称

默认容器名称是 `lancache-manager`。如果名称不同，请传入实际名称。

浏览器用法：

```bash
./data/scripts/reset-main-admin-password.sh --container my-lancache-manager
```

命令行用法：

```bash
printf %s "$NEW_PASSWORD" | ./data/scripts/reset-main-admin-password.sh --container my-lancache-manager --username admin --password-stdin
```

## Unraid 或自定义数据路径

1. 打开主机终端，找到容器配置中映射到 `/data` 的主机目录。
2. 用以下任一用法运行其 `scripts` 子目录中的脚本。

    浏览器用法：

    ```bash
    /映射到/data的路径/scripts/reset-main-admin-password.sh
    ```

    命令行用法：

    ```bash
    printf %s "$NEW_PASSWORD" | /映射到/data的路径/scripts/reset-main-admin-password.sh --username admin --password-stdin
    ```

如果容器名称不是 `lancache-manager`，请在任一用法中添加 `--container NAME`。

## 找不到脚本

当前版本的容器镜像启动时才会安装脚本。

1. 拉取镜像并重新创建容器。这不会删除 `/data` 挂载中的数据：

    ```bash
    docker compose pull
    docker compose up -d
    ```

2. 使用 [Docker Compose](#docker-compose) 一节中的任一用法。

### `/data` 使用 Docker 命名卷

命名卷没有可以运行脚本的主机目录，请在容器内运行脚本。

1. 重启容器：

    ```bash
    docker restart lancache-manager
    ```

2. 用以下任一用法运行已安装的脚本。

    浏览器用法，使用 `-it`：

    ```bash
    docker exec -it lancache-manager /data/scripts/reset-main-admin-password.sh
    ```

    命令行用法，密码通过管道传入，因此使用不带 TTY 的 `-i`：

    ```bash
    printf %s "$NEW_PASSWORD" | docker exec -i lancache-manager /data/scripts/reset-main-admin-password.sh --username admin --password-stdin
    ```

## 裸机或源码安装

此方式要求该机器已安装 `curl` 和 `jq`。

1. 将项目提供的 `scripts/reset-main-admin-password.sh` 放入数据目录的 `scripts` 文件夹。
2. 重启 LANCache Manager。重启会开始一小时的恢复窗口，但不会自动显示恢复界面。
3. 用以下任一用法运行脚本。如果应用监听其他地址，请修改 URL。

    浏览器用法：

    ```bash
    /数据目录/scripts/reset-main-admin-password.sh --local --url http://127.0.0.1:8080
    ```

    命令行用法：

    ```bash
    printf %s "$NEW_PASSWORD" | /数据目录/scripts/reset-main-admin-password.sh --local --url http://127.0.0.1:8080 --username admin --password-stdin
    ```

## 仅用单点登录的所有者 { #single-sign-on-owner }

当所有者只通过单点登录登录、没有本地密码时使用，例如环境变量中的登录已回退到 **API 密钥、用户名和密码**。所有者的用户名由服务商的签发者和账户 ID 生成，以 `oidc-` 开头。

1. 用任意 PostgreSQL 客户端从应用的 PostgreSQL 数据库中读取用户名。应用创建该账户时不会在日志中记录它，无法登录的所有者也没有能显示它的界面：

    ```sql
    SELECT "Username" FROM "UserAccounts" WHERE "IsMainAdmin";
    ```

2. 按上面与你的安装方式对应的一节操作，并使用这个以 `oidc-` 开头的用户名。两种用法都接受它。
3. 用该用户名和新密码登录。

所有者现在拥有本地密码。在 `Oidc` 和 `ApiKeyOidc` 模式下，该密码可用于 `POST /api/auth/login`，见[从脚本登录](api-reference.md#signing-in-from-a-script)。

如需用自己的工具设置密码，请先不带用户名运行脚本以打开恢复窗口，然后调用 `POST /api/account-setup/recover-main-admin`，在 JSON 请求体中传入 `username`、新的 `password` 和 `apiKey`。

## 处理重置失败

| 响应 | 原因 | 处理方法 |
|---|---|---|
| `401` 或 `apiKeyRequired` | 数据目录中的 API 密钥未能通过验证。 | 确认脚本位于正在运行的应用所使用的同一个数据目录中。 |
| `403` 或 `recoveryWindowClosed` | 一小时的恢复窗口已关闭。 | 再次运行主机上的脚本以重启容器。裸机安装应先重启应用，再使用 `--local`。 |
| `404` 或 `mainAdminNotFound` | 该用户名不属于主管理员。 | 输入主管理员的用户名。此恢复流程不能重置其他账户。 |
| `400` | 用户名或密码不符合[密码规则](#password-rules)。 | 查看响应内容，其中会说明未满足哪条规则。 |
| `429` | 同一地址发送了过多恢复请求。 | 等待一分钟后重试。 |
