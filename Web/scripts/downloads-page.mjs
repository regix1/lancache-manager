import { adminAnswers, dashboardBatch, emptyRows } from './live-refetch-harness.mjs';
import { answers, GUEST, openTab } from './tab-page.mjs';
import { builtAppOrigin, server } from './transpile-module.mjs';

/**
 * Shared by the browser tests of the Downloads page in the built app (run `npm run build` first):
 * the faked server of a guest, whose page follows the guest-defaults switch `showClientNicknames`,
 * with the page opened on it, and an admin's page holding one group of many sessions.
 */

// One Downloads group of 12 sessions from two addresses, so its session filters show.
export const SESSION_ADDRESSES = ['10.0.0.21', '10.0.0.22'];
const SESSION_IDS = Array.from({ length: 12 }, (_, index) => index + 1);
export const SESSION_GROUP = 'game-appid-730';

/** One session of `SESSION_GROUP`, from the address its id picks. */
const session = (id) => {
  const at = (minutes) => new Date(Date.now() - minutes * 60000).toISOString();
  return {
    id,
    service: 'steam',
    clientIp: SESSION_ADDRESSES[id % SESSION_ADDRESSES.length],
    startTimeUtc: at(id * 10),
    endTimeUtc: at(id * 10 - 5),
    cacheHitBytes: 1e9,
    cacheMissBytes: 1e9,
    totalBytes: 2e9,
    cacheHitPercent: 50,
    isActive: false,
    gameName: 'Counter-Strike 2',
    steamAppId: 730,
    depotId: 731,
    datasource: 'default',
    averageBytesPerSecond: 1e6,
    isEvicted: false
  };
};

/**
 * A `server` handler for the Downloads page holding only `SESSION_GROUP`: its row in the
 * Downloads list and its sessions when the page asks for them by id. `stub` answers the rest, and
 * with `isEvicted` the group and its sessions are no longer in the cache.
 */
export const sessionGroupRoute = ({ stub = adminAnswers, isEvicted = false } = {}) => {
  const answer = server(stub);
  const newest = session(1);
  const group = {
    id: SESSION_GROUP,
    startTimeUtc: session(SESSION_IDS.length).startTimeUtc,
    endTimeUtc: newest.endTimeUtc,
    lastStartTimeUtc: newest.startTimeUtc,
    depotId: 731,
    appName: 'Counter-Strike 2',
    steamAppId: 730,
    epicAppId: null,
    battleNetAppId: null,
    riotAppId: null,
    xboxAppId: null,
    service: 'steam',
    datasource: 'default',
    clientIp: SESSION_ADDRESSES[0],
    averageBytesPerSecond: 1e6,
    cacheHitBytes: SESSION_IDS.length * 1e9,
    cacheMissBytes: SESSION_IDS.length * 1e9,
    cacheHitPercent: 50,
    totalBytes: SESSION_IDS.length * 2e9,
    requestCount: SESSION_IDS.length,
    downloadIds: SESSION_IDS,
    clientIps: SESSION_ADDRESSES,
    depotIds: [731],
    isEvicted,
    isPartiallyEvicted: false,
    primaryDownload: { ...newest, isEvicted },
    hasRealGameName: true,
    groupType: 'game'
  };
  return async (route) => {
    const url = route.request().url();
    const path = new URL(url).pathname;
    if (url.startsWith(`${builtAppOrigin}/api/dashboard/batch`)) {
      return route.fulfill({ json: dashboardBatch() });
    }
    if (path === '/api/downloads/retro') {
      return route.fulfill({
        json: {
          items: [group],
          totalItems: 1,
          totalDownloads: SESSION_IDS.length,
          totalPages: 1,
          currentPage: 1,
          pageSize: 50
        }
      });
    }
    if (path === '/api/downloads/by-ids') {
      const { downloadIds } = JSON.parse(route.request().postData());
      return route.fulfill({ json: downloadIds.map((id) => ({ ...session(id), isEvicted })) });
    }
    return answer(route);
  };
};

export const DESK_IP = '192.168.1.30';

