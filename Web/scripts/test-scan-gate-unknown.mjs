import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import test from 'node:test';
import typescript from 'typescript';
import { createComponent, eventHub, hookStore, reactUrl, turn, turns } from './component-hooks.mjs';
import {
  bindLifted,
  collectNodes,
  compileToUrl,
  findSoleNode,
  loadApi,
  make,
  moduleUrl,
  parseSource
} from './transpile-module.mjs';

/**
 * A cache scan has three answers, not two: a download is writing, nothing is writing, and the
 * server has not said yet. The third one used to be stored as the second, so between first paint
 * and the first response every scan control read as ready to use on a claim nothing had made.
 *
 * The hook is compiled and driven here for real, against a translation stub that hands back the
 * key, so the assertions name which sentence each of the three states shows. The four controls
 * the server refuses are then checked against the source they ship in, because "not yet known"
 * only stays honest for as long as all four keep asking the same question. The fifth reader, the
 * Storage page eviction scan, is held by the server rather than refused, so it stays clickable.
 *
 * The same defect sat on the setup status, which the Game Cache scans also read. A status call
 * that fails falls back to a placeholder reading `hasProcessedLogs: false`, so collapsing it to a
 * boolean told a person to process their logs first on an install whose logs were processed, and
 * kept telling them for as long as the call kept failing. Those cases are driven here too.
 */

/** The scan-blocked read, held open until a test answers it. */
const apiStubSource = `
export const control = { calls: 0, settle: null, changedAt: [] };
export default {
  getCacheScanBlocked: (changedAt) => {
    control.calls += 1;
    control.changedAt.push(changedAt);
    return new Promise((resolve, reject) => {
      control.settle = { resolve, reject };
    });
  }
};
`;

const apiUrl = moduleUrl(apiStubSource);
const { control } = await import(apiUrl);

const { useCacheScanBlocked } = await import(
  await compileToUrl('../src/hooks/useCacheScanBlocked.ts', {
    react: reactUrl,
    'react-i18next': moduleUrl('export const useTranslation = () => ({ t: (key) => key });'),
    '@services/api.service': apiUrl,
    '@contexts/SignalRContext/useSignalR': moduleUrl(
      'export const useSignalR = () => globalThis.__scanGateHub;'
    ),
    '@hooks/useReconnectRefetch': moduleUrl(
      'export const useReconnectRefetch = (_connected, read) => { globalThis.__scanGateReconnect = read; };'
    ),
    '@utils/error': moduleUrl(
      'export const isAbortError = (error) => error instanceof Error && error.name === "AbortError";'
    )
  })
);

const CHECKING_KEY = 'management.gameDetection.checkingForDownload';

/** The two sentences `CacheScanGate.CheckDownloadInProgress` can return, verbatim. */
const DOWNLOADING =
  'A client download is writing to the cache right now. Try again once it finishes.';
const TRACKER_SILENT =
  'The download tracker has not reported yet, so a scan cannot tell whether the cache is being written to. Try again in a few seconds.';

/** The gate on a fresh component; each read of `value` draws it again, as a state change would. */
const mount = () => {
  control.calls = 0;
  control.settle = null;
  control.changedAt = [];
  const hub = eventHub();
  globalThis.__scanGateHub = hub;
  const component = createComponent();
  const draw = () => component.render(() => useCacheScanBlocked());
  draw();
  return {
    get value() {
      return draw();
    },
    announce: () => hub.deliver('CacheScanBlockedChanged'),
    unmount: component.unmount
  };
};

test('the window before the first answer is neither ready nor blocked', async () => {
  const gate = mount();

  assert.equal(control.calls, 1, 'the mount asks the server');
  assert.equal(gate.value.available, false, 'nothing has said a scan may start');
  assert.equal(gate.value.blocked, false, 'nothing has said a download is running either');
  assert.equal(
    gate.value.tooltip,
    CHECKING_KEY,
    'the hover has to say what is actually true, which is that the answer is still on the wire'
  );
});

test('a blocked answer carries the sentence the server sent, not a client one', async () => {
  const gate = mount();

  control.settle.resolve({ blocked: true, reason: DOWNLOADING });
  await turn();

  assert.equal(gate.value.available, false);
  assert.equal(gate.value.blocked, true);
  assert.equal(gate.value.tooltip, DOWNLOADING);
});

test('the tracker having no answer yet is not reported as a download', async () => {
  const gate = mount();

  control.settle.resolve({ blocked: true, reason: TRACKER_SILENT });
  await turn();

  assert.equal(gate.value.blocked, true, 'the server still refuses a scan');
  assert.equal(
    gate.value.tooltip,
    TRACKER_SILENT,
    'both causes arrive as blocked and only the server knows which, so its sentence is the one shown'
  );
});

