import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import test from 'node:test';
import { getNginxReopenGate } from '../src/utils/nginxReopenAvailability.ts';

/**
 * While a datasource's log folder does not answer, the config row carries `logsNotAnswering` and
 * clears its nginx fields (`SystemController.cs`). Every nginx-gated removal control reads its
 * reason from this gate, so the reason must name the log folder not answering, not the log writer.
 */

const NOT_ANSWERING = 'management.nginxReopen.logsNotAnswering';

const healthy = {
  name: 'healthy',
  cachePath: '/cache/healthy',
  logsPath: '/logs/healthy',
  cacheWritable: true,
  logsWritable: true,
  enabled: true,
  layout: 'monolithic',
  logsNotAnswering: false,
  nginxReopenAvailable: true,
  nginxReopenRequirement: 'required',
  nginxReopenCheckOnAction: false
};

/** The row the server sends for a datasource whose log folder did not answer in time. */
const stalled = {
  ...healthy,
  name: 'stalled',
  cachePath: '/cache/stalled',
  logsPath: '/logs/stalled',
  logsNotAnswering: true,
  nginxReopenAvailable: false,
  nginxReopenRequirement: 'unknown',
  nginxReopenCheckOnAction: false,
  nginxReopenHint: null
};

test('an nginx-gated control on a stalled log folder gives the not-answering reason', () => {
  const asked = [
    ['every enabled datasource', getNginxReopenGate([healthy, stalled])],
    ['the stalled datasource', getNginxReopenGate([healthy, stalled], ['stalled'])],
    ['only a stalled datasource', getNginxReopenGate([stalled])]
  ];
  const wrong = asked
    .filter(([, gate]) => gate.available !== false || gate.messageKey !== NOT_ANSWERING)
    .map(([target, gate]) => `${target}: ${JSON.stringify(gate)}`);
  assert.deepEqual(wrong, [], `the gate did not give ${NOT_ANSWERING}:\n${wrong.join('\n')}`);

  const missing = ['en', 'zh'].filter((locale) => {
    const messages = JSON.parse(
      readFileSync(new URL(`../src/i18n/locales/${locale}.json`, import.meta.url), 'utf8')
    );
    return typeof messages.management.nginxReopen.logsNotAnswering !== 'string';
  });
  assert.deepEqual(missing, [], `${NOT_ANSWERING} has no text in ${missing.join(', ')}`);
});

test('a healthy datasource beside a stalled one keeps its nginx-gated controls', () => {
  assert.deepEqual(getNginxReopenGate([healthy, stalled], ['healthy']), {
    available: true,
    messageKey: null
  });
});
