import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { hookStore, turn } from './component-hooks.mjs';
import { featureTree } from './component-tree.mjs';

/**
 * The client pane's address picker shows the address under a row's title only when the title is a
 * name standing in for that address. The label's own flag decides it, so a name whose short form
 * reads exactly like the address (an IPv6 host whose name starts with its address) still gets the
 * address line, and a row titled by its bare address never repeats it.
 */

const PICKER = 'src/components/features/management/sections/AddressPicker.tsx';

const NAMED = '10.0.0.5';
const UNNAMED = '10.0.0.6';
const NAME_LIKE_ADDRESS = 'fe80::1';
const HOSTNAMES = {
  [NAMED]: 'nas.lan',
  [NAME_LIKE_ADDRESS]: `${NAME_LIKE_ADDRESS}.lan`
};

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

const textOf = (node) => {
  if (node === null || node === undefined || typeof node === 'boolean') return '';
  if (typeof node === 'string' || typeof node === 'number') return String(node);
  if (Array.isArray(node)) return node.map(textOf).join('');
  if (React.isValidElement(node)) return textOf(node.props.children);
  return '';
};

const drawPicker = async () => {
  const { hooks, draw } = hookStore();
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
    useClientHostnames: () => ({ getHostnameForIp: (ip) => HOSTNAMES[ip] ?? null }),
    useTimeoutCallback: () => (fn) => fn(),
    ApiService: { resolveClientAddresses: () => new Promise(() => undefined) },
    getErrorMessage: (error) => error.message
  });
  const props = {
    knownIps: [NAMED, UNNAMED, NAME_LIKE_ADDRESS],
    memberIps: [],
    groupId: null,
    chosen,
    lookupNames: {},
    onLookupNames: () => undefined
  };
  let drawn = [];
  for (let pass = 0; pass < 6; pass += 1) {
    drawn = elementsOf(draw(() => drawTree(Root(props))));
    await turn();
  }
  return drawn;
};

/** Each picker row's title and its meta lines, keyed by the row's address. */
const rowsOf = (drawn) =>
  Object.fromEntries(
    drawn
      .filter((element) => element.type === 'button' && element.props.role === 'option')
      .map((row) => {
        const spans = elementsOf(row.props.children).filter((element) => element.type === 'span');
        const classed = (name) =>
          spans.filter((span) => span.props.className?.split(' ').includes(name)).map(textOf);
        return [row.key, { title: classed('mgmt-row__title'), meta: classed('mgmt-row__meta') }];
      })
  );

test('a picker row shows its address under the title only when a name stands in for it', async () => {
  const rows = rowsOf(await drawPicker());
  assert.deepEqual(Object.keys(rows).sort(), [NAMED, UNNAMED, NAME_LIKE_ADDRESS].sort());
  assert.deepEqual(rows[NAMED], { title: ['nas'], meta: [NAMED] });
  assert.deepEqual(rows[UNNAMED], { title: [UNNAMED], meta: [] });
  assert.deepEqual(
    rows[NAME_LIKE_ADDRESS],
    { title: [NAME_LIKE_ADDRESS], meta: [NAME_LIKE_ADDRESS] },
    'a host name whose short form reads like the address still stands in for it'
  );
});
