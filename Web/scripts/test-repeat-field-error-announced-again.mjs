import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { hookStore, turn } from './component-hooks.mjs';
import { withStubs } from './component-tree.mjs';
import { compileToUrl, make } from './transpile-module.mjs';

/**
 * A field error is drawn in a `role="alert"` line, which a screen reader reads out when the line
 * appears. A second submit that fails the same check writes the same text, so the line must be a
 * new element for it to be read out again: React keeps an element whose type and key match at the
 * same place, and a kept line with unchanged text says nothing. The setup wizard's admin account
 * step is drawn with the shipped `FormField` drawn in place, and each error line's place in the
 * tree (every element's type and key from the root down) is compared across two failed submits.
 */

// The shipped FormField, its elements built by this test's React.
const FormField = make('src/components/ui/FormField.tsx', 'FormField', {
  React,
  useId: () => 'field'
});
const { validateAccountCredentials } = await import(
  await compileToUrl('../src/utils/accountCredentials.ts')
);

/**
 * Every `role="alert"` element drawn in `node`, with its place: the type and key (or position) of
 * each element from the root down. A `FormField` is drawn in place, its control given an empty
 * field.
 */
const alertsIn = (node, place = [], found = []) => {
  if (Array.isArray(node))
    node.forEach((child, index) => alertsIn(child, [...place, index], found));
  else if (React.isValidElement(node)) {
    const name =
      node.type === React.Fragment
        ? 'Fragment'
        : typeof node.type === 'string'
          ? node.type
          : node.type.name;
    const here = [...place, `${name}#${node.key ?? ''}`];
    if (node.type === FormField) return alertsIn(FormField(node.props), here, found);
    if (node.props.role === 'alert')
      found.push({ place: here.join('/'), text: [node.props.children].flat().join('') });
    const { children } = node.props;
    alertsIn(typeof children === 'function' ? children({}) : children, here, found);
  }
  return found;
};

const STEP = 'src/components/initialization/steps/AdminAccountStep.tsx';
// The step warns about an insecure page only off a secure context.
globalThis.window = { isSecureContext: true };

test('a second submit that fails the same field check announces the field error again', async () => {
  const { hooks, draw, unmount } = hookStore();
  const Step = make(
    STEP,
    'AdminAccountStep',
    withStubs(STEP, {
      React: { ...React, ...hooks },
      ...hooks,
      useTranslation: () => ({ t: (key) => key }),
      useSetupStatus: () => ({ setupStatus: null, refreshSetupStatus: async () => undefined }),
      useAuth: () => ({ refreshAuth: async () => undefined }),
      validateAccountCredentials,
      FormField,
      noAutofill: {},
      API_BASE: '/api',
      getErrorMessage: (error) => error.message
    })
  );
  const view = () => draw(() => Step({}));
  const submit = async () => {
    const form = view();
    assert.equal(form.type, 'form');
    form.props.onSubmit({ preventDefault: () => undefined });
    await turn();
    return alertsIn(view());
  };
  try {
    const first = await submit();
    assert.ok(first.length > 0, 'the empty form shows a field error in an alert line');
    const second = await submit();
    const kept = second
      .filter((alert) => first.some((old) => old.place === alert.place && old.text === alert.text))
      .map((alert) => `"${alert.text}" at ${alert.place}`);
    assert.deepEqual(
      kept,
      [],
      'the second failed submit keeps the same alert line with the same text, so nothing is read out'
    );
  } finally {
    unmount();
  }
});
