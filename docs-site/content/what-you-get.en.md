# What You Get { #screenshots }

This page shows the main screens of LANCache Manager and what each one does. It is for admins who want a preview before installing, or who need to find where a feature lives. All screenshots use the default dark theme.

### Dashboard

<div align="center" markdown>
<img alt="Dashboard overview with bandwidth saved, cache hit ratio, service breakdown, and top clients" src="../images/dashboard-overview.png" />

<em>Dashboard - bandwidth saved, hit ratio, service analytics, and top clients in one view</em>
</div>

### Downloads

<div align="center" markdown>
<img alt="Downloads Normal view showing per-game download cards with cache-hit progress" src="../images/downloads-normal.png" />

<em>Downloads - every cached game with cover art, sizes, and per-client history</em>
</div>

Four view modes: **Compact**, **Card**, **Normal**, and **Retro**. **Hit** and **Miss**, and the client filter, narrow the list.

### Clients

<div align="center" markdown>
<img alt="Clients page listing devices with per-device download totals, cache hits and misses, and hit rate" src="../images/clients.png" />

<em>Clients - which devices use the cache, and how well it serves each one</em>
</div>

Open it when you want to know which machines pull the most and whether their installs hit the cache.

### Users

<div align="center" markdown>
<img alt="Users page showing the list of sessions and accounts" src="../images/users-sessions.png" />

<em>Users - sessions, accounts and guest access</em>
</div>

The page has one list of sessions and accounts with a detail pane:

- **Create account** adds an account.
- **Guest access** hands out time-limited guest sessions and can grant **Prefill** per platform.
- **Sign-in** sets how users sign in.

The **Primary admin** account and its sessions are visible only to that account.

### Events

<div align="center" markdown>
<img alt="Events calendar with a LAN party event scheduled" src="../images/events.png" />

<em>Events - download activity and LAN events on a calendar</em>
</div>

Add LAN parties to the calendar to see download activity by date.

### Status Check { #status-check }

<div align="center" markdown>
<img alt="Status Check tab showing DNS resolution results and cache-domain verification" src="../images/status-check.png" />

<em>Status Check - verify DNS, cache reachability, and recent download routing</em>
</div>

Without opening a terminal, you can use **Management → Status Check** to check whether your LANCache is working. For each domain, it checks that the name resolves to your cache, that the cache answers, and that recent downloads went through it.

<details markdown>
<summary><strong>Why "This device" cannot confirm the cache, and how to fix it</strong></summary>

Your browser runs this probe, not the server, so it reports what your client sees. It requests `http://lancache.steamcontent.com/lancache-heartbeat`, and a LANCache node answers `204` with an `X-LanCache-Processed-By` header naming itself.

Browsers do not let a page read that header across origins unless the cache opts in. Current `lancachenet/monolithic` images have shipped that opt-in for years, so a definitive answer is the normal case.

On an older image or a custom nginx configuration, the card falls back to a request that proves *something* answered but not *what*. The card reports that result, and the browser console logs a CORS error. Nothing is broken. Every other **Status Check** result comes from the server and is unaffected.

To fix an older or custom cache, add these directives to the heartbeat location in its nginx configuration:

```nginx
location /lancache-heartbeat {
    add_header X-LanCache-Processed-By $hostname always;
    add_header Access-Control-Allow-Origin "*" always;
    add_header Access-Control-Expose-Headers "X-LanCache-Processed-By" always;
    return 204;
}
```

`Access-Control-Expose-Headers` is the line most often missed. Without it, the request succeeds but the header stays unreadable, so the card keeps the fallback result. `*` is safe here because the probe sends no cookies or credentials, and the response carries only the node name.

Two caveats:

- If you serve LANCache Manager over HTTPS, the browser blocks the plain HTTP probe, and the card cannot work whatever the CORS setup.
- Any answer that is not a `204` with the cache header, such as a `403`, gives the same "cannot confirm" result.

</details>

### Logs & Cache

<div align="center" markdown>
<img alt="Logs and Cache management showing log processing and cache operation controls" src="../images/management-logs-cache.png" />

<em>Management → Logs & Cache - process logs, manage the disk cache, and detect corrupted or evicted files</em>
</div>

**Corruption scanning.** Two scans, for two different problems:

| Scan | What it checks |
|---|---|
| Repeated-miss | Reads your logs for files that are on disk but keep missing. That usually means the cached copy is bad. |
| Structural | Opens the cache files and checks nginx headers, payload offsets, and recorded lengths. It flags only proven failures. |

The structural scan has two modes:

- **Full Scan** checks every eligible file and rebuilds the baseline.
- **Incremental Scan** checks only new, changed, or previously unresolved files.

To remove anything a scan finds, mount `/cache` without `:ro`. Removing what the repeated-miss scan finds also rewrites the logs, so mount `/logs` without `:ro` too.

The sections above cover daily use. Expand the section below to see the other **Management** tabs.

<details markdown>
<summary><strong>See every Management page</strong></summary>

#### Settings

<div align="center" markdown>
<img alt="Management Settings tab with API authentication, demo mode, and display preferences" src="../images/management-settings.png" />

<em>Settings - authentication, demo mode, and display preferences.</em>
</div>

**Demo Mode** fills the interface with simulated data, so you can try the UI out before you have any real cache history.

#### Integrations

<div align="center" markdown>
<img alt="Integrations tab showing sign-in cards for all five game platforms and the Prometheus endpoint panel" src="../images/management-integrations.png" />

<em>Integrations - Steam, Epic, and Xbox sign-in, Battle.net and Riot (no account), and the Prometheus endpoint.</em>
</div>

#### Data

<div align="center" markdown>
<img alt="Data tab showing Data Import and Database Management" src="../images/management-data.png" />

<em>Data - **Data Import** and **Database Management**.</em>
</div>

#### Schedules

<div align="center" markdown>
<img alt="Schedules tab showing per-service rows" src="../images/management-schedules-system.png" />

<em>Schedules - every background service on its own interval, with **Run Now** on each mapping row. The **Scheduled Prefill** card at the bottom uses **Run all**.</em>
</div>

#### Theme

<div align="center" markdown>
<img alt="Theme gallery with installed themes, community themes, and a custom theme upload area" src="../images/management-theme.png" />

<em>Theme - switch between installed themes, import community themes, or upload your own.</em>
</div>

#### Clients (nicknames and rules)

<div align="center" markdown>
<img alt="Management Clients page with the client list on the left and the selected client's pane on the right" src="../images/management-client-aliases.png" />

<em>Clients - pick a client from the list to give it a nickname and set its rules (**Count**, **Stats only**, or **Hidden**). The **Prefill traffic** and **Hostname lookup** rows open their own panes.</em>
</div>

One nickname can cover several IP addresses. Use this when a machine dual-boots or moves between wired and wireless, and would otherwise show up as separate clients.

#### Prefill Sessions

<div align="center" markdown>
<img alt="Prefill Sessions tab showing live, persistent, and past prefill container sessions" src="../images/management-prefill-sessions.png" />

<em>Prefill Sessions - watch live and persistent prefill containers and review past runs.</em>
</div>

</details>
