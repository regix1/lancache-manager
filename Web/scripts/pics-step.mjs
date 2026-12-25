import React from 'react';
import { advanceSeconds, eventHub, heldPage, hookStore, mount } from './component-hooks.mjs';
import { buttonLabeled, elementsIn, ERROR_COLORS, withStubs } from './component-tree.mjs';
import { ApiError, failedAttempt } from './failure-attempt.mjs';
import { deferred } from './login-hook-drivers.mjs';
import { compileToUrl, make } from './transpile-module.mjs';

const { STATUS_SURFACE_CLASSES, VARIANT_BY_STATUS } = await import(
  await compileToUrl('../src/utils/statusVariant.ts')
);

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

/** What the step holds once that crawl failed: the last read of the run, no longer processing. */
export const failed = { ...running, isProcessing: false, status: 'failed' };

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
      usePicsProgress: () => ({
        progress,
        dropProgressReads: () => undefined,
        refreshProgress: async () => undefined
      }),
      ApiService: recorder('api'),
      getErrorMessage: (error) => String(error),
      getChangeErrorMessage: (error) => String(error),
      failedAttempt: (text) => ({ attempt: 1, text }),
      STATUS_SURFACE_CLASSES,
      VARIANT_BY_STATUS
    })
  );
  const props = recorder('props');
  return { calls, shown: () => draw(() => Step(props)) };
};

const RETRY = 'common.retry';

/**
 * The depot step drawn on whatever `box.progress` holds, with the rebuild request held. A test that
 * draws it over the shipped provider passes that provider's value as `usePicsProgress`, and the
 * held `rebuild` it also hands the provider.
 */
export const mountRetryStep = (
  box,
  {
    usePicsProgress = () => ({
      progress: box.progress,
      dropProgressReads: () => undefined,
      refreshProgress: async () => undefined
    }),
    rebuild = deferred()
  } = {}
) => {
  const { hooks, draw } = hookStore();
  const Step = make(
    STEP,
    'PicsProgressStep',
    withStubs(STEP, {
      React: { ...React, ...hooks },
      ...hooks,
      useTranslation: () => ({ t: (key) => key }),
      usePicsProgress,
      ApiService: { triggerSteamKitRebuild: () => rebuild.promise },
      getErrorMessage: (error) => String(error),
      getChangeErrorMessage: (error) => String(error),
      failedAttempt: (text) => ({ attempt: 1, text }),
      STATUS_SURFACE_CLASSES,
      VARIANT_BY_STATUS
    })
  );
  const shown = () => draw(() => Step({}));
  return { rebuild, shown, retry: () => buttonLabeled(shown(), RETRY) };
};

/**
 * The depot step drawn on `initialProgress` with each cancel request held and counted, and the
 * wizard's `onCancel` counted. Moved from `test-pics-step-cancel-failure.mjs`; `bindings` replaces
 * any of its stand-ins (an `ApiError` class, an `ApiService` that answers Retry), and `props` adds
 * to the props the wizard hands it.
 */
export const mountCancelStep = (initialProgress, bindings = {}, props = {}) => {
  const { hooks, draw, unmount } = hookStore();
  let progress = initialProgress;
  let pendingCancel = null;
  let apiCancelCount = 0;
  let wizardCancelCount = 0;

  const Step = make(
    STEP,
    'PicsProgressStep',
    withStubs(STEP, {
      React: { ...React, ...hooks },
      ...hooks,
      failedAttempt,
      useTranslation: () => ({ t: (key) => key }),
      usePicsProgress: () => ({
        progress,
        dropProgressReads: () => undefined,
        refreshProgress: () => Promise.resolve()
      }),
      ApiService: {
        cancelSteamKitRebuild: () => {
          apiCancelCount += 1;
          pendingCancel = deferred();
          return pendingCancel.promise;
        },
        triggerSteamKitRebuild: () => new Promise(() => undefined)
      },
      getErrorMessage: (error) => (error instanceof Error ? error.message : String(error)),
      getChangeErrorMessage: (error) => (error instanceof Error ? error.message : String(error)),
      ApiError,
      STATUS_SURFACE_CLASSES,
      VARIANT_BY_STATUS,
      ...bindings
    })
  );

  const shown = () =>
    draw(() =>
      Step({
        onComplete: () => undefined,
        onCancel: () => {
          wizardCancelCount += 1;
        },
        ...props
      })
    );

  const cancelButton = (tree) =>
    elementsIn(tree).find((el) => el.type?.name === 'Button' && el.props.color === 'stop');

  const alertsIn = (tree) =>
    elementsIn(tree).filter(
      (el) =>
        el.props?.role === 'alert' ||
        (el.type?.name === 'Alert' && ERROR_COLORS.includes(el.props.color))
    );

  return {
    shown,
    cancelButton,
    alertsIn,
    pendingCancel: () => pendingCancel,
    apiCancelCount: () => apiCancelCount,
    wizardCancelCount: () => wizardCancelCount,
    setProgress: (next) => {
      progress = next;
    },
    unmount
  };
};