test('a clear answer offers the control with no explanation attached', async () => {
  const gate = mount();

  control.settle.resolve({ blocked: false });
  await turn();

  assert.equal(gate.value.available, true);
  assert.equal(gate.value.blocked, false);
  assert.equal(gate.value.tooltip, '', 'an offered control gains no tooltip');
});

test('a failed read opens the gate rather than holding it shut on an unestablished reason', async () => {
  const gate = mount();

  control.settle.reject(new Error('network down'));
  await turn();

  assert.equal(
    gate.value.available,
    true,
    'the server still refuses the click with its own reason'
  );
  assert.equal(gate.value.blocked, false, 'a read that failed proves nothing about a download');
  assert.equal(gate.value.tooltip, '');
});

test('the mount, an announcement and a reconnect ask for a read from no earlier than themselves', () => {
  const opened = performance.now();
  const gate = mount();
  try {
    const before = performance.now();
    gate.announce();
    globalThis.__scanGateReconnect();
    const [mounted, announced, reconnected] = control.changedAt;
    assert.equal(control.calls, 3);
    assert.ok(mounted >= opened, 'the first read may join one of a page that was left');
    assert.ok(announced >= before, 'the announcement gives no time of its change');
    assert.ok(reconnected >= before, 'the reconnect gives no time of its change');
  } finally {
    gate.unmount();
  }
});

test('sections that mount together share one read, and a page opened again sends its own', async (t) => {
  const requests = [];
  t.mock.method(globalThis, 'fetch', (url) => {
    assert.equal(url, '/api/speeds/scan-blocked');
    const request = Promise.withResolvers();
    requests.push(request);
    return request.promise;
  });
  const ApiService = await loadApi('gate reopened');
  /** The four sections of the Storage page, each with the shipped gate over the shipped read. */
  const openPage = () => {
    const hub = eventHub();
    const sections = FILES.map(() => {
      const { hooks, draw, unmount } = hookStore();
      const gate = make('src/hooks/useCacheScanBlocked.ts', 'useCacheScanBlocked', {
        ...hooks,
        ApiService,
        useTranslation: () => ({ t: (key) => key }),
        useSignalR: () => hub,
        useReconnectRefetch: () => undefined,
        isAbortError: () => false
      });
      return { draw: () => draw(gate), unmount };
    });
    const draw = () => sections.map((section) => section.draw().blocked);
    draw();
    return { blocked: draw, leave: () => sections.forEach((section) => section.unmount()) };
  };

  openPage().leave();
  assert.equal(requests.length, 1, 'the four sections open with one request');

  await new Promise((resolve) => setTimeout(resolve, 5));
  const page = openPage();
  try {
    requests[1]?.resolve(Response.json({ blocked: true, reason: DOWNLOADING }));
    requests[0].resolve(Response.json({ blocked: false }));
    await turns(6);
    assert.deepEqual(page.blocked(), [true, true, true, true], 'the page shows the older answer');
    assert.equal(requests.length, 2, 'the four sections open again with one request');
  } finally {
    page.leave();
  }
});

const FILES = [
  'src/components/features/management/cache/CacheManager.tsx',
  'src/components/features/management/cache/CorruptionManager.tsx',
  'src/components/features/management/game-detection/GameCacheDetector.tsx',
  'src/components/features/management/sections/StorageSection.tsx'
];

/** Every `DiskObjectActionGate` in a component, as the source text of its two decisive props. */
const gatesIn = (file) => {
  const sourceFile = parseSource(file, typescript.ScriptKind.TSX);
  const opened = collectNodes(
    sourceFile,
    (node) =>
      typescript.isJsxOpeningElement(node) &&
      node.tagName.getText(sourceFile) === 'DiskObjectActionGate'
  );
  return opened.map((element) => {
    const propText = (name) => {
      const attribute = element.attributes.properties.find(
        (property) =>
          typescript.isJsxAttribute(property) && property.name.getText(sourceFile) === name
      );
      assert.ok(attribute, `${file}: a scan gate with no ${name}`);
      return attribute.initializer.expression.getText(sourceFile);
    };
    return { file, available: propText('available'), tooltip: propText('tooltip') };
  });
};

test('all four refused scan controls ask the same question and show the same answer', () => {
  // The same wrapper carries the unrelated disk-objects capability gate on removal controls, so
  // the scan controls are the ones whose availability is decided by this hook.
  const gates = FILES.flatMap(gatesIn).filter((gate) =>
    gate.available.includes('scanGate.available')
  );

  assert.equal(gates.length, 4, 'the four controls the server refuses');

  for (const gate of gates) {
    assert.ok(
      gate.available.includes('scanGate.available'),
      `${gate.file}: a control offered on anything but a confirmed clear answer`
    );
    assert.ok(
      gate.tooltip.includes('scanGate.tooltip'),
      `${gate.file}: a hover that picks its own words instead of the gate's`
    );
  }
});

