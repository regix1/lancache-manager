# 反向代理 { #nginx-reverse-proxy }

本页说明如何把 nginx 放在 LANCache Manager 前面，让用户通过 HTTPS 打开它。只要用户会从其他机器访问，就建议使用 HTTPS。

### 开始之前 { #before-you-start }

在 LANCache Manager 上设置以下环境变量（见[安全](configuration-reference.md#security)），然后重新创建容器：

| 变量 | 何时设置 | 作用 |
|---|---|---|
| `Security__KnownProxyNetworks` | 始终设置，除非 LANCache Manager 不在容器中运行，并且与代理在同一台机器上。填写 LANCache Manager 所看到的代理的单个地址，例如 `172.18.0.5/32`。获取方法见[确定代理的地址](#proxy-address)。 | LANCache Manager 会信任代理转发的请求头。客户端 IP 正确，登录速率限制按每个客户端单独计数，通过 HTTPS 到达的请求会得到 `Secure` Cookie。 |
| `Security__ForceSecureCookies=true` | 仅当所有用户都通过 HTTPS 打开 LANCache Manager 时。 | 每个 Cookie 都标记为 `Secure`，每个请求都被视为 HTTPS，即使代理不在 `Security__KnownProxyNetworks` 中也是如此。 |

!!! warning "`Security__ForceSecureCookies=true` 会阻止通过纯 HTTP 登录"

    浏览器不会保留来自纯 HTTP 地址（例如 `http://<主机>:8080`）的 `Secure` Cookie，因此打开该地址的用户将无法登录。只要还有用户使用 HTTP 地址，就请让该设置保持为 `false`。

    如果已无法登录，请通过 HTTPS 地址打开 LANCache Manager，或把该变量改回 `false` 并重新创建容器。

代理还必须传递原始的 `Host` 请求头，下面两份配置都已包含。单点登录的回调 URL 基于它生成。

### 确定代理的地址 { #proxy-address }

任何从 `Security__KnownProxyNetworks` 中的地址连接的程序，都可以冒充任意客户端。不要填写整个 Docker 地址段（例如 `172.16.0.0/12`），因为其他所有容器的地址都在其中。

**代理直接运行在 Docker 主机上**

LANCache Manager 看到的代理地址是其 Docker 网络的网关地址，而不是 `127.0.0.1`。

1. 显示网关地址：

    ```bash
    docker inspect -f '{{range .NetworkSettings.Networks}}{{println .Gateway}}{{end}}' lancache-manager
    ```

2. 填写该地址并加上 `/32`，例如 `Security__KnownProxyNetworks=172.18.0.1/32`。
3. 对外映射端口的其他客户端也可能从同一个网关地址到达 LANCache Manager。请只在主机的环回地址上映射端口，这样只有代理能访问它。此后将无法再从本地网络直接访问（例如 `http://<主机>:8080`）：

    ```yaml
    ports:
      - "127.0.0.1:8080:80"
    ```

**代理运行在容器中**

从下面两种做法中选一种：

- **固定地址（推荐）。** 在代理与 LANCache Manager 共用的 Docker 网络中，用 `ipv4_address` 为代理指定固定地址，并填写该地址加 `/32`，例如 `Security__KnownProxyNetworks=172.18.0.5/32`。用户仍可从本地网络直接打开 LANCache Manager。
- **单独的网络，且不开放端口。** 让代理和 LANCache Manager 单独使用一个 Docker 网络，并填写该网络的子网。该子网也包含网关地址，而开放端口的其他客户端可能从网关地址到达。请从 LANCache Manager 中删除 `ports:`，或像上面那样把端口绑定到 `127.0.0.1`。此后将无法再从本地网络直接访问。

**代理运行在另一台机器上**

填写该机器的地址并加上 `/32`。

### 单一来源（推荐）

从同一个主机名同时提供 UI 和 API。Cookie 保持第一方，也无需配置 CORS。

1. 把以下配置添加到 nginx，并将 `lancache.example.com` 和证书路径换成你自己的：

    ```nginx
    server {
      listen 443 ssl http2;
      server_name lancache.example.com;

      ssl_certificate     /etc/letsencrypt/live/lancache.example.com/fullchain.pem;
      ssl_certificate_key /etc/letsencrypt/live/lancache.example.com/privkey.pem;

      # 请求体大小上限：如果大文件上传（比如数据库导入）返回 413，就调高此值
      client_max_body_size 50m;

      location / {
        proxy_pass http://127.0.0.1:8080;
        proxy_http_version 1.1;
        proxy_set_header Host $host;
        proxy_set_header X-Real-IP $remote_addr;
        proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;
        proxy_set_header X-Forwarded-Proto $scheme;
        proxy_set_header X-Forwarded-Host $host;

        # SignalR（WebSocket）
        proxy_set_header Upgrade $http_upgrade;
        proxy_set_header Connection "upgrade";
        proxy_read_timeout 600s;  # 为缓慢时段留出余量；SignalR 每 10 秒的保活消息通常足以让连接保持存活
      }
    }

    server {
      listen 80;
      server_name lancache.example.com;
      return 301 https://$host$request_uri;
    }
    ```

2. 测试配置并重新加载 nginx：

    ```bash
    sudo nginx -t && sudo nginx -s reload
    ```

此后 `http://lancache.example.com` 会重定向到 `https://lancache.example.com`。刷新页面后用户仍保持登录，实时更新无需刷新即可显示。

### 分离的 API 来源（仅在必要时使用）

当 UI 和 API 必须位于不同的主机名时使用此方式。

1. 让两个主机名保持在同一个可注册域名之下（如本例所示）。LANCache Manager 签发的是 `SameSite=Lax` Cookie，浏览器只在两个主机名同属一个站点时才会发送这类 Cookie。API 位于完全不同的域名时，无法使用 Cookie 登录。
2. 用 `VITE_API_URL=https://api.lancache.example.com` 构建 UI。
3. 把 UI 来源加入 `Security__AllowedOrigins`，让 CORS 允许它携带凭据。
4. 为 API 主机名添加以下 server 块，然后按上面的方法测试并重新加载 nginx：

    ```nginx
    server {
      listen 443 ssl http2;
      server_name api.lancache.example.com;

      ssl_certificate     /etc/letsencrypt/live/api.lancache.example.com/fullchain.pem;
      ssl_certificate_key /etc/letsencrypt/live/api.lancache.example.com/privkey.pem;

      location / {
        proxy_pass http://127.0.0.1:8080;
        proxy_http_version 1.1;
        proxy_set_header Host $host;
        proxy_set_header X-Real-IP $remote_addr;
        proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;
        proxy_set_header X-Forwarded-Proto $scheme;
        proxy_set_header X-Forwarded-Host $host;

        # SignalR（WebSocket）
        proxy_set_header Upgrade $http_upgrade;
        proxy_set_header Connection "upgrade";
        proxy_read_timeout 600s;  # 为缓慢时段留出余量；SignalR 每 10 秒的保活消息通常足以让连接保持存活
      }
    }
    ```

UI 从自己的主机名加载，并把 API 请求和实时更新连接发送到 `https://api.lancache.example.com`。