/**
 * A server with one crawl slot: a start begins a crawl, a cancel stops it or answers 404. Moved from
 * `test-pics-step-cancel-during-retry-start.mjs`.
 */
export const crawlServer = () => {
  const server = { crawlRunning: false, held: [] };
  const hold = (answer) => {
    const reply = deferred();
    server.held.push({ reply, answer });
    return reply.promise;
  };
  server.api = {
    triggerSteamKitRebuild: () =>
      hold(() => {
        server.crawlRunning = true;
        return { started: true, rebuildInProgress: false };
      }),
    cancelSteamKitRebuild: () =>
      hold(() => {
        if (!server.crawlRunning) {
          throw new ApiError({
            message: 'No active rebuild to cancel',
            status: 404,
            kind: 'http',
            body: { error: 'No active rebuild to cancel', stageKey: 'errors.depot.noActiveRebuild' }
          });
        }
        server.crawlRunning = false;
        return undefined;
      })
  };
  /** Answers one held request the way the server would at that moment. */
  server.answer = (request) => {
    server.held.splice(server.held.indexOf(request), 1);
    try {
      request.reply.resolve(request.answer());
    } catch (error) {
      request.reply.reject(error);
    }
  };
  return server;
};

const CONTEXT = 'src/contexts/PicsProgressContext.tsx';

/**
 * The provider for a signed-in admin whose page restored `cached`, with every read held. Moved from
 * `test-depot-push-drops-older-read.mjs`; `api` is the API service it is handed.
 */
export const mountProgress = (cached, api = { getFetchOptions: () => ({}) }) => {
  const { hooks, draw, unmount } = hookStore();
  const hub = eventHub();
  const reads = [];
  const PicsProgress = make(
    CONTEXT,
    'PicsProgressProvider',
    withStubs(CONTEXT, {
      React: { ...React, ...hooks },
      ...hooks,
      useSignalR: () => hub,
      useAuth: () => ({ authMode: 'authenticated', isLoading: false }),
      useReconnectRefetch: () => undefined,
      ApiService: api,
      PicsProgressContext: { Provider: 'Provider' },
      sessionStore: { getJSON: () => cached, setItem: () => undefined },
      fetch: () => {
        const read = deferred();
        reads.push(read);
        return read.promise;
      }
    })
  );
  const shown = () => draw(() => PicsProgress({ children: null })).props.value;
  return { hub, reads, shown, unmount };
};

// A control the person can press: a button's onClick, or a box's onRetry and the like.
export const handlersOf = (element) =>
  Object.entries(element.props)
    .filter(([prop, value]) => /^on[A-Z]/.test(prop) && typeof value === 'function')
    .map(([, value]) => value);

/** What the server answers about the depot data while a scan runs (`GET /api/depots/status`). */
export const SCANNING = {
  steamKit2: { isRebuildRunning: true },
  database: { totalMappings: 42 }
};

/**
 * The setup's depot step (`DepotInitStep`) on a server whose scan runs, with its first status read,
 * each Generate request and each download held. Moved from
 * `test-setup-depot-after-canceled-scan.mjs`.
 */
export const openDepotStep = async (t, hideOptions) => {
  t.mock.timers.enable({ apis: ['setTimeout', 'setInterval', 'Date'] });
  const hub = eventHub();
  const translation = { t: (key) => key };
  const server = { status: SCANNING, statusReads: 0, completed: 0 };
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
        getPicsStatus: async () => {
          server.statusReads += 1;
          return server.statusReads === 1 ? page.held('status')() : server.status;
        },
        triggerSteamKitRebuild: () => page.held('generate')(),
        downloadPrecreatedDepotData: () => page.held('download')()
      }
    }
  );
  const nothing = () => undefined;
  const onComplete = () => {
    server.completed += 1;
  };
  const props = {
    picsData: null,
    hideOptions,
    onGenerateOwn: nothing,
    onContinue: nothing,
    onComplete
  };
  page = heldPage(() => draw(props), unmount);
  await page.settle();
  const held = (name) => page.reads.filter(({ api }) => api === name);
  const refuse = async () => {
    const [download] = held('download');
    page.reads.splice(page.reads.indexOf(download), 1);
    const body = { stageKey: 'errors.conflict.duplicate' };
    download.reject(
      new ApiError({ message: 'conflict', status: 409, kind: 'conflict', body, cause: body })
    );
    await page.settle();
  };
  const deliver = async (event, body) => {
    hub.deliver(event, body);
    await page.settle();
  };
  const wait = (seconds) => advanceSeconds(t, seconds, nothing, () => page.settle());
  const close = () => {
    unmount();
    t.mock.timers.reset();
  };
  return { ...page, hub, server, held, refuse, deliver, wait, close };
};
