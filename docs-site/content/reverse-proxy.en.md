# Reverse Proxy { #nginx-reverse-proxy }

This page shows how to put nginx in front of LANCache Manager so that users open it over HTTPS. HTTPS is recommended for any installation that users reach from other machines.

### Before you start { #before-you-start }

Set these environment variables on LANCache Manager (see [Security](configuration-reference.md#security)), then recreate the container:

| Variable | Set it when | Effect |
|---|---|---|
| `Security__KnownProxyNetworks` | Always, unless LANCache Manager runs outside a container on the same machine as the proxy. Give the one address LANCache Manager sees the proxy at, for example `172.18.0.5/32`. [Find the proxy's address](#proxy-address) says how. | LANCache Manager trusts the proxy's forwarded headers. Client IPs are correct, the sign-in rate limit counts each client on its own, and requests that arrive over HTTPS get `Secure` cookies. |
| `Security__ForceSecureCookies=true` | Only when every user opens LANCache Manager over HTTPS. | Every cookie is marked `Secure` and every request is treated as HTTPS, even when the proxy is not in `Security__KnownProxyNetworks`. |

!!! warning "`Security__ForceSecureCookies=true` blocks sign-in over plain HTTP"

    A browser does not keep a `Secure` cookie from a plain HTTP address such as `http://<host>:8080`, so a user who opens that address can no longer sign in. Leave the setting at `false` while any user still uses the HTTP address.

    To undo a lockout, open LANCache Manager through the HTTPS address, or set the variable back to `false` and recreate the container.

The proxy must also pass the original `Host` header, as both configurations below do. Single sign-on callback URLs are built from it.

### Find the proxy's address { #proxy-address }

Any program that connects from an address in `Security__KnownProxyNetworks` can claim to be any client. Never enter a whole Docker range such as `172.16.0.0/12`, because every other container has an address in it.

**The proxy runs on the Docker host itself**

LANCache Manager sees the proxy at the gateway address of its Docker network, not at `127.0.0.1`.

1. Print the gateway address:

    ```bash
    docker inspect -f '{{range .NetworkSettings.Networks}}{{println .Gateway}}{{end}}' lancache-manager
    ```

2. Enter that address with `/32`, for example `Security__KnownProxyNetworks=172.18.0.1/32`.
3. Other clients of the published port can reach LANCache Manager from the same gateway address. Publish the port on the host's loopback address only, so that nothing but the proxy reaches it. Direct access from the local network, such as `http://<host>:8080`, ends with that:

    ```yaml
    ports:
      - "127.0.0.1:8080:80"
    ```

**The proxy runs in a container**

Use one of these two:

- **A fixed address (recommended).** Give the proxy a fixed address with `ipv4_address` on the Docker network it shares with LANCache Manager, and enter that address with `/32`, for example `Security__KnownProxyNetworks=172.18.0.5/32`. Users can still open LANCache Manager directly from the local network.
- **A network of their own, without an open port.** Put only the proxy and LANCache Manager on a Docker network of their own, and enter the subnet of that network. The subnet also holds the gateway address, and other clients of an open port can arrive from it. Remove `ports:` from LANCache Manager, or bind the port to `127.0.0.1` as shown above. Direct access from the local network ends with that.

**The proxy runs on another machine**

Enter the address of that machine with `/32`.

### Single origin (recommended)

Serve the UI and API from the same hostname. Cookies stay first-party, and no CORS configuration is needed.

1. Add this configuration to nginx. Replace `lancache.example.com` and the certificate paths with your own:

    ```nginx
    server {
      listen 443 ssl http2;
      server_name lancache.example.com;

      ssl_certificate     /etc/letsencrypt/live/lancache.example.com/fullchain.pem;
      ssl_certificate_key /etc/letsencrypt/live/lancache.example.com/privkey.pem;

      # Max request body size - raise it if large uploads (like database imports) fail with 413
      client_max_body_size 50m;

      location / {
        proxy_pass http://127.0.0.1:8080;
        proxy_http_version 1.1;
        proxy_set_header Host $host;
        proxy_set_header X-Real-IP $remote_addr;
        proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;
        proxy_set_header X-Forwarded-Proto $scheme;
        proxy_set_header X-Forwarded-Host $host;

        # SignalR (WebSockets)
        proxy_set_header Upgrade $http_upgrade;
        proxy_set_header Connection "upgrade";
        proxy_read_timeout 600s;  # Headroom for slow periods; SignalR's 10s keepalives normally keep the socket alive
      }
    }

    server {
      listen 80;
      server_name lancache.example.com;
      return 301 https://$host$request_uri;
    }
    ```

2. Test the configuration and reload nginx:

    ```bash
    sudo nginx -t && sudo nginx -s reload
    ```

`http://lancache.example.com` now redirects to `https://lancache.example.com`. Users stay signed in after a page reload, and live updates arrive without one.

### Separate API origin (only if you must)

Use this when the UI and API have to run on different hostnames.

1. Keep both hostnames under the same registrable domain, as in this example. LANCache Manager issues `SameSite=Lax` cookies, and a browser sends those only when the two hostnames share a site. An API on an entirely different domain cannot use cookie sign-in.
2. Build the UI with `VITE_API_URL=https://api.lancache.example.com`.
3. List the UI origin in `Security__AllowedOrigins` so CORS allows it with credentials.
4. Add this server block for the API hostname, then test and reload nginx as above:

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

        # SignalR (WebSockets)
        proxy_set_header Upgrade $http_upgrade;
        proxy_set_header Connection "upgrade";
        proxy_read_timeout 600s;  # Headroom for slow periods; SignalR's 10s keepalives normally keep the socket alive
      }
    }
    ```

The UI loads from its own hostname and sends its API requests and live-update connections to `https://api.lancache.example.com`.
