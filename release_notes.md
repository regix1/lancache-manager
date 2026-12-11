1.10.7 rebuilds the Users page, redesigns the Clients page, and adds single sign-on (Google, GitHub, Microsoft, Apple, or any OpenID Connect provider). It makes Cancel, prefill schedules, and notifications dependable, fixes the memory growth from issue #30, and lets prefill use up to 128 connections. **Update your prefill daemon images with LANCache Manager**, and read Action required if you run with sign-in off or script against the API.

## Action required

Pull and recreate as usual. Database migrations run at first start.

**Everyone using prefill:** update all five prefill daemon images (Steam, Epic, Xbox, Battle.net, Riot) with LANCache Manager. Older daemons send status words this version no longer reads, so a cancel ends as Failed. Connection counts above 30, the measured prefill address, and cached checks also require the new images. LANCache Manager recreates each idle persistent container once to apply the new connection limit and keeps its saved login (logged as "Container restarted to apply new settings"). No new environment variable is needed.

**If you run with sign-in off (Unauthenticated):** sign-in off now means no accounts. Switching to Unauthenticated in LANCache Manager deletes every account after a confirmation showing the count. Starting an already-set-up install in Unauthenticated mode deletes accounts with no confirmation. Turning sign-in back on starts the create-first-admin wizard.

**If you run LANCache on bare metal behind a reverse proxy:** replace each site's `access_log` line with the standard line in the bare-metal setup guide (do not add a second line). Update LANCache Manager first, since older versions drop lines with the forwarded field set.

**If you script against the API:**

1. `POST /api/auth/setup` drops `confirmAccountWipe`. Send `confirmedAccountCount` with the current account count, or it returns 409.
2. Operation and notification events rename `entity` to `target`, `blockedByEntity` to `blockedByTarget`, and add `scheduleKey` to identify the schedule. Queue replies keep `Status` and drop `Queued` and `AlreadyRunning`.
3. Status values use one fixed set: Queued, Running, Completed, Failed, Canceled, Canceling, Stalled, and Unknown. `cancelled` is now `Canceled`, prefill session `Error` is `Failed` and `Terminated` is `Canceled`, and daemons send `queued`, `running`, `completed`, and `failed` instead of `pending`, `started`, `success`, and `error`.
4. The schedule edit-session routes and `POST persistent/prefill` are gone.
5. Without a session, `/api/system/config` and `/api/system/setup` no longer return database details or folder paths.
6. The Steam game id field `gameAppId` is now `steamAppId` in every reply that carries it.
7. Named-game banners moved from `/api/game-images/name/{service}/{slug}/header` to `/api/game-images/key/{service}/{gameKey}/header`.
8. `POST` and `DELETE /api/events/{eventId}/downloads/{downloadId}` are gone; an event's downloads now come from its start and end dates.

**If you use the Unraid template:** guest session length and metrics sign-in settings now default to empty, using the built-in defaults (6 hours and `/metrics` open). Existing containers keep their saved values.

**If `Security__RequireAuthForMetrics` is set but empty:** `/metrics` now stays open (the documented default) instead of returning 500. Set it to `true` to require the API key.

**If your API key dates from before October 2025:** regenerate it. A copy of an old key sat in the project's public git history.

**Rolling back to 1.10.6 is not supported.** Several database changes cannot be undone:

- The account reset record cannot be removed.
- Rewritten values stay rewritten: status values stay `Canceled`, banners stay stored by game key, each Steam depot keeps one owner, and placeholder names such as "Steam App 570" stay replaced by game names.
- Deleted data does not return: event-download links, old per-client and per-service stats tables, and stored cache file paths.

Games on Disk and Services on Disk show old totals until game detection runs once.

## Highlights

