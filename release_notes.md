1.10.7 rebuilds the Users page, adds single sign-on (Google, GitHub, Microsoft, Apple or any OpenID Connect provider), and makes Cancel, prefill schedules and notifications dependable. It also fixes the memory growth from issue #30, lets prefill use up to 128 connections, and redesigns the Clients page. **Update your prefill daemon images together with the manager**, and read Action required if you run with sign-in off or script against the API.

## Action required

Pull and recreate as usual. Database migrations run at first start.

**Everyone using prefill:** update all five prefill daemon images (Steam, Epic, Xbox, Battle.net, Riot) at the same time as the manager. Older daemons send status words this version no longer reads, so a cancel would end as a failure. Connection counts above 30, the measured prefill address and the cached checks also need the new images. The manager recreates each idle persistent container once to apply the new connection limit, and keeps its saved login; the log reads "Container restarted to apply new settings". No environment variable needs to be added.

**If you run with sign-in off (Unauthenticated):** sign-in off now means no accounts. Switching to Unauthenticated in the app deletes every account, after a confirm that shows how many. An install that has finished setup and starts in Unauthenticated mode also deletes its accounts, with no confirm. Turning sign-in back on starts the create-first-admin wizard.

**If you run LANCache on bare metal behind a reverse proxy:** replace each site's `access_log` line with the standard line in the bare-metal setup guide. Do not add a second line. Update the manager first, because older versions drop lines with the forwarded field filled in.

**If you script against the API:**

1. `POST /api/auth/setup` no longer takes `confirmAccountWipe`. Send `confirmedAccountCount` with the current number of accounts, or the call answers 409.
2. On operation and notification events, `entity` is now `target`, `blockedByEntity` is now `blockedByTarget`, and the new `scheduleKey` field identifies the schedule. Queue replies keep `Status` and drop `Queued` and `AlreadyRunning`.
3. Status values use the American spelling: `cancelled` is now `Canceled`.
4. The schedule edit-session routes and `POST persistent/prefill` are gone.
5. Without a session, `/api/system/config` and `/api/system/setup` no longer return database details or folder paths.
6. The Steam game id field `gameAppId` is now `steamAppId`, in every reply that carries it.
7. Banners for named games moved from `/api/game-images/name/{service}/{slug}/header` to `/api/game-images/key/{service}/{gameKey}/header`.
8. `POST` and `DELETE /api/events/{eventId}/downloads/{downloadId}` are gone. An event's downloads now come from its start and end dates.

**If you use the Unraid template:** the guest session length and metrics sign-in settings now default to empty, which means the built-in defaults (6 hours, and `/metrics` open). Existing containers keep their saved values.

**If `Security__RequireAuthForMetrics` is set but empty:** `/metrics` used to answer 500. It is now open, the documented default. Set it to `true` to require the API key.

**If your API key dates from before October 2025:** regenerate it. A copy of an old key sat in the project's public git history.

**Rolling back to 1.10.6 is not supported.** Some of this release's database changes cannot be undone:

- The account reset record refuses to be removed.
- Rewritten values stay rewritten. Status values stay `Canceled`, banners stay stored by game key, each Steam depot keeps one owner, and placeholder names such as "Steam App 570" stay replaced by game names.
- Deleted data does not come back. That covers the links between events and downloads, the old per-client and per-service stats tables, and the stored cache file paths.

Games on Disk and Services on Disk show their old totals until game detection runs once.

## Highlights

