import assert from 'node:assert/strict';
import { eventHub, heldPage, mount, reconnectHub } from './component-hooks.mjs';
import { modalTitled, ofType } from './component-tree.mjs';
import { isUnansweredError } from './failure-attempt.mjs';

/**
 * Management > Storage > Cache settings on a stand-in server, with each save on the card. Moved from
 * `test-cache-settings-save-outlives-older-read.mjs`; `openCard` now also returns the hub, so a test can send the
 * change event another admin's save broadcasts.
 */

const CARD = 'src/components/features/management/cache/CacheSettings.tsx';
const MIB = 1024 * 1024;

/**
 * Each save on the card: the setting the server holds before it, how the admin saves, the value saved, the read that
 * fetches the setting and the control that shows it.
 */
export const SAVES = [
  {
    name: 'removal mode Thorough',
    read: 'getCacheRemovalMode',
    save: 'setCacheRemovalMode',
    before: 'fast',
    saved: 'thorough',
    click: async (page) => {
      ofType(page.drawOnce(), 'SegmentedControl')[0].props.onChange('thorough');
    },
    shown: (tree) => ofType(tree, 'SegmentedControl')[0].props.value
  },
  {
    name: 'removal mode Fast, confirmed',
    read: 'getCacheRemovalMode',
    save: 'setCacheRemovalMode',
    before: 'thorough',
    saved: 'fast',
    click: async (page) => {
      ofType(page.drawOnce(), 'SegmentedControl')[0].props.onChange('fast');
      await page.settle();
      modalTitled(
        page.drawOnce(),
        'management.cacheRemovalMode.fastConfirmTitle'
      ).props.onConfirm();
    },
    shown: (tree) => ofType(tree, 'SegmentedControl')[0].props.value
  },
  {
    name: 'slice size',
    read: 'getCacheSliceSize',
    save: 'setCacheSliceSize',
    before: null,
    saved: 16 * MIB,
    click: async (page) => {
      ofType(page.drawOnce(), 'EnhancedDropdown')[0].props.onChange(String(16 * MIB));
    },
    shown: (tree) => {
      const value = ofType(tree, 'EnhancedDropdown')[0].props.value;
      return value === 'auto' ? null : Number(value);
    }
  }
];

/** The card on a stand-in server whose reads and saves are each held until the test answers them. */
export const openCard = () => {
  const server = { getCacheRemovalMode: 'thorough', getCacheSliceSize: null };
  const hub = eventHub();
  let page = null;
  // A read answers what the server held when it was sent.
  const read = (api) => () => {
    const answer = page.held(api)();
    page.reads.at(-1).value = server[api];
    return answer;
  };
  const save = (api) => (value) => page.held(api)(value);
  const view = mount(CARD, 'CacheSettings', {
    useTranslation: () => ({ t: (key) => key }),
    useSignalR: () => hub,
    useSectionExpanded: () => [true, () => undefined],
    useAccordionGroupItem: () => undefined,
    getErrorMessage: (error) => error.message,
    getChangeErrorMessage: (error) => error.message,
    isUnansweredError,
    formatBytes: (bytes) => `${bytes} B`,
    ApiService: {
      getCacheRemovalMode: read('getCacheRemovalMode'),
      getCacheSliceSize: read('getCacheSliceSize'),
      setCacheRemovalMode: save('setCacheRemovalMode'),
      setCacheSliceSize: save('setCacheSliceSize')
    }
  });
  const props = { authMode: 'authenticated', mockMode: false, onError: () => undefined };
  page = heldPage(() => view.draw(props), view.unmount);
  /** Answers the oldest read or save of `api` still out. */
  const answer = async (api) => {
    const index = page.reads.findIndex((entry) => entry.api === api);
    assert.notEqual(index, -1, `no ${api} request is out`);
    const [entry] = page.reads.splice(index, 1);
    if (api.startsWith('get')) entry.resolve(entry.value);
    else {
      // The save stores the value, then answers.
      server[api.replace('set', 'get')] = entry.args[0];
      entry.resolve();
    }
    await page.settle();
  };
  /** The socket drops and comes back, so the card reads every setting again. */
  const reconnect = () => reconnectHub(hub, page);
  return { server, hub, page, answer, reconnect };
};
