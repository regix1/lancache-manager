import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import ts from 'typescript';
import { markupOf } from './prefill-panel.mjs';
import { collectNodes, location, parseSource, shippedTsx } from './source-contracts.mjs';

// Every plain box that does something on a click does it from the keyboard too: it takes the focus
// (`tabIndex`) and answers a key (`onKeyDown`), by its own attributes or through
// `rowToggleHandlers`. A native control needs neither, and a box that only keeps a click from the
// row around it does nothing of its own.

const NATIVE_CONTROLS = new Set([
  'a',
  'button',
  'input',
  'label',
  'option',
  'select',
  'summary',
  'textarea'
]);
const CLICK_FENCE_CALLS = new Set(['stopPropagation', 'isDefaultPrevented']);

// Boxes whose click has another keyboard way or is a pointer gesture: the file, a piece of the
// click handler, and that way.
const POINTER_ONLY = [
  ['components/ui/Modal.tsx', 'e.target === e.currentTarget', 'Escape closes the dialog'],
  ['components/ui/Drawer.tsx', 'onClose', 'Escape closes the drawer'],
  ['components/ui/CustomScrollbar.tsx', 'handleTrackClick', 'the arrow keys scroll the list'],
  ['components/ui/Tooltip.tsx', 'toggle tooltip on tap', 'the focus shows the tooltip'],
  [
    'components/features/management/schedules/SchedulesSection.tsx',
    'toggleDetail',
    'the chevron button in the row opens it'
  ],
  ['components/features/downloads/EventBadge.tsx', 'onClick', 'no caller hands the badge a click'],
  [
    'components/features/dashboard/Dashboard.tsx',
    'onCardTap',
    'the grip in the card moves it with the arrow keys'
  ]
];

const nameCalled = (call) =>
  ts.isPropertyAccessExpression(call.expression)
    ? call.expression.name.text
    : call.expression.getText();

/** Whether the click handler `expression` only keeps the click from the boxes around it. */
const onlyFencesClick = (source, expression) => {
  const handler = ts.isIdentifier(expression)
    ? collectNodes(
        source,
        (node) => ts.isVariableDeclaration(node) && node.name.getText(source) === expression.text
      )[0]?.initializer
    : expression;
  if (handler === undefined) return false;
  const calls = collectNodes(handler, ts.isCallExpression);
  return calls.length > 0 && calls.every((call) => CLICK_FENCE_CALLS.has(nameCalled(call)));
};

/** Each plain box of a shipped file that acts on a click, with whether the keyboard reaches it. */
const clickBoxes = ({ shown, text }) => {
  const source = parseSource(shown, text);
  return collectNodes(
    source,
    (node) =>
      (ts.isJsxOpeningElement(node) || ts.isJsxSelfClosingElement(node)) &&
      /^[a-z]/.test(node.tagName.getText(source)) &&
      !NATIVE_CONTROLS.has(node.tagName.getText(source))
  ).flatMap((node) => {
    const attributes = new Map(
      node.attributes.properties
        .filter(ts.isJsxAttribute)
        .map((attribute) => [attribute.name.getText(source), attribute.initializer?.expression])
    );
    const where = location(source, node);
    const sharesToggle = node.attributes.properties.some(
      (attribute) =>
        ts.isJsxSpreadAttribute(attribute) &&
        collectNodes(attribute, ts.isCallExpression).some(
          (call) => nameCalled(call) === 'rowToggleHandlers'
        )
    );
    if (sharesToggle) return [{ where, byKeyboard: true }];
    const click = attributes.get('onClick');
    if (click === undefined || onlyFencesClick(source, click)) return [];
    const clickText = click.getText(source);
    if (POINTER_ONLY.some(([file, piece]) => shown.endsWith(file) && clickText.includes(piece))) {
      return [];
    }
    return [{ where, byKeyboard: attributes.has('tabIndex') && attributes.has('onKeyDown') }];
  });
};

test('every box that opens something on a click opens it from the keyboard too', () => {
  const boxes = shippedTsx().flatMap(clickBoxes);
  assert.ok(
    boxes.some(({ byKeyboard }) => byKeyboard),
    'found no box that already works from the keyboard'
  );
  assert.deepEqual(
    boxes.filter(({ byKeyboard }) => !byKeyboard).map(({ where }) => where),
    [],
    'a click opens these boxes, but Tab never stops on them and Enter does nothing'
  );
});

test('the edge of a column has a name for a screen reader, also without a header text', () => {
  const markup = markupOf(
    'src/components/ui/DataTable.tsx',
    'DataTable',
    {
      forwardRef: React.forwardRef,
      useImperativeHandle: React.useImperativeHandle,
      useLayoutEffect: React.useLayoutEffect,
      storage: { getItem: () => null }
    },
    {
      columns: [
        { key: 'image', header: '', edgeName: 'Picture', render: () => null },
        { key: 'name', header: 'Game', render: () => null },
        { key: 'id', header: 'App ID', render: () => null }
      ],
      data: [],
      keyExtractor: () => '',
      resizable: true
    }
  );
  const edges = [...markup.matchAll(/<[^>]*role="separator"[^>]*>/g)].map(
    ([edge]) => /aria-label="([^"]*)"/.exec(edge)?.[1]
  );
  assert.deepEqual(edges, ['Picture', 'Game']);

  const unnamed = shippedTsx().flatMap(({ shown, text }) => {
    const source = parseSource(shown, text);
    return collectNodes(source, ts.isObjectLiteralExpression)
      .filter((column) => {
        const fields = new Map(
          column.properties
            .filter(ts.isPropertyAssignment)
            .map((field) => [field.name.getText(source), field.initializer])
        );
        const header = fields.get('header');
        return (
          fields.has('render') &&
          header !== undefined &&
          ts.isStringLiteral(header) &&
          header.text === '' &&
          !fields.has('edgeName')
        );
      })
      .map((column) => location(source, column));
  });
  assert.deepEqual(unnamed, [], 'these columns have neither a header text nor an edge name');
});