- **Rebuilt Users page.** One searchable, filterable list with a detail pane, and Guest access and Sign-in pinned at the top. On phones, the list fills the screen and tapping an item opens its details. Session preferences are rows in the pane, and Guest access saves with one Save button that stays on screen.
- **Single sign-on and sign-in modes.** Sign in with Google, GitHub, Microsoft, Apple, or any OpenID Connect provider, including over plain HTTP and with self-signed certificates. Pick Password, API key and password, API key and OIDC, OIDC only, or Unauthenticated in LANCache Manager, or fix the mode with `Security__SignInMode`.
- **Cancel works on every job.** The first X cancels; a second X force-stops after confirmation. Stopping mid-run repairs cache data on the same card, even across restarts. Cards turn green when everything worked, amber when some did, and red on failure, naming what was left undone.
- **Scheduled prefill upgrades.** Run All starts every service at once, each with its own card and Cancel. Keep multiple named schedules per platform and reuse the active login. Daemons recover on their own when internet returns, and Steam signs back in from its saved login.
- **Rebuilt notifications.** One server-side run list removes duplicate and stuck cards. Jobs requested while another runs wait their turn instead of dropping, and the waiting card names what it waits for in your language.
- **Lower memory.** The dashboard no longer copies the entire Downloads table (issue #30). Downloads page on the server, and scans no longer hold every cached file path.
- **Prefill connections up to 128.** Connection counts set on the prefill page or in scheduled runs now reach the daemon, so 64 and 128 work on all five services (saved values above 128 load as 128). Running prefill cards show their count, such as "Connections: 38 (Auto)".
- **Auto follows download speed.** Auto starts at 30 total connections, adds connections while measured speed rises, and removes them when it stops rising. Concurrent Auto prefills share the total. Fixed-count prefills keep their setting, and Auto drops to 4 connections while fixed prefills fill the link.
- **Prefill traffic is always tracked.** LANCache Manager records the address LANCache logged for each prefill run (in host and bridge modes) and marks its traffic even without a rule. A rule saved later applies to those past runs too; with no rule, prefill counts as normal traffic (issue #41).
- **Redesigned Clients page.** One list shows every client (nicknames first, then unnamed addresses) marked Counted, Stats only, or Hidden. Each client's pane holds its nickname, description, addresses, and editable or removable stats rules, with Prefill traffic and Hostname lookup panes at the top. Select multiple unnamed addresses to group them under one nickname; the old nickname dialog is gone.
- **Cached and Update available checked on all five daemons.** Steam, Epic, Riot, Xbox, and Battle.net mark prefilled games Cached and outdated ones Update available. Games re-prefilled after eviction stay Cached, and estimated download sizes exclude games already prefilled at their current version, even in a new container.

## Also new

- **Fast or Thorough removal.** One setting covers every game and service, including Steam and Epic. Thorough (default) reads the whole cache and removes unlogged files; Fast uses logs only, and the app warns before you pick Fast.
- **One set of status words.** Every card, badge, and column uses Queued, Running, Completed, Failed, Canceled, Canceling, Stalled, or Unknown.
- **Prefill containers in the header.** The header warns when a container is reconnecting or needs sign-in, and shows a failure only after it stops answering.
- **Background removal counts.** Counts run in the background even while waiting their turn. When a kept count expires, the Remove dialog says so while keeping the figure and button.
- **Services on Disk**, a dashboard card beside Games on Disk so games, services, and unmapped space add up to the cache total.
- **Cache Settings**, a new card for auto or manual cache slice size, with mixed slice size detection.
- **Client exclusion rules choose what each rule hides**, including keeping prefill traffic out of stats and `/metrics`.
- **Combined Steam depot mapping sources.** GitHub, Full, and the new Hybrid mode add and correct mappings without deleting what another source found.
- **New prefill products:** World of Warcraft: Forever, Burning Crusade Anniversary, DOOM: The Dark Ages, and Teamfight Tactics as its own Riot product.
- **Schedule History** lists scheduled runs with search filters and shows why a run failed.
- **Clients behind a reverse proxy** are counted under their real address.
- **LANCache JSON logs** are supported alongside text logs.
- **Failed Xbox sign-ins say why:** no Xbox profile, region, age check, or child account.
- **Reset a forgotten main admin password** from the setup screen or with the bundled script.
- **Zoom the bandwidth chart** with Ctrl+scroll or a pinch.
- **Rebuilt theme creator and editor** with live preview and working undo.
- **Client hostnames** are looked up through more of your DNS servers.
- **Steam sign-in accepts a code or phone approval.** Every Steam sign-in window waits for Steam app approval and accepts a typed Steam Guard code.
- **Xbox sign-in closes on approval**, and its mapping card shows progress like Epic's.
- **End a stuck prefill.** Unresponsive daemons show "Reconnecting" with an End button. After about a minute without an answer, the run ends as Stalled and the container takes a new prefill.
- **Events follow their dates.** Events list every download within their start and end dates; editing dates updates Downloads badges and the event list without reloading. "Event Download Links" is removed from Clear data.
- **Fewer count badges.** Unused counts are gone, remaining counts sit after their label, and multi-select fields show their count first.
- **Proxy for depot-map downloads only.** Set `GitHubMappings__HttpsProxy` to proxy only GitHub depot-map downloads (PR #39); empty keeps the old behavior. See the configuration reference.

## Security

- **Guests and visitors without a session no longer see database or folder details.**
- **Users can change only their own account and sessions.**
- **Saved prefill logins are encrypted**, and guests cannot use them.
- The Steam Web API key cannot be read back once saved.
- Regenerating the API key clears saved Epic and Xbox sign-ins.

## Fixes

**Cache and removals**

- Evicted-content removal checks disk first, so stale flags no longer delete files or leave orphans.
- Removal confirm waits for the real file count, and removals reach files in linked cache folders.
- Steam full scans no longer wipe other services' game names.
- Cache scans wait while a download is writing instead of counting half-written files.
- Depots that showed as "Unknown Game" now show their names.
- Two Xbox editions sharing a title stay two games, each with its own size, banner, key, and Remove.
- Canceling a corruption Remove all stops before the next service.
- Removing a game mid-prefill no longer leaves a wrong Cached mark in the prefill picker.
- Cache clear in rsync mode no longer fails on its shared empty folder.

**Prefill and sign-in**

- Failed prefill runs show Failed with the reason instead of "already cached".
- Progress no longer sticks at 1%.
- Prefill speed is measured over a second so it stops jumping, and run status gets its own row.
- Riot runs appear on the Downloads page while running, not only after each bundle ends.
- The prefill picker shows Cached before the game list loads.
- Sign-in dialogs close on the server's answer, and expired codes say expired.
- Slow Docker at startup no longer removes containers or erases saved logins.
- Canceling an Xbox download answers quickly.
- One failed status read no longer leaves a running prefill on "Reconnecting" at 0 speed.
- A dropped connection during session start no longer shows "Failed to create session" over a working session or creates a second container.
- A depot mapping import blocked by another mapping write stops after 10 seconds and says so, instead of sitting at 35% and failing with a database error.

**Dashboard and pages**

- Pages recover after a dropped connection instead of staying stale until a reload.
- Banners update without a reload and fade in as they load.
- Database Management clears everything it lists, including the Xbox tables.
- One bad row no longer empties your operation history.
- The 24h/7d dashboard and date-filtered Downloads refresh after removals, eviction resets, and orphan removals.
- Prefill Sessions, Corruption, and Schedules history stop showing deleted rows after a database reset.
- Data reset progress names each table in your language.
- Failed or canceled first-run depot crawls show Retry instead of staying on "Building".

**Interface**

- Dark themes drop their shadows, and neutral buttons in light themes are visible before you hover.
- Buttons keep their size while saving, and dialogs no longer flicker.
- Server messages and sign-in errors are translated.
- Errors stay on screen until retry responds instead of vanishing on click.
- Late responses no longer mark an edited database connection or Steam Web API key as valid, and a late hostname lookup no longer erases a name you typed.
- Screen readers announce red error boxes.
- Phones no longer sign out at random.
- Touch scrolling no longer stops when your finger lands on a card.
- On short phone screens, dialog buttons stay on screen while content scrolls.
- The desktop dashboard shows five full Recent Downloads rows, with no empty box under the service list.
- The hit bar no longer draws over the size in Firefox and Safari.

**Full changelog:** https://github.com/regix1/lancache-manager/compare/v1.10.6...v1.10.7

Thanks for using LANCache Manager!
