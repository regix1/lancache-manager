import assert from 'node:assert/strict';
import test from 'node:test';
import typescript from 'typescript';
import { turns } from './component-hooks.mjs';
import { createRedrawingComponent, redrawingReactUrl } from './redrawing-react.mjs';
import {
  bindLifted,
  collectNodes,
  compileToUrl,
  moduleUrl,
  parseSource
} from './transpile-module.mjs';

/**
 * Downloads: when the page's first read fails, the error box with its Retry stays on screen after
 * Retry is clicked, busy, until the new answer replaces it. The page is not swapped for the loading
 * skeleton at click time only to put the error or the rows back a moment later.
 *
 * The shipped page hook runs on a small React against a fake server whose reads answer when the test
 * says, and the tab's own choice of the skeleton is read from its source with the hook's state.
 */

const HOOK = 'src/components/features/downloads/useRetroDownloads.ts';
const DOWNLOADS_TAB = 'src/components/features/downloads/DownloadsTab.tsx';

const apiUrl = moduleUrl(`
export const reads = [];
export default {
  getRetroDownloads: (params, signal) =>
    new Promise((resolve, reject) => reads.push({ resolve, reject, signal }))
};
`);
const hubUrl = moduleUrl(`
export const useSignalR = () => ({ isConnected: true, on: () => undefined, off: () => undefined });
`);

const { useRetroDownloads } = await import(
  await compileToUrl(`../${HOOK}`, {
    react: redrawingReactUrl,
    '@services/api.service': apiUrl,
    '@services/apiError': moduleUrl('export class ApiError extends Error {}'),
    '@contexts/SignalRContext/types': await compileToUrl('../src/contexts/SignalRContext/types.ts'),
    '@contexts/SignalRContext/useSignalR': hubUrl,
    '@contexts/useTimeFilter': moduleUrl(
      "export const useTimeFilter = () => ({ timeRange: 'live' });"
    ),
    '@contexts/useMockMode': moduleUrl('export const useMockMode = () => ({ mockMode: false });'),
    '@/test/mockData.service': moduleUrl('export default {};'),
    '@hooks/useReconnectRefetch': moduleUrl('export const useReconnectRefetch = () => undefined;'),
    '@contexts/useRefreshRate': moduleUrl(
      'export const useRefreshRate = () => ({ getRefreshInterval: () => 60000 });'
    ),
    '@hooks/useRefreshThrottle': await compileToUrl('../src/hooks/useRefreshThrottle.ts', {
      react: redrawingReactUrl
    }),
    '@hooks/useRepairEnd': moduleUrl('export const useRepairEnd = () => undefined;')
  })
);
const { reads } = await import(apiUrl);

/** The tab's own test for drawing the loading skeleton in place of the page. */
const drawsSkeleton = (() => {
  const sourceFile = parseSource(DOWNLOADS_TAB, typescript.ScriptKind.TSX);
  const matches = collectNodes(
    sourceFile,
    (node) =>
      typescript.isIfStatement(node) &&
      node.expression.getText(sourceFile).includes('serverPage.isLoading') &&
      node.thenStatement.getText(sourceFile).includes('skeleton-shimmer')
  );
  assert.equal(matches.length, 1, 'the tab has one skeleton branch on the page read');
  return (serverPage) =>
    bindLifted(`() => Boolean(${matches[0].expression.getText(sourceFile)})`, {
      loading: false,
      serverPage
    })();
})();

const settle = () => turns(5);

test('a Retry after a failed first read keeps the error box until the new answer', async () => {
  let page;
  const component = createRedrawingComponent(() => {
    page = useRetroDownloads({
      enabled: true,
      page: 1,
      pageSize: 50,
      sort: 'latest',
      service: 'all',
      client: 'all',
      search: '',
      hideLocalhost: false,
      hideMetadata: false,
      hideUnknown: false,
      hitMiss: 'all'
    });
  });
  component.render();
  await settle();
  assert.equal(reads.length, 1, 'the page did not read its first page');
  reads[0].reject(new Error('The read failed'));
  await settle();
  assert.ok(page.error, 'the failed first read set no error');
  assert.equal(drawsSkeleton(page), false, 'the failed first read left the skeleton up');

  page.reload();
  await settle();
  assert.equal(reads.length, 2, 'Retry sent no read');
  const shown = drawsSkeleton(page)
    ? 'the loading skeleton'
    : page.error
      ? 'the error box'
      : 'neither the error box nor the skeleton';
  assert.equal(shown, 'the error box', `while the Retry's read was out, the tab drew ${shown}`);
});
