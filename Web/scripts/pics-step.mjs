import React from 'react';
import { hookStore } from './component-hooks.mjs';
import { withStubs } from './component-tree.mjs';
import { make } from './transpile-module.mjs';

/**
 * The setup wizard's depot step drawn on a hook store with every import standing in. Its props and
 * the API service record every call, so a press counts whether the step starts the crawl itself or
 * hands the request to the wizard through a prop.
 */

const STEP = 'src/components/initialization/steps/PicsProgressStep.tsx';
export const BUILDING = 'initialization.picsProgress.building';
export const USE_GITHUB = 'initialization.picsProgress.cancelUseGithub';
/** The props the wizard hands the step today; a call to any other prop is a new request. */
export const WIZARD_PROPS = ['onComplete', 'onProcessingStateChange', 'onCancel'];
export const CANCEL_CALL = 'cancelSteamKitRebuild';

/** What the step holds while a crawl runs (`GET /api/depots/rebuild/progress`). */
export const running = {
  isProcessing: true,
  status: 'running',
  totalApps: 5000,
  processedApps: 2000,
  totalBatches: 10,
  processedBatches: 4,
  progressPercent: 40,
  depotMappingsFound: 1200,
  crawlIntervalHours: 1,
  crawlIncrementalMode: true,
  errorMessage: null
};

/** The step drawn on `progress`, with every prop and API call it makes recorded in `calls`. */
export const mountStep = (progress) => {
  const { hooks, draw } = hookStore();
  const calls = [];
  const recorder = (prefix) =>
    new Proxy(
      {},
      {
        get: (_target, name) =>
          typeof name === 'string'
            ? (...args) => {
                calls.push(`${prefix}.${name}`);
                return Promise.resolve(args[0]);
              }
            : undefined
      }
    );
  const Step = make(
    STEP,
    'PicsProgressStep',
    withStubs(STEP, {
      React: { ...React, ...hooks },
      ...hooks,
      useTranslation: () => ({ t: (key) => key }),
      usePicsProgress: () => ({ progress }),
      ApiService: recorder('api'),
      getErrorMessage: (error) => String(error)
    })
  );
  const props = recorder('props');
  return { calls, shown: () => draw(() => Step(props)) };
};

// A control the person can press: a button's onClick, or a box's onRetry and the like.
export const handlersOf = (element) =>
  Object.entries(element.props)
    .filter(([prop, value]) => /^on[A-Z]/.test(prop) && typeof value === 'function')
    .map(([, value]) => value);
