import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { hookStore, turn } from './component-hooks.mjs';
import { featureTree } from './component-tree.mjs';

/**
 * In the client pane's address picker an admin types a host name and clicks "Look up". A slow
 * resolver can take seconds, and the admin may type a different name meanwhile. Whichever comes
 * first, the lookup's answer or the new typing, the box must end up holding what the admin typed
 * last: a late answer never throws newer text away. The shipped picker runs on a hook store with the
 * lookup request held until the test answers it.
 */

const PICKER = 'src/components/features/management/sections/AddressPicker.tsx';

/** Every element of a drawn tree, depth first. */
const elementsOf = (node, out = []) => {
  if (Array.isArray(node)) {
    for (const child of node) elementsOf(child, out);
    return out;
  }
  if (!React.isValidElement(node)) return out;
  out.push(node);
  for (const value of Object.values(node.props)) elementsOf(value, out);
  return out;
};

const typeName = (element) =>
  typeof element.type === 'string' ? element.type : (element.type?.name ?? '');

const mountPicker = async () => {
  const { hooks, draw } = hookStore();
  const lookups = [];
  const selected = new Set();
  const chosen = {
    selected,
    get count() {
      return selected.size;
    },
    isSelected: (key) => selected.has(key),
    toggle: (key) => (selected.has(key) ? selected.delete(key) : selected.add(key)),
    setMany: (keys, on) => keys.forEach((key) => (on ? selected.add(key) : selected.delete(key))),
    clear: () => selected.clear(),
    allSelected: (keys) => keys.every((key) => selected.has(key))
  };
  const { Root, draw: drawTree } = await featureTree(PICKER, 'AddressPicker', {
    React: { ...React, ...hooks },
    ...hooks,
    useTranslation: () => ({
      t: (key, values) => (values ? `${key} ${JSON.stringify(values)}` : key)
    }),
    useClientGroups: () => ({ getGroupForIp: () => null }),
    useClientHostnames: () => ({ getHostnameForIp: () => null }),
    // The search debounce fires at once; only the lookup answer is held.
    useTimeoutCallback: () => (fn) => fn(),
    ApiService: {
      resolveClientAddresses: (hostname) =>
        new Promise((resolve) => lookups.push({ hostname, resolve }))
    },
    getErrorMessage: (error) => error.message
  });
  const props = {
    knownIps: [],
    memberIps: [],
    groupId: null,
    chosen,
    lookupNames: {},
    onLookupNames: () => undefined
  };
  let drawn = [];
  const render = () => {
    drawn = elementsOf(draw(() => drawTree(Root(props))));
    return drawn;
  };
  const settle = async () => {
    for (let pass = 0; pass < 6; pass += 1) {
      await turn();
      render();
    }
  };
  const searchBox = () => {
    const boxes = drawn.filter((element) => typeName(element) === 'SearchInput');
    assert.equal(boxes.length, 1, `expected one search box, found ${boxes.length}`);
    return boxes[0].props;
  };
  const lookUpButton = () => {
    const buttons = drawn.filter(
      (element) =>
        typeName(element) === 'Button' &&
        JSON.stringify(element.props.children ?? '').includes('lookUpHostname')
    );
    assert.equal(buttons.length, 1, `expected one Look up button, found ${buttons.length}`);
    return buttons[0].props;
  };
  render();
  await settle();
  return {
    lookups,
    settle,
    searchBox,
    type: async (value) => {
      searchBox().onChange({ target: { value } });
      await settle();
    },
    lookUp: async () => {
      lookUpButton().onClick({});
      await settle();
    }
  };
};

const ORDERS = [
  ['type pc2', 'answer nas'],
  ['answer nas', 'type pc2']
];

test('a host name lookup answer never throws away a name typed after the lookup started', async () => {
  const wrong = [];
  let asked = 0;
  for (const order of ORDERS) {
    const picker = await mountPicker();
    await picker.type('nas');
    await picker.lookUp();
    if (picker.lookups.length !== 1) {
      wrong.push(
        `${order.join(', then ')}: the Look up click sent ${picker.lookups.length} lookups`
      );
      continue;
    }
    asked += 1;
    const [nasLookup] = picker.lookups;
    for (const step of order) {
      if (step === 'type pc2') await picker.type('pc2');
      else {
        nasLookup.resolve({ addresses: ['10.0.0.7'], reason: 'none' });
        await picker.settle();
      }
    }
    const shown = picker.searchBox().value;
    if (shown !== 'pc2')
      wrong.push(`${order.join(', then ')}: the box holds "${shown}" instead of the typed "pc2"`);
  }
  assert.equal(asked, ORDERS.length, 'a lookup was never sent, so the test proves nothing');
  assert.deepEqual(wrong, [], `the lookup answer replaced newer typing: ${wrong.join('; ')}`);
});
