import assert from 'node:assert/strict';
import test from 'node:test';
import { eventHub, heldPage, mount } from './component-hooks.mjs';
import { buttonLabeled, textsIn } from './component-tree.mjs';
import { ApiError, failedAttempt } from './failure-attempt.mjs';
import { appTranslator, compileToUrl } from './transpile-module.mjs';

/**
 * When GET /api/depots/status reports an unreadable PICS JSON file through jsonFile.stageKey,
 * DepotInitStep shows the localized message inside the status box and keeps the Continue choice
 * hidden. When the file is missing with no stageKey, no unreadable message is shown.
 */

const { STATUS_SURFACE_CLASSES, VARIANT_BY_STATUS } = await import(
  await compileToUrl('../src/utils/statusVariant.ts')
);

const UNREADABLE_KEY = 'errors.depot.fileUnreadable';

const mountStep = async (t, status, language = 'en') => {
  t.mock.timers.enable({ apis: ['setTimeout', 'setInterval', 'Date'] });
  const hub = eventHub();
  const translate = appTranslator.getFixedT(language);
  const translation = { t: (key, values) => translate(key, values) };
  let page;
  const { draw, unmount } = mount(
    'src/components/initialization/steps/DepotInitStep.tsx',
    'DepotInitStep',
    {
      STATUS_SURFACE_CLASSES,
      VARIANT_BY_STATUS,
      ApiError,
      failedAttempt,
      useTranslation: () => translation,
      useSignalR: () => hub,
      isAbortError: () => false,
      getErrorMessage: String,
      getChangeErrorMessage: String,
      formatCount: String,
      formatPercent: String,
      ApiService: {
        getPicsStatus: async () => status,
        triggerSteamKitRebuild: () => page.held('generate')(),
        downloadPrecreatedDepotData: () => page.held('download')()
      }
    }
  );
  const nothing = () => undefined;
  const props = {
    picsData: status,
    hideOptions: false,
    onGenerateOwn: nothing,
    onContinue: nothing,
    onComplete: nothing
  };
  page = heldPage(() => draw(props), unmount);
  await page.settle();
  const close = () => {
    unmount();
    t.mock.timers.reset();
  };
  return { ...page, translate, close };
};

test('DepotInitStep displays jsonFile.stageKey for an unreadable file and hides Continue', async (t) => {
  for (const language of ['en', 'zh']) {
    const status = {
      isScanning: false,
      jsonFile: { exists: false, totalMappings: 0, stageKey: UNREADABLE_KEY },
      database: { totalMappings: 3 },
      steamKit2: { isReady: false }
    };
    const step = await mountStep(t, status, language);
    try {
      const tree = step.drawOnce();
      const texts = textsIn(tree);
      const expected = step.translate(UNREADABLE_KEY);
      assert.ok(
        texts.includes(expected),
        `${language}: expected status box to show "${expected}", got: ${JSON.stringify(texts)}`
      );
      assert.equal(
        buttonLabeled(tree, step.translate('initialization.depotInit.update')),
        undefined,
        `${language}: Continue button must stay hidden for an unreadable file`
      );
    } finally {
      step.close();
    }
  }
});

test('DepotInitStep omits the unreadable message when jsonFile has no stageKey', async (t) => {
  const status = {
    isScanning: false,
    jsonFile: { exists: false, totalMappings: 0, stageKey: null },
    database: { totalMappings: 3 },
    steamKit2: { isReady: false }
  };
  const step = await mountStep(t, status, 'en');
  try {
    const texts = textsIn(step.drawOnce());
    assert.ok(!texts.includes(step.translate(UNREADABLE_KEY)));
  } finally {
    step.close();
  }
});
