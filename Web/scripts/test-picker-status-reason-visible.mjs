import assert from 'node:assert/strict';
import test from 'node:test';
import { elementsIn, ofType, textsIn } from './component-tree.mjs';
import { drawPicker } from './prefill-panel.mjs';
import { english } from './transpile-module.mjs';

// The prefill game picker that ships, drawn with its real cache status modules and byte formatter:
// an unknown cache status shows its reason on screen, an update shows its size when the Steam
// service sized it, and a library that is still loading says so instead of counting zero games.

/** One cached game and the cache answer the Steam service gave for it. */
const cachedGame = (appId, answer) => ({
  games: [{ appId, name: `Game ${appId}` }],
  cachedAppIds: [appId],
  outdatedAppIds: answer.outcome === 'Outdated' ? [appId] : [],
  unknownAppIds: answer.outcome === 'Unknown' ? [appId] : [],
  cacheApps: [{ appId, name: `Game ${appId}`, isUpToDate: null, reason: null, ...answer }]
});

/** The status word drawn on a row: the element carrying the cache status class. */
const statusWords = (tree) =>
  elementsIn(tree)
    .filter((element) => ['cache-hit', 'cache-miss'].includes(element.props.className))
    .map((element) => element.props.children);

test('a game whose cache status is unknown shows its reason as visible text under the status word', async () => {
  const tree = await drawPicker(
    cachedGame('242920', { outcome: 'Unknown', reason: 'MissingApp', downloadSize: 0 })
  );
  const elements = elementsIn(tree);
  const reasonId = 'game-cache-reason-242920';
  const reason = elements.find((element) => element.props.id === reasonId);

  assert.deepEqual(statusWords(tree), ['Status unknown']);
  assert.ok(reason, 'the row draws no element for its cache reason');
  assert.equal(reason.props.children, english('prefill.gameSelection.cacheReasons.missingApp'));
  assert.equal(
    String(reason.props.className).split(/\s+/).includes('sr-only'),
    false,
    'the cache reason is hidden from sight in an sr-only element'
  );
  const row = ofType(tree, 'Button').find(
    (element) => element.props['data-game-app-id'] === '242920'
  );
  assert.equal(row.props['aria-describedby'], reasonId);
});

test('an update reads its size when the Steam service sized it, and the plain label when it did not', async () => {
  const sized = await drawPicker(
    cachedGame('570', { outcome: 'Outdated', isUpToDate: false, downloadSize: 1048576 })
  );
  const unsized = await drawPicker(
    cachedGame('570', { outcome: 'Outdated', isUpToDate: false, downloadSize: 0 })
  );

  assert.deepEqual(statusWords(sized), ['Update available · 1.00 MB']);
  assert.deepEqual(statusWords(unsized), ['Update available']);
});

test('while the library loads the picker shows a spinner with a loading line, never a zero count', async () => {
  const loading = await drawPicker({ isLoading: true });
  const line = elementsIn(loading).find((element) => {
    const children = [element.props.children].flat();
    return (
      children.some((child) => child?.type?.name === 'LoadingSpinner') &&
      children.includes('Loading your library…')
    );
  });

  assert.ok(line, 'no element draws the spinner beside "Loading your library…"');
  assert.equal(textsIn(loading).includes('0 games in your library'), false);

  // A refresh of a library already on screen keeps its count.
  const refreshing = await drawPicker({
    isLoading: true,
    games: [{ appId: '570', name: 'Game 570' }]
  });
  assert.equal(textsIn(refreshing).includes('1 game in your library'), true);
  assert.equal(textsIn(refreshing).includes('Loading your library…'), false);
});
