import { createComponent, reactUrl } from './component-hooks.mjs';
import { compileToUrl, moduleUrl } from './transpile-module.mjs';

/**
 * The shipped `useEpicMappingRun` on a stub React, a stub hub and a stub api, with the server it reads. Moved
 * unchanged from `test-epic-mapping-run.mjs`.
 */

const hubUrl = moduleUrl(`
const handlers = new Map();
const hub = {
  on: (event, handler) => { handlers.set(event, [...(handlers.get(event) ?? []), handler]); },
  off: (event, handler) => { handlers.set(event, (handlers.get(event) ?? []).filter((entry) => entry !== handler)); }
};
globalThis.__resetHub = () => handlers.clear();
globalThis.__emit = (event, payload) => { (handlers.get(event) ?? []).slice().forEach((handler) => handler(payload)); };
export const useSignalR = () => { hub.isConnected = globalThis.__socketLive; return hub; };
`);
await import(hubUrl);

const apiStubUrl = moduleUrl(`
export default {
  getEpicScheduleStatus: async () => {
    const server = globalThis.__server;
    server.scheduleReads += 1;
    // The answer is what the server held when the read arrived, also when it reaches the browser later.
    const answer = server.schedule;
    if (server.scheduleGate) await server.scheduleGate;
    if (server.scheduleFailing) throw new Error('schedule status unavailable');
    return answer;
  },
  getTrackedOperation: async (id) => {
    const server = globalThis.__server;
    server.trackedReads.push(id);
    if (server.trackedGate) await server.trackedGate;
    return server.tracked;
  },
  getEpicMappingAuthStatus: async () => {
    const server = globalThis.__server;
    server.authReads += 1;
    if (server.authFailing) throw new Error('auth status unavailable');
    return server.auth;
  }
};
`);

const { useEpicMappingRun, describeEpicMappingRun } = await import(
  await compileToUrl('../src/hooks/useEpicMappingRun.ts', {
    react: reactUrl,
    '@services/api.service': apiStubUrl,
    '@contexts/SignalRContext/useSignalR': hubUrl,
    './useReconnectRefetch': await compileToUrl('../src/hooks/useReconnectRefetch.ts', {
      react: reactUrl
    }),
    './useTimeoutCallback': await compileToUrl('../src/hooks/useTimeoutCallback.ts', {
      react: reactUrl
    })
  })
);

export { describeEpicMappingRun };

export const settle = () => new Promise((resolve) => setTimeout(resolve, 0));

export const startServer = (schedule) => {
  globalThis.__resetHub();
  globalThis.__socketLive = true;
  globalThis.__server = {
    scheduleReads: 0,
    scheduleFailing: false,
    scheduleGate: null,
    // The server leaves a null operation id out of the answer, so the default sends no key.
    schedule: { isProcessing: false, progressPercent: 0, ...schedule },
    trackedReads: [],
    trackedGate: null,
    tracked: null,
    authReads: 0,
    authFailing: false,
    auth: { isAuthenticated: true, gamesDiscovered: 0 }
  };
  return globalThis.__server;
};

export const mount = async (armed = false) => {
  const component = createComponent();
  let isArmed = armed;
  let isAccepted = false;
  let out = null;
  const render = () => {
    out = component.render(() => useEpicMappingRun(isArmed, isAccepted));
    return out;
  };
  render();
  await settle();
  render();
  return {
    render,
    arm: (value) => {
      isArmed = value;
      render();
      render();
    },
    // The server answered the sent code: the sign-in is saved and its mapping was handed off.
    accept: (value) => {
      isAccepted = value;
      render();
      render();
    },
    phase: () => {
      const result = render();
      return (result.run ?? result).phase;
    },
    clear: () => {
      out.clear?.();
      render();
    },
    reconnect: async () => {
      globalThis.__socketLive = false;
      render();
      globalThis.__socketLive = true;
      render();
      await settle();
    }
  };
};

export const started = (operationId) => ({
  serviceKey: 'epic',
  operationId,
  stageKey: 'signalr.epicMapping.starting',
  context: null
});
export const progress = (operationId, percentComplete) => ({
  serviceKey: 'epic',
  operationId,
  status: 'running',
  stageKey: 'signalr.epicMapping.applyingMappings',
  percentComplete,
  context: null
});
export const complete = (operationId, ending) => ({
  serviceKey: 'epic',
  operationId,
  success: ending === 'done',
  stageKey: ending === 'done' ? 'signalr.epicMapping.completed' : 'signalr.epicMapping.failed',
  percentComplete: 100,
  error: null,
  context: null,
  canceled: false,
  status: ending === 'done' ? 'completed' : 'failed'
});
