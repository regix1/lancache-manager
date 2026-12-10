import assert from 'node:assert/strict';
import test from 'node:test';
import { makeStub } from './count-dialog-harness.mjs';
import { openTab } from './tab-page.mjs';
import { operationRunRow, server, settle, translator, withBrowser } from './transpile-module.mjs';

// The shared spinner (`LoadingState`) draws its spinner centered over its message. On a phone the
// Corruption Detection card's running message wraps to several lines; each line sits centered
// under the spinner, as a one-line message does. Opens the built app (run `npm run build` first)
// at 390 px with a full structural scan running.

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };
const t = translator('en');
const PHONE = 390;
const MESSAGE = t('management.corruption.scanningStructuralFullMessage');

const scan = {
  operationId: 'corr-1',
  detectionMethod: 'structural',
  scanMode: 'full',
  stageKey: 'signalr.corruptionDetect.scanningFull'
};

/** Runs in the page: how far each drawn line of `text` sits from the middle of its spinner column. */
const lineOffsets = (text) => {
  const message = [...globalThis.document.querySelectorAll('main p')].find(
    (element) => element.textContent.trim() === text
  );
  const column = message.parentElement.getBoundingClientRect();
  const middle = column.left + column.width / 2;
  const range = globalThis.document.createRange();
  range.selectNodeContents(message);
  const lines = new Map();
  for (const box of range.getClientRects()) {
    const top = Math.round(box.top);
    const line = lines.get(top) ?? { left: box.left, right: box.right };
    lines.set(top, { left: Math.min(line.left, box.left), right: Math.max(line.right, box.right) });
  }
  return [...lines.values()].map((line) => Math.round((line.left + line.right) / 2 - middle));
};

test(
  "a spinner's message that wraps on a phone has each of its lines centered under the spinner",
  runsIfPlaywright,
  async () => {
    await withBrowser(async (browser) => {
      const { context, page, hub } = await openTab(browser, {
        width: PHONE,
        language: 'en',
        stored: {
          'management-active-section': 'storage',
          'management-corruption-expanded': 'true'
        },
        route: server({
          ...makeStub({
            runs: [
              operationRunRow(scan.operationId, {
                operationType: 'corruptionDetection',
                name: 'Corruption Detection',
                status: 'running',
                percentComplete: 40,
                message: scan.stageKey,
                detectionMethod: scan.detectionMethod,
                scanMode: scan.scanMode
              })
            ]
          }),
          '/api/cache/corruption/detect/status': {
            isRunning: true,
            status: 'running',
            percentComplete: 40,
            ...scan
          }
        }),
        tab: 'management',
        shown: '.management-nav-container'
      });
      try {
        await hub.send('CorruptionDetectionStarted', scan);
        await page.getByText(MESSAGE, { exact: true }).first().waitFor();
        await page.evaluate(settle);
        const offsets = await page.evaluate(lineOffsets, MESSAGE);
        assert.ok(offsets.length > 1, `the running message fits on one line at ${PHONE} px`);
        assert.ok(
          offsets.every((offset) => Math.abs(offset) <= 1),
          `the message's lines sit ${offsets.join(', ')} px from the middle of the spinner column`
        );
      } finally {
        await context.close();
      }
    });
  }
);