test('no card announces a download by itself; they disable the control and explain on hover', () => {
  const uses = FILES.filter((file) =>
    readFileSync(new URL(`../${file}`, import.meta.url), 'utf8').includes('scanGate.blocked')
  );

  // The cache card used to raise a yellow banner here while the other three said nothing, so a
  // download made one card look like it had a problem. The four refused controls decide on
  // `available` and put the gate's sentence on the disabled control; only the Storage eviction
  // scan reads `blocked`, to say the scan waits.
  assert.deepEqual(
    uses,
    ['src/components/features/management/sections/StorageSection.tsx'],
    'deciding whether to offer a control reads available, not blocked'
  );
});

test('the Storage eviction scan stays clickable during a download and says it will wait', () => {
  const file = 'src/components/features/management/sections/StorageSection.tsx';
  const source = readFileSync(new URL(`../${file}`, import.meta.url), 'utf8');
  const [gate] = gatesIn(file).filter((candidate) => candidate.available.includes('scanGate'));

  assert.equal(gate.available, '!scanGate.blocked', 'the hover shows only on a confirmed block');
  assert.ok(
    gate.tooltip.includes('management.sections.data.runEvictionScanWaitsForDownload'),
    'the hover is the waiting sentence, not the gate sentence that says to try again'
  );
  // The item beside the gate is the one the person clicks: no gate answer may disable it.
  const item = source.slice(source.indexOf('<DiskObjectActionGate'));
  const disabled = /disabled=\{([\s\S]*?)\}\s*onClick/.exec(item)?.[1] ?? '';
  assert.ok(disabled.includes('isEvictionScanRunning'), 'found the scan item disabled prop');
  assert.ok(!disabled.includes('scanGate'), 'a download must not disable the scan item');

  for (const locale of ['en', 'zh']) {
    const storageSentences = JSON.parse(
      readFileSync(new URL(`../src/i18n/locales/${locale}.json`, import.meta.url), 'utf8')
    ).management.sections.data;
    assert.ok(storageSentences.runEvictionScanWaitsForDownload, `${locale} sentence`);
  }
});

test('the rsync probe runs again when the connection returns', () => {
  const sourceFile = parseSource(FILES[0], typescript.ScriptKind.TSX);
  // A named callback is followed to its declaration, so the check reads what the call runs.
  const bodyOf = (callback) => {
    if (!typescript.isIdentifier(callback)) return callback.getText(sourceFile);
    const name = callback.getText(sourceFile);
    return findSoleNode(
      sourceFile,
      `${name} declaration`,
      (node) => typescript.isVariableDeclaration(node) && node.name.getText(sourceFile) === name
    ).initializer.getText(sourceFile);
  };
  const reconnectCallbacks = collectNodes(
    sourceFile,
    (node) =>
      typescript.isCallExpression(node) &&
      node.expression.getText(sourceFile) === 'useReconnectRefetch'
  ).map((call) => bodyOf(call.arguments[1]));

  assert.equal(
    reconnectCallbacks.some((body) => body.includes('ApiService.isRsyncAvailable(')),
    true,
    'a page opened during an outage offers rsync once the probe can answer'
  );
});

/** Every self-closing `<tagName />` element in a component. */
const elementsIn = (file, tagName) => {
  const sourceFile = parseSource(file, typescript.ScriptKind.TSX);
  return collectNodes(
    sourceFile,
    (node) =>
      typescript.isJsxSelfClosingElement(node) && node.tagName.getText(sourceFile) === tagName
  );
};

test('a directory or nginx problem is told once, above the Logs & Cache cards', () => {
  const LOG_REMOVAL = 'src/components/features/management/log-processing/LogRemovalManager.tsx';
  const STORAGE = FILES[3];
  for (const card of [...FILES.slice(0, 3), LOG_REMOVAL]) {
    assert.equal(elementsIn(card, 'CardDirectoryNotice').length, 0, `${card} repeats the notice`);
  }
  assert.equal(elementsIn(LOG_REMOVAL, 'ReadOnlyBadge').length, 0, 'no datasource row repeats it');

  const notices = elementsIn(STORAGE, 'CardDirectoryNotice');
  const [firstCard] = elementsIn(STORAGE, 'DatasourcesManager');
  assert.ok(notices.length > 0, 'the tab still tells each problem');
  assert.ok(
    notices.every((notice) => notice.getStart() < firstCard.getStart()),
    'every notice sits above the first card'
  );
});

