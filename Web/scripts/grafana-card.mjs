import assert from 'node:assert/strict';
import { eventHub, heldPage, mount, reconnectHub } from './component-hooks.mjs';
import { ofType } from './component-tree.mjs';

/**
 * Management > Grafana on a stand-in server whose interval and game-count reads and saves are held. Moved from
 * `test-save-outlives-read-already-out.mjs`.
 */

const CARD = 'src/components/features/management/grafana/GrafanaEndpoints.tsx';

/** Each write on the Grafana card: the dropdown it is picked in, the value and the setting. */
export const POLLING_PICKS = [
  {
    name: 'Grafana refresh rate',
    placeholder: 'management.grafana.placeholders.selectRate',
    path: '/api/metrics/interval',
    setting: 'interval',
    picked: '30'
  },
  {
    name: 'Grafana exported game count',
    placeholder: 'management.grafana.placeholders.selectGameCount',
    path: '/api/metrics/game-limit',
    setting: 'gameLimit',
    picked: '200'
  }
];

/**
 * Starts a held request on `page`; a read keeps what the server held when it was sent.
 *
 * @param {object} page The `heldPage` the request is held on.
 * @param {string} api The request's method and path.
 * @param {() => unknown} heldNow What the server holds now, for a read.
 * @param {object} options The request's options.
 * @returns {Promise<unknown>} The held answer.
 */
export const send = (page, api, heldNow, options) => {
  const answer = page.held(api)(options);
  if (api.startsWith('GET ')) page.reads.at(-1).value = heldNow();
  return answer;
};

/**
 * Answers every held request of each of `apis`: a read with what it kept, a write with `store()`,
 * each through `reply`.
 */
export const answerAll = async (page, apis, store, reply) => {
  for (const api of apis) {
    const open = page.reads.filter((entry) => entry.api === api);
    assert.ok(open.length > 0, `no ${api} request is out`);
    for (const entry of open) {
      page.reads.splice(page.reads.indexOf(entry), 1);
      entry.resolve(reply(api.startsWith('GET ') ? entry.value : store()));
    }
  }
  await page.settle();
};

/** The dropdown with the `placeholder` key, among the card's polling-rate dropdowns. */
export const dropdown = (tree, placeholder) => {
  const found = ofType(tree, 'EnhancedDropdown').filter(
    (element) => element.props.placeholder === placeholder
  );
  assert.equal(found.length, 1, `the card drew ${found.length} ${placeholder} dropdowns`);
  return found[0].props;
};

/** The Grafana card on a server whose interval and game-count reads and saves are held. */
export const openGrafanaCard = (write) => {
  const server = { interval: 10, gameLimit: 100 };
  // One socket for the card's life, so a test can drop and restore it to send a reconnect read.
  const hub = eventHub();
  let page = null;
  const body = (url) =>
    String(url).endsWith('/interval')
      ? { interval: server.interval }
      : { gameLimit: server.gameLimit };
  globalThis.window = { location: { origin: 'http://lancache.test' } };
  globalThis.fetch = (url, options = {}) =>
    send(page, `${options.method ?? 'GET'} ${url}`, () => body(url), options);
  const view = mount(CARD, 'GrafanaEndpoints', {
    useTranslation: () => ({ t: (key) => key }),
    useSignalR: () => hub,
    useErrorHandler: () => ({ notifyError: () => undefined }),
    useAccordionGroupItem: () => undefined,
    useCopyFeedback: () => [null, () => undefined],
    ApiService: {
      getMetricsSecurity: async () => ({
        requiresAuthentication: true,
        source: 'ui',
        canToggle: true,
        envVarValue: false
      }),
      getFetchOptions: (options = {}) => options
    },
    assertOk: async (response) => {
      if (!response.ok) throw new Error(`status ${response.status}`);
    },
    isAbortError: () => false,
    getErrorMessage: (error) => error.message,
    copyText: async () => true
  });
  page = heldPage(() => view.draw({}), view.unmount);
  return {
    page,
    server,
    // The socket drops and comes back, so the card sends its reconnect read.
    reconnect: () => reconnectHub(hub, page),
    // The card reads its settings together, so the read is answered as a whole.
    reads: ['GET /api/metrics/interval', 'GET /api/metrics/game-limit'],
    reply: (answer) => ({ ok: true, json: async () => answer }),
    // The card's first read leaves when it opens; its controls work from the first paint.
    sendRead: () => page.drawOnce(),
    save: () => dropdown(page.drawOnce(), write.placeholder).onChange(write.picked),
    store: () => {
      server[write.setting] = Number(write.picked);
      return undefined;
    },
    shown: () => dropdown(page.drawOnce(), write.placeholder).value,
    held: () => String(server[write.setting])
  };
};
