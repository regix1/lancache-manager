# 反向代理 { #nginx-reverse-proxy }

本页说明如何把 nginx 放在 LANCache Manager 前面，让用户通过 HTTPS 打开它。只要用户会从其他机器访问，就建议使用 HTTPS。

### 开始之前 { #before-you-start }

在 LANCache Manager 上设置以下环境变量（见[安全](configuration-reference.md#security)），然后重新创建容器：

| 变量 | 何时设置 | 作用 |
|---|---|---|
| `Security__KnownProxyNetworks` | 始终设置，除非代理从环回地址连接。填写代理所在网络的 CIDR，例如 Docker 桥接网络使用 `172.16.0.0/12`。 | LANCache Manager 会信任代理转发的请求头。客户端 IP 正确，登录速率限制按每个客户端单独计数，通过 HTTPS 到达的请求会得到 `Secure` Cookie。 |
| `Security__ForceSecureCookies=true` | 仅当所有用户都通过 HTTPS 打开 LANCache Manager 时。 | 每个 Cookie 都标记为 `Secure`，每个请求都被视为 HTTPS，即使代理不在 `Security__KnownProxyNetworks` 中也是如此。 |

!!! warning "`Security__ForceSecureCookies=true` 会阻止通过纯 HTTP 登录"

    浏览器不会保留来自纯 HTTP 地址（例如 `http://<主机>:8080`）的 `Secure` Cookie，因此打开该地址的用户将无法登录。只要还有用户使用 HTTP 地址，就请让该设置保持为 `false`。

    如果已无法登录，请通过 HTTPS 地址打开 LANCache Manager，或把该变量改回 `false` 并重新创建容器。

代理还必须传递原始的 `Host` 请求头，下面两份配置都已包含。单点登录的回调 URL 基于它生成。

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