test('a checking client probe shows one spinner, in the status glyph', () => {
  const PROBE = 'src/components/features/management/status-check/ClientProbeCard.tsx';
  const sourceFile = parseSource(PROBE, typescript.ScriptKind.TSX);
  const spinners = elementsIn(PROBE, 'LoadingSpinner');
  assert.equal(spinners.length, 1);
  let parent = spinners[0].parent;
  while (parent && !typescript.isJsxElement(parent)) parent = parent.parent;
  assert.ok(
    parent.openingElement.getText(sourceFile).includes('status-check-glyph'),
    'the spinner takes the glyph slot instead of sitting beside the title'
  );
});

test('the checking sentences are translated in both shipped locales', () => {
  for (const locale of ['en', 'zh']) {
    const strings = JSON.parse(
      readFileSync(new URL(`../src/i18n/locales/${locale}.json`, import.meta.url), 'utf8')
    );
    for (const key of ['checkingForDownload', 'checkingProcessedLogs']) {
      const text = strings.management.gameDetection[key];
      assert.equal(typeof text, 'string', `${locale}.json has no ${key}`);
      assert.ok(text.length > 0, `${locale}.json has an empty ${key}`);
    }
  }
});

const DETECTOR = FILES[2];

/** The component's own `noProcessedLogs`, run against a setup-status the context could hold. */
const noProcessedLogs = (state) => {
  const sourceFile = parseSource(DETECTOR, typescript.ScriptKind.TSX);
  const declared = findSoleNode(
    sourceFile,
    'the noProcessedLogs declaration',
    (node) =>
      typescript.isVariableDeclaration(node) && node.name.getText(sourceFile) === 'noProcessedLogs'
  );
  return bindLifted(`() => (${declared.initializer.getText(sourceFile)})`, state)();
};

/** The empty state's subtitle, for the same states, with `t` handing back the key. */
const emptyStateSubtitle = (state) => {
  const sourceFile = parseSource(DETECTOR, typescript.ScriptKind.TSX);
  const conditional = findSoleNode(
    sourceFile,
    'the empty-state subtitle',
    (node) =>
      typescript.isConditionalExpression(node) &&
      node.whenTrue.getText(sourceFile).includes('processLogsFirst')
  );
  return bindLifted(`() => (${conditional.getText(sourceFile)})`, {
    noProcessedLogs: noProcessedLogs(state),
    t: (key) => key
  })();
};

const PROCESS_FIRST = 'management.gameDetection.emptyState.processLogsFirst';
const CLICK_SCAN = 'management.gameDetection.emptyState.clickFullScan';

/** The placeholder the context writes when the status call fails, in the fields read here. */
const UNREAD = { hasProcessedLogs: false };

test('the empty state only says to process logs first when the server said there are none', () => {
  assert.equal(
    emptyStateSubtitle({ isSetupStatusKnown: true, setupStatus: UNREAD }),
    PROCESS_FIRST,
    'the server answered that no logs are processed, which is the one case that sentence is true'
  );

  assert.equal(
    emptyStateSubtitle({ isSetupStatusKnown: false, setupStatus: null }),
    CLICK_SCAN,
    'nothing has answered yet, so nothing can be claimed about the logs'
  );

  assert.equal(
    emptyStateSubtitle({ isSetupStatusKnown: false, setupStatus: UNREAD }),
    CLICK_SCAN,
    'the status call failed and left its placeholder, which is not the server saying anything'
  );

  assert.equal(
    emptyStateSubtitle({ isSetupStatusKnown: true, setupStatus: { hasProcessedLogs: true } }),
    CLICK_SCAN
  );
});

test('the game cache scans wait for the setup status, and do not wait for an answer that failed', () => {
  const gates = gatesIn(DETECTOR).filter((gate) => gate.available.includes('scanGate'));
  assert.equal(gates.length, 2, 'Quick Scan and Full Scan');

  for (const gate of gates) {
    const offered = (setupStatusLoading) =>
      bindLifted(`() => (${gate.available})`, {
        scanGate: { available: true },
        setupStatusLoading
      })();

    assert.equal(offered(true), false, 'the ask is outstanding, so the scan is not offered yet');
    assert.equal(
      offered(false),
      true,
      'the ask settled, and a settle with no answer must not hold the scan shut for good'
    );

    const hover = (scanGate) =>
      bindLifted(`() => (${gate.tooltip})`, { scanGate, t: (key) => key })();

    assert.equal(
      hover({ available: true, tooltip: '' }),
      'management.gameDetection.checkingProcessedLogs',
      'the setup status is the outstanding one, so the hover names it'
    );
    assert.equal(
      hover({ available: false, tooltip: CHECKING_KEY }),
      CHECKING_KEY,
      'the scan gate is the outstanding one, so its own sentence wins'
    );
  }
});
