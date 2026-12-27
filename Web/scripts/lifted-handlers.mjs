import assert from 'node:assert/strict';
import ts from 'typescript';
import { appFile } from './component-tree.mjs';
import { failedAttempt, shownText, slot } from './failure-attempt.mjs';
import { collectNodes, parseSource, shippedTsx } from './source-contracts.mjs';
import {
  bindLifted,
  compileTree,
  english,
  englishI18n,
  heldFunction,
  importsOf,
  inert,
  liftConstArrow,
  moduleUrl
} from './transpile-module.mjs';

export { english };

/**
 * Handlers that ship inside a component, lifted out of their files and run with the names they read
 * bound by the test: where a call sits, the sign-in dialog's handlers, the access settings' Save,
 * and what any lifted handler reads for a name its test leaves out.
 */

/** True for a declaration that holds a function, directly or through `useCallback`-style wrapping. */
const holdsFunction = (node) =>
  ts.isVariableDeclaration(node) &&
  node.initializer !== undefined &&
  heldFunction(node.initializer) !== null;

/**
 * The name of the handler `node` sits in: the outermost declaration around it that holds a
 * function, leaving out one declared at the top of the file (the component itself) unless no other
 * holds it.
 */
const handlerOf = (node, source) => {
  const holders = [];
  for (let at = node.parent; at !== undefined; at = at.parent)
    if (holdsFunction(at)) holders.push(at);
  const inner = holders.filter((holder) => holder.parent.parent.parent !== source);
  return (inner.at(-1) ?? holders.at(-1))?.name.getText(source);
};

/**
 * Every call in a shipped `.tsx` file of a listed method on a listed receiver.
 *
 * @param {Record<string, string[]>} receivers Receiver name (`authService`) to its method names.
 * @returns {{ file: string, handler: string | undefined, method: string }[]} The file relative to
 *   `Web/`, the handler the call sits in, and the method called.
 */
export const handlerCalls = (receivers) =>
  shippedTsx()
    .filter(({ shown }) => shown.startsWith('Web/src/'))
    .flatMap(({ shown, text }) => {
      const source = parseSource(shown, text);
      return collectNodes(
        source,
        (node) =>
          ts.isCallExpression(node) &&
          ts.isPropertyAccessExpression(node.expression) &&
          Object.hasOwn(receivers, node.expression.expression.getText(source)) &&
          receivers[node.expression.expression.getText(source)].includes(node.expression.name.text)
      ).map((call) => ({
        file: shown.slice('Web/'.length),
        handler: handlerOf(call, source),
        method: call.expression.name.text
      }));
    });

/**
 * What a lifted handler of `file` reads for a name its test does not bind, to pass as `bindLifted`'s
 * `unbound`: the shipped export when `file` imports the name from a module under `src/utils`,
 * compiled with `aliases`, and the `inert` stand-in for any other name. A handler that comes to call
 * another helper then still runs it as it ships.
 *
 * @param {string} file The component, relative to `Web/`.
 * @param {Record<string, string>} [aliases] Import alias to the data URL that replaces it; by
 *   default the app's `@/i18n` answers in English.
 * @returns {Promise<(name: string) => unknown>} The value each left-out name reads.
 */
export const shippedUtils = async (file, aliases = { '@/i18n': englishI18n }) => {
  const values = new Map();
  for (const { local, from, exported } of importsOf(file)) {
    const source = appFile(from, file);
    if (source?.startsWith('src/utils/') && source.endsWith('.ts')) {
      const moduleAliases =
        source === 'src/utils/saveQueue.ts'
          ? {
              '@services/auth.service': moduleUrl('export default { sessionId: null };'),
              ...aliases
            }
          : aliases;
      values.set(local, (await import(await compileTree(`../${source}`, moduleAliases)))[exported]);
    }
  }
  return (local) => values.get(local) ?? inert();
};

const SIGN_IN = 'src/components/modals/auth/AuthenticationModal.tsx';

const { requiresApiKey, usesOidc } = await import(await compileTree('../src/utils/accountMode.ts'));
const { validateAccountCredentials } = await import(
  await compileTree('../src/utils/accountCredentials.ts')
);
const { isUnansweredError } = await import(
  await compileTree('../src/utils/error.ts', { '@/i18n': englishI18n })
);

/**
 * The sign-in dialog's state and the names its handlers read, with `overrides` replacing any. Moved
 * from `test-sign-in-dialog-failures-shown.mjs`.
 */
export const signInDialog = (overrides = {}) => {
  const shown = slot(null);
  const refused = slot(false);
  const bindings = {
    authenticateInProgressRef: { current: false },
    requiresApiKey,
    usesOidc,
    accountMode: 'password',
    apiKey: '',
    username: 'owner',
    password: 'secret',
    setAuthError: shown.set,
    setSignInRefused: refused.set,
    setAuthenticating: () => undefined,
    startingService: null,
    setStartingService: () => undefined,
    guestModeLocked: false,
    setCheckingDataAvailability: () => undefined,
    setDataAvailable: () => undefined,
    onAuthComplete: () => assert.fail('a failed attempt completed the sign-in'),
    authService: {
      checkAuth: async () => ({ hasData: true }),
      startLogin: async () => {
        throw new Error('The identity service did not answer');
      }
    },
    authLogin: async () => ({
      success: false,
      message: 'Wrong username or password',
      refused: true
    }),
    authStartGuest: async () => ({
      success: false,
      message: 'Guest sessions are full',
      refused: true
    }),
    failedAttempt,
    getErrorMessage: (error) => error.message,
    t: (key) => key,
    ...overrides
  };
  const run = (name) => bindLifted(liftConstArrow(SIGN_IN, name), bindings);
  bindings.checkDataAvailability = run('checkDataAvailability');
  return { run, shown: () => shown.value?.text, refused };
};