- **A rebuilt Users page.** One list with search and a filter, and one detail pane for whatever you pick. Guest access and Sign-in are pinned at the top. On a phone the list is the screen and a tap opens the details. Session preferences are rows in the pane, and Guest access saves with one Save button that stays on screen.
- **Single sign-on and sign-in modes.** Sign in with Google, GitHub, Microsoft, Apple or any OpenID Connect provider. It works over plain HTTP and with self-signed certificates. Pick Password, API key and password, API key and OIDC, OIDC only, or Unauthenticated in the app, or fix the mode with `Security__SignInMode`.
- **Cancel works on every job.** The first X cancels and a second X force-stops after a confirm. A job stopped partway repairs its cache data on the same card, and the repair finishes even across a restart. Cards turn green when everything worked, amber when some of it did, and red when it failed, and they name what was left undone.
- **Scheduled prefill grew up.** Run All starts every service at once, each with its own card and Cancel. Keep several named schedules per platform, and let them reuse the login that is already connected. Daemons recover by themselves when the internet comes back, and Steam signs in again from the saved login.
- **Notifications rebuilt.** The server keeps one list of runs, so duplicate and stuck cards are gone. Jobs asked for while something else is busy wait their turn instead of being dropped. The waiting card names what it is waiting for, in your language.
- **Lower memory.** The dashboard no longer keeps copies of the whole Downloads table (issue #30). Downloads now page on the server, and scans no longer hold every cached file path.
- **Prefill connections up to 128.** The connection count you pick on the prefill page or in a scheduled run now reaches the daemon, so 64 and 128 work on all five services. Saved values above 128 load as 128. Each running prefill card shows its count, for example "Connections: 38 (Auto)".
- **Auto follows the download speed.** Auto starts at 30 connections in total, adds connections while the measured speed rises and removes them when it stops. Auto prefills running at once share the total. A prefill set to a fixed number keeps it, and Auto drops to 4 connections while fixed prefills fill the link.
- **Prefill traffic is always tracked.** The manager records the address the cache logged for each prefill run, in host mode and bridge mode, and marks that run's traffic whether or not a rule exists. A prefill rule saved later applies to the marked past runs too. With no rule, prefill traffic counts as normal traffic, as before (issue #41).
- **A redesigned Clients page.** One list holds every client, nicknames first, then unnamed addresses, each marked Counted, Stats only or Hidden. One pane per client holds its nickname, description, addresses and stats rules, and each rule can be edited or removed. Prefill traffic and Hostname lookup have their own panes at the top. Select several unnamed addresses to name them as one nickname. The old nickname dialog is gone.
- **Cached and Update available checked on all five daemons.** Steam, Epic, Riot, Xbox and Battle.net mark a prefilled game Cached and an outdated one Update available. A game prefilled again after its old files were evicted stays Cached. The estimated download size leaves out games already prefilled at their current version, also in a new container.

## Also new

- **Services on Disk**, a dashboard card beside Games on Disk, so games, services and unmapped space add up to the cache total.
- **Cache Settings**, a new card for the cache slice size. Auto or manual, with mixed slice sizes detected.
- **Client exclusion rules choose what each rule hides**, including keeping prefill traffic out of your stats and `/metrics`.
- **Steam depot mapping sources combine.** GitHub, Full and the new Hybrid mode add and correct mappings without deleting what another source found.
- **New prefill products:** World of Warcraft: Forever, Burning Crusade Anniversary, DOOM: The Dark Ages, and Teamfight Tactics as its own Riot product.
- **Schedule History** lists every scheduled run with search filters, and shows why a run failed.
- **Clients behind a reverse proxy** are counted under their real address.
- **LANCache JSON logs** are read as well as the text format.
- **Failed Xbox sign-ins say why:** no Xbox profile, region, age check or child account.
- **Reset a forgotten main admin password** from the setup screen or with the bundled script.
- **Zoom the bandwidth chart** with Ctrl+scroll or a pinch.
- **A rebuilt theme creator and editor**, with a live preview and working undo.
- **Client hostnames** are looked up through more of your DNS servers.
- **Steam sign-in takes a code or the phone.** Every Steam sign-in window waits for approval in the Steam app and also accepts a typed Steam Guard code.
- **Xbox sign-in closes on approval**, and its mapping card shows progress the way Epic's does.
- **A stuck prefill can be ended.** When a daemon stops answering, its run reads "Reconnecting" with an End button. After about a minute without an answer, the run ends as stalled and the container takes a new prefill.
- **Events follow their dates.** An event lists every download inside its start and end, and editing the dates updates the Downloads badges and the event's list without a reload. "Event Download Links" is gone from the Clear data list.
- **Fewer count badges.** Counts that nobody reads are gone, the rest sit after their label, and multi-select fields show their count first.
- **A proxy for depot-map downloads only.** Set `GitHubMappings__HttpsProxy` to send only the GitHub depot-map downloads through a proxy (PR #39). Empty keeps the old behavior. See the configuration reference.

## Security

- **Guests and visitors without a session no longer see database or folder details.**
- **A user can change only their own account and sessions.**
- **Saved prefill logins are encrypted**, and guests cannot use them.
- The Steam Web API key can no longer be read back once saved.
- Regenerating the API key also clears the saved Epic and Xbox sign-ins.

## Fixes

**Cache and removals**

- Removing evicted content checks the disk first, so a stale flag can no longer delete files or leave orphans.
- A removal's confirm button waits for the real file count, and removals reach files in linked cache folders.
- A Steam full scan no longer wipes the game names of the other services.
- Cache scans wait while a download is writing, instead of counting half-written files.
- Depots that showed as "Unknown Game" show their names.
- Two Xbox editions that share a title stay two games, each with its own size, banner, key and Remove.
- Cancel on a corruption Remove all stops the run before the next service.
- Removing a game while a prefill downloads it no longer leaves the wrong Cached mark in the prefill picker.
- A cache clear in rsync mode no longer fails on its shared empty folder.

**Prefill and sign-in**

- A failed prefill run says failed, with the reason, instead of "already cached".
- Progress no longer sticks at 1%.
- Sign-in dialogs close on the server's answer, and an expired code says expired.
- Slow Docker at startup no longer removes containers or erases saved logins.
- Canceling an Xbox download answers quickly.
- One failed status read no longer leaves a running prefill on "Reconnecting" at 0 speed.
- A dropped connection while a session starts no longer shows "Failed to create session" over a working session, or builds a second container.
- A depot mapping import blocked by another mapping write stops after 10 seconds and says so, instead of sitting at 35% and failing with a database error.

**Dashboard and pages**

- Pages recover after a dropped connection instead of staying stale until a reload.
- Banners update without a reload and fade in as they load.
- Database Management clears everything it lists, including the Xbox tables.
- One bad row no longer empties your operation history.
- The dashboard on 24h or 7d, and Downloads on a date range, refresh after a removal, an eviction reset or an orphan removal.
- After a database reset, Prefill Sessions, Corruption and Schedules history stop showing the deleted rows.
- Data reset progress names each table in your language.
- A failed or canceled first-run depot crawl shows a Retry instead of staying on "Building".

**Interface**

- Dark themes drop their shadows, and neutral buttons in light themes are visible before you hover.
- Buttons keep their size while they save, and dialogs no longer flicker.
- Server messages and sign-in errors are translated.
- An error stays on screen until the retry answers, instead of vanishing at the click.
- A check that answers late no longer marks an edited database connection or Steam Web API key as valid.
- A hostname lookup that answers late no longer erases a name you typed.
- Screen readers announce red error boxes.

**Full changelog:** https://github.com/regix1/lancache-manager/compare/v1.10.6...v1.10.7

Thanks for using LANCache Manager!
