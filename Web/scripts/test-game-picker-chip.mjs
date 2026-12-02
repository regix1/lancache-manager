import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { renderToStaticMarkup } from 'react-dom/server';
import typescript from 'typescript';
import { bindLifted, findSoleNode, parseSource, translator } from './transpile-module.mjs';

// The prefill game picker's Selected header: its count chip stays off at zero and reads the count
// above it, drawn from the header that ships.

const translate = translator('en');

// ---- The game picker's Selected header ----

const MODAL = 'src/components/features/prefill/GameSelectionModal.tsx';

/** The Selected pane's header as the picker draws it, for `selected` games of which none cached. */
const drawSelectedHeader = (selected) => {
  const sourceFile = parseSource(MODAL, typescript.ScriptKind.TSX);
  const header = findSoleNode(
    sourceFile,
    'the Selected pane header',
    (node) =>
      typescript.isJsxElement(node) &&
      node.openingElement.attributes.properties.some(
        (attribute) =>
          typescript.isJsxAttribute(attribute) &&
          attribute.name.getText(sourceFile) === 'className' &&
          attribute.initializer !== undefined &&
          typescript.isStringLiteral(attribute.initializer) &&
          attribute.initializer.text
            .split(/\s+/)
            .includes('game-selection-modal__pane-header--selected')
      )
  );
  // The chip as `ui/Badge.tsx` draws it: a span carrying its classes around the count.
  const Badge = ({ className, children }) =>
    React.createElement('span', { className: `themed-badge ${className ?? ''}` }, children);
  const draw = bindLifted(
    `() => (${header.getText(sourceFile)})`,
    {
      React,
      Badge,
      t: translate,
      selectedInLibrary: Array.from({ length: selected }, (_, index) => ({
        appId: String(index + 1),
        name: `Game ${index + 1}`
      })),
      cachedSelectedCount: 0
    },
    { jsx: typescript.JsxEmit.React }
  );
  return renderToStaticMarkup(draw());
};

/** The text of each count chip in `markup`. */
const chipsIn = (markup) =>
  [...markup.matchAll(/<span class="[^"]*\bbadge-count\b[^"]*">([^<]*)<\/span>/g)].map(
    (match) => match[1]
  );

test('the game picker draws no Selected count chip with nothing picked, and the count once games are', () => {
  const wrong = [];
  for (const selected of [0, 1, 3]) {
    const chips = chipsIn(drawSelectedHeader(selected));
    const expected = selected === 0 ? [] : [String(selected)];
    if (JSON.stringify(chips) !== JSON.stringify(expected)) {
      wrong.push(
        `with ${selected} games picked the Selected header draws ` +
          `${chips.length === 0 ? 'no chip' : `the chip "${chips.join('", "')}"`}`
      );
    }
  }
  assert.deepEqual(wrong, [], 'the Selected count chip of the game picker');
});