/** One retro row, in the shape the endpoint sends, downloaded by uitest-desk's address. */
const retroRow = {
  id: `depot-621-${DESK_IP}`,
  service: 'steam',
  appName: 'Portal 2',
  steamAppId: 620,
  hasRealGameName: true,
  epicAppId: null,
  depotId: 621,
  clientIp: DESK_IP,
  clientIps: [DESK_IP],
  depotIds: [621],
  datasource: 'Default',
  startTimeUtc: new Date(Date.now() - 3_600_000).toISOString(),
  endTimeUtc: new Date().toISOString(),
  cacheHitBytes: 3072,
  cacheMissBytes: 1024,
  totalBytes: 4096,
  requestCount: 1,
  averageBytesPerSecond: 100,
  downloadIds: [11],
  isEvicted: false,
  isPartiallyEvicted: false
};

/**
 * The faked server for a guest. `state.nicknames` is the stored switch; `state.groups` the stored
 * nicknames; `state.batch` the dashboard batch; `holdGroups` holds every nickname read until
 * `releaseGroups()` and `holdRows` every read of the Downloads rows until `releaseRows()`;
 * `groupReads` counts the nickname reads and `clientsAsked` lists the client each row read named.
 */
export const guestServer = (nicknames) => {
  const stub = answers();
  stub['/api/auth/status'] = {
    ...stub['/api/auth/status'],
    ...GUEST
  };
  const state = {
    nicknames,
    groups: stub['/api/client-groups'],
    batch: dashboardBatch(),
    groupReads: 0,
    rowsAsked: false,
    clientsAsked: [],
    holdGroups: false,
    held: [],
    releaseGroups() {
      state.holdGroups = false;
      for (const release of state.held.splice(0)) release();
    },
    holdRows: false,
    heldRows: [],
    releaseRows() {
      state.holdRows = false;
      for (const release of state.heldRows.splice(0)) release();
    }
  };
  const answer = server(stub);
  state.route = async (route) => {
    const request = route.request();
    const url = request.url();
    const path = new URL(url).pathname;
    if (url.startsWith(`${builtAppOrigin}/api/dashboard/batch`)) {
      return route.fulfill({ json: state.batch });
    }
    if (url.startsWith(`${builtAppOrigin}/api/downloads/retro`)) {
      state.rowsAsked = true;
      state.clientsAsked.push(new URL(url).searchParams.get('client'));
      if (state.holdRows) await new Promise((resolve) => state.heldRows.push(resolve));
      return route.fulfill({
        json: {
          ...emptyRows(url),
          items: [retroRow],
          totalItems: 1,
          totalDownloads: 1,
          totalPages: 1
        }
      });
    }
    if (path === '/api/system/default-guest-preferences') {
      return route.fulfill({
        json: { ...stub[path], showClientNicknames: state.nicknames }
      });
    }
    if (path === '/api/client-groups' && request.method() === 'GET') {
      state.groupReads += 1;
      // The server answers what it holds when the read arrives.
      const groups = state.nicknames ? state.groups : null;
      if (state.holdGroups) await new Promise((resolve) => state.held.push(resolve));
      return groups === null
        ? route.fulfill({ status: 403, json: {} })
        : route.fulfill({ json: groups });
    }
    return answer(route);
  };
  return state;
};

/** Waits up to 1.5 s for the Downloads page to ask for its rows. */
const rowsAsked = async (state) => {
  for (let step = 0; step < 15 && !state.rowsAsked; step += 1) {
    await new Promise((resolve) => setTimeout(resolve, 100));
  }
  return state.rowsAsked;
};

/** The guest's Downloads page at `width`, on the live range and the retro view unless `stored` names others. */
export const openDownloads = (browser, state, { width = 1440, stored = {} } = {}) =>
  openTab(browser, {
    width,
    language: 'en',
    stored: { lancache_downloads_view_mode: 'retro', lancache_time_range: 'live', ...stored },
    route: state.route,
    tab: 'downloads',
    shown: () => rowsAsked(state)
  });

// Longer than the nickname list's 1 s event debounce, by a wide margin.
export const FOLLOW_WAIT_MS = 6000;

/** True once `name` is drawn on the page (`state` 'visible') or drawn nowhere ('hidden'). */
export const shows = (page, name, visibility) =>
  page
    .getByText(name, { exact: true })
    .filter({ visible: true })
    .first()
    .waitFor({ state: visibility, timeout: FOLLOW_WAIT_MS })
    .then(
      () => true,
      () => false
    );

/** What the server pushes when an admin turns the switch to `value`. */
export const switchPush = (value) => ({ key: 'showClientNicknames', value });