/** The stage key the server answers an unconfirmed switch with. */
export const CONFIRM_KEY = 'accessSetup.wipeConfirm.required';

/** Stands in for the client's API error: `save` reads only its `body`. */
export class ApiError extends Error {
  constructor(body) {
    super(body.error);
    this.body = body;
  }
}

/**
 * Save on the access settings with sign-in being turned off, its request answered by `answer`.
 * `bindings` replaces any name the save reads, for a case that walks another path of it, and
 * `unbound` answers a name neither binds (`bindLifted`'s `unbound`). Moved from
 * `test-access-setup-wipe-confirm.mjs`.
 */
export const saveHarness = (answer, bindings = {}, unbound = undefined) => {
  const calls = { requests: [], errors: [], wipeErrors: [], wipeCounts: [], closed: 0 };
  const values = { mode: 'unauthenticated', apiKey: 'key' };
  const save = bindLifted(
    liftConstArrow('src/components/initialization/AccessSetup.tsx', 'save'),
    {
      busy: false,
      modeBlocked: false,
      apiKey: 'key',
      setError: (update) => calls.errors.push(shownText(update)),
      failedAttempt,
      setWipeError: (update) => calls.wipeErrors.push(shownText(update)),
      setWipeCount: (count) => calls.wipeCounts.push(count),
      ApiError,
      ACCOUNT_WIPE_CONFIRM_KEY: CONFIRM_KEY,
      t: (key) => key,
      needsLocalPassword: false,
      validateAccountCredentials,
      setLocalErrors: () => undefined,
      setLocalCheckAttempt: () => undefined,
      setLocalPassword: () => undefined,
      setLocalConfirm: () => undefined,
      needsSignIn: false,
      setBusy: () => undefined,
      authService: {
        configureAccess: async (request) => {
          calls.requests.push(request);
          return answer(request);
        }
      },
      authenticationSetupRequired: false,
      accountMode: 'apiKeyPassword',
      signInModeFromEnvironment: false,
      oidc: false,
      credentialsNeeded: false,
      selectedConnected: undefined,
      allowedSubjects: '',
      mode: 'unauthenticated',
      acknowledged: true,
      setPassword: () => undefined,
      setClientSecret: () => undefined,
      setPrivateKey: () => undefined,
      setApiKey: () => undefined,
      refreshAuth: async () => undefined,
      refreshSetupStatus: async () => undefined,
      changeStep: () => undefined,
      startTest: async () => undefined,
      pendingLoginKind: null,
      onClose: () => {
        calls.closed += 1;
      },
      getErrorMessage: (error) => error.message,
      ...(unbound ? {} : { getChangeErrorMessage: (error) => error.message }),
      isUnansweredError,
      formValues: values,
      formValuesRef: { current: values },
      ...bindings
    },
    {},
    unbound
  );
  return { save, calls };
};

export const PASSWORD = 'Correct-horse-9';

/**
 * The access setup form with `mode` picked and the local password filled in. `switchMode` answers
 * each mode request and may type into the form meanwhile; `storePassword` can fail the first
 * request, and `status` replaces the sign-in state the form reads back.
 */
export const openForm = ({ mode = 'password', switchMode, storePassword, status }) => {
  const server = { password: null };
  const requests = [];
  const shown = { ownerPasswordEnabled: false, error: null, wipeError: null, wipeCount: null };
  const values = {
    current: {
      mode,
      apiKey: 'key',
      displayName: '',
      localUsername: ' owner ',
      localPassword: PASSWORD,
      localConfirm: PASSWORD
    }
  };
  const type = (change) => {
    values.current = { ...values.current, ...change };
  };
  const asksForPassword = () => !shown.ownerPasswordEnabled;
  let closed = 0;
  const save = async (confirmedCount) => {
    const clicked = values.current;
    const run = saveHarness(undefined, {
      ...clicked,
      formValues: clicked,
      formValuesRef: values,
      t: english,
      accountMode: 'oidc',
      needsLocalPassword: asksForPassword(),
      setLocalPassword: (localPassword) => type({ localPassword }),
      setLocalConfirm: (localConfirm) => type({ localConfirm }),
      setWipeCount: (count) => {
        shown.wipeCount = count;
      },
      authService: {
        setMainAdminPassword: async (_key, username, password) => {
          requests.push(['password', username]);
          await storePassword?.(type, server);
          if (server.password !== null)
            throw new ApiError({
              error:
                'Local credentials are already set; to change the password, restart the container and run docker exec -it lancache-manager /scripts/reset-main-admin-password.sh on the host'
            });
          server.password = password;
        },
        configureAccess: async (request) => {
          requests.push(['mode', request.confirmedAccountCount]);
          return switchMode(requests.filter(([name]) => name === 'mode').length, type);
        }
      },
      refreshAuth: async () => {
        const answer =
          status === undefined ? { ownerPasswordEnabled: server.password !== null } : status;
        if (answer) shown.ownerPasswordEnabled = answer.ownerPasswordEnabled;
        return answer;
      }
    });
    await run.save(confirmedCount);
    if (run.calls.errors.length > 0) shown.error = run.calls.errors.at(-1);
    if (run.calls.wipeErrors.length > 0) shown.wipeError = run.calls.wipeErrors.at(-1);
    closed += run.calls.closed;
  };
  return { save, type, requests, shown, server, asksForPassword, closed: () => closed };
};
