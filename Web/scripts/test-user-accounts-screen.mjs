import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { renderToStaticMarkup } from 'react-dom/server';
import ts from 'typescript';
import { hookStore, turns } from './component-hooks.mjs';
import { buttonLabeled, elementsIn, ofType, withStubs } from './component-tree.mjs';
import { ApiError, assertOk, failedAttempt, isUnansweredError } from './failure-attempt.mjs';
import { deferred } from './login-hook-drivers.mjs';
import { LOST_ANSWERS } from './lost-answers.mjs';
import { reply } from './sign-out-auth-service.mjs';
import { collectNodes, declaredValue, make, parseSource } from './transpile-module.mjs';

/**
 * Accounts are one filter of the Users list, and a picked account opens its detail pane. The pane
 * is assembled out of components that already exist. It leaves out the actions the server refuses:
 * the primary admin gets no Disable button and no menu, and your own account keeps Edit but loses
 * Disable and Delete.
 */

const USER_FOLDER = 'src/components/features/user/';

const detailFile = parseSource(`${USER_FOLDER}AccountDetail.tsx`);
const dialogsFile = parseSource(`${USER_FOLDER}AccountDialogs.tsx`);
const userTabFile = parseSource(`${USER_FOLDER}UserTab.tsx`);
const accountsHookFile = parseSource(`${USER_FOLDER}useUserAccounts.ts`);

const importedNamesByModule = (sourceFile) => {
  const byModule = new Map();
  for (const statement of sourceFile.statements) {
    if (!ts.isImportDeclaration(statement) || !ts.isStringLiteral(statement.moduleSpecifier)) {
      continue;
    }
    const names = [];
    const clause = statement.importClause;
    if (clause?.name) {
      names.push(clause.name.text);
    }
    if (clause?.namedBindings && ts.isNamedImports(clause.namedBindings)) {
      for (const element of clause.namedBindings.elements) {
        names.push(element.name.text);
      }
    }
    byModule.set(statement.moduleSpecifier.text, names);
  }
  return byModule;
};

const jsxTagName = (node) => {
  const opening = ts.isJsxElement(node) ? node.openingElement : node;
  return opening.tagName.getText();
};

const renderedTags = (sourceFile) =>
  new Set(
    collectNodes(
      sourceFile,
      (node) => ts.isJsxElement(node) || ts.isJsxSelfClosingElement(node)
    ).map(jsxTagName)
  );

/** The shipped account pane, rendered for the viewer signed in as `viewerId`. */
const renderAccountDetail = (account, viewerId) => {
  const PaneHeader = make('src/components/common/PaneHeader.tsx', 'PaneHeader', { React });
  const AccountDetail = make(`${USER_FOLDER}AccountDetail.tsx`, 'AccountDetail', {
    React,
    useState: React.useState,
    useMemo: React.useMemo,
    useTranslation: () => ({ t: (key) => key }),
    useAuth: () => ({ accountId: viewerId }),
    useReaderClock: () => ({}),
    formatTimestamp: () => 'created',
    formatLastSeen: () => 'last seen',
    PaneHeader,
    Button: ({ children }) => React.createElement('button', { 'data-action': 'button' }, children),
    // The menu's items render in place, so the markup lists every item the menu would hold.
    RowActionsMenu: ({ children }) =>
      React.createElement(
        'menu',
        null,
        children(() => undefined)
      ),
    ActionMenuItem: ({ children }) => React.createElement('li', null, children),
    ActionMenuDivider: () => null
  });
  return renderToStaticMarkup(
    React.createElement(AccountDetail, {
      account: {
        id: 'account-a',
        username: 'alice',
        isMainAdmin: false,
        isDisabled: false,
        createdAtUtc: '2026-01-01T00:00:00Z',
        lastLoginAtUtc: null,
        ...account
      },
      accountActions: {
        onEdit: () => undefined,
        onSetDisabled: () => undefined,
        onDelete: () => undefined,
        disablingAccountId: null
      }
    })
  );
};

test('the account pane is built from the shared components, not new ones', () => {
  const required = [
    [detailFile, '@components/ui/RowActionsMenu', ['RowActionsMenu']],
    [detailFile, '@components/ui/ActionMenu', ['ActionMenuItem']],
    [detailFile, '@components/ui/Button', ['Button']],
    [dialogsFile, '@components/common/ConfirmationModal', ['ConfirmationModal']],
    [dialogsFile, '@components/ui/Modal', ['Modal']],
    [userTabFile, '@components/ui/ManagerCard', ['EmptyState']],
    [userTabFile, '@components/common/ListRowSkeleton', ['ListRowSkeleton']],
    [userTabFile, '@components/common/PaneSkeleton', ['PaneSkeleton']],
    [userTabFile, '@components/ui/Badge', ['Badge']]
  ];

  for (const [sourceFile, module, names] of required) {
    const imported = importedNamesByModule(sourceFile).get(module);
    assert.ok(imported, `${sourceFile.fileName} does not import from ${module}`);
    for (const name of names) {
      assert.ok(imported.includes(name), `${name} is not imported from ${module}`);
    }
  }

  // A second menu, dialog or empty state declared here would defeat the point of the imports
  // above, so nothing in these files may declare one.
  for (const sourceFile of [detailFile, dialogsFile]) {
    const declaredNames = collectNodes(
      sourceFile,
      (node) => ts.isVariableDeclaration(node) && ts.isIdentifier(node.name)
    ).map((node) => node.name.text);
    for (const name of declaredNames) {
      assert.ok(
        !/^(ActionMenu|RowActionsMenu|EmptyState|LoadingState|ConfirmationModal|Modal|Badge)/.test(
          name
        ),
        `${sourceFile.fileName} declares its own ${name}`
      );
    }
  }
});

test('the accounts list defines an empty, a loading and an error state', () => {
  const rendered = renderedTags(userTabFile);
  for (const tag of ['ListRowSkeleton', 'EmptyState', 'ErrorBlock']) {
    assert.ok(rendered.has(tag), `the Users list never renders ${tag}`);
  }

  const calls = collectNodes(accountsHookFile, (node) => ts.isCallExpression(node)).map((node) =>
    node.expression.getText()
  );
  assert.ok(calls.includes('useErrorHandler'), 'the accounts hook does not use useErrorHandler');
  assert.ok(calls.includes('notifyError'), 'the accounts hook never calls notifyError');
});

test('the primary admin account shows no account actions, and says why', () => {
  const markup = renderAccountDetail({ isMainAdmin: true }, 'someone-else');
  assert.doesNotMatch(markup, /<button/, 'the primary admin has a Disable button');
  assert.doesNotMatch(markup, /<menu/, 'the primary admin has an actions menu');
  assert.match(markup, /user\.panes\.help\.primaryAdmin/);
});

test('your own account keeps Edit and cannot be disabled or deleted', () => {
  const markup = renderAccountDetail({}, 'account-a');
  assert.doesNotMatch(markup, /<button/, 'your own account has a Disable button');
  assert.match(markup, /<li>user\.panes\.menu\.editAccount<\/li>/);
  assert.doesNotMatch(markup, /user\.panes\.menu\.deleteAccount/);
});

test("another user's account offers Disable, Edit and Delete", () => {
  const markup = renderAccountDetail({}, 'someone-else');
  assert.match(markup, /<button[^>]*>user\.accounts\.actions\.disable<\/button>/);
  assert.match(markup, /<li>user\.panes\.menu\.editAccount<\/li>/);
  assert.match(markup, /<li>user\.panes\.menu\.deleteAccount<\/li>/);
});

test('account creation and account actions contain no assignable role surface', () => {
  for (const sourceFile of [detailFile, dialogsFile, accountsHookFile, userTabFile]) {
    const source = sourceFile.getText();
    for (const removed of [
      '/role',
      'editor.role',
      'open.role',
      'actions.promote',
      'actions.demote',
      'confirm.role',
      'errors.role',
      'adminRoleReserved',
      'user.accounts.roles.admin'
    ]) {
      assert.equal(source.includes(removed), false, `${sourceFile.fileName} contains ${removed}`);
    }
  }

  assert.match(
    accountsHookFile.getText(),
    /\{ username: open\.username, password: open\.password \}/,
    'new accounts must post only username and password'
  );
  assert.match(
    detailFile.getText(),
    /primaryAdmin \? t\('user\.accounts\.mainAdmin'\) : t\('user\.accounts\.roles\.user'\)/
  );
});

test('accounts are a filter of the Users list and open the account pane', () => {
  assert.ok(declaredValue(`${USER_FOLDER}UserTab.tsx`, 'LIST_FILTERS').includes('accounts'));
  const rendered = renderedTags(userTabFile);
  assert.ok(rendered.has('AccountDetail'), 'a picked account opens nothing');
  assert.ok(rendered.has('AccountDialogs'), 'the account dialogs are not mounted');
});

const TAKEN = 'That username is already taken';
const WRONG_PASSWORD = 'The current password is incorrect.';
const PASSWORD_ROUTE = '/auth/password';

/**
 * A server that keeps a name, a password and a fingerprint for each account and decides a save as
 * `AccountsController` does, and a change of one's own password as `AuthController` does.
 * `signedInAs` is the account the page belongs to. `lose` ends the next write (`at` picks the
 * route) without an answer, after it was stored (`'stored'`), before that (`'refused'`), or to be
 * stored with the write after it (`'late'`); `hold` keeps the next answer back until the test lets
 * it go. `ended` lists the accounts whose sessions a new password ended, `writes` what was sent.
 */
const accountsServer = () => {
  const rows = [];
  const ended = [];
  const writes = [];
  let clock = 0;
  let creates = 0;
  let late = null;
  const server = {
    rows,
    ended,
    writes,
    signedInAs: null,
    lose: null,
    hold: null,
    creates: () => creates
  };
  const time = () => `2026-12-25T10:00:${String(++clock).padStart(2, '0')}Z`;
  const answerOf = (row) => ({
    ...row,
    password: undefined,
    ...(row.id === server.signedInAs ? { hasPassword: row.password !== null } : {})
  });
  server.listed = answerOf;
  const holdsName = (row, username) => row.username.toLowerCase() === username.toLowerCase();
  const taken = () => reply(409, { stageKey: 'errors.account.usernameTaken', error: TAKEN });

  server.add = (username, password, extra = {}) => {
    const row = {
      id: `account-${rows.length + 1}`,
      username,
      password,
      role: 'user',
      isMainAdmin: false,
      isDisabled: false,
      createdAtUtc: time(),
      fingerprint: `mark-${++clock}`,
      ...extra
    };
    rows.push(row);
    return row;
  };
  const create = ({ username, password }) => {
    creates += 1;
    if (rows.some((row) => holdsName(row, username.trim()))) return taken();
    return reply(201, answerOf(server.add(username.trim(), password)));
  };
  const edit = (id, request) => {
    const row = rows.find((one) => one.id === id);
    if (id === server.signedInAs && request.password != null)
      return reply(403, { stageKey: 'errors.accounts.ownPassword', error: 'own password' });
    const username = request.username.trim();
    const changedElsewhere =
      (request.expectedUpdatedAtUtc != null &&
        (row.updatedAtUtc ?? row.createdAtUtc) !== request.expectedUpdatedAtUtc) ||
      (request.expectedFingerprint != null && row.fingerprint !== request.expectedFingerprint);
    const sameValues =
      row.username === username && (request.password == null || row.password === request.password);
    if (changedElsewhere && !sameValues)
      return reply(409, { error: 'changed-elsewhere', current: answerOf(row) });
    if (rows.some((one) => one !== row && holdsName(one, username))) return taken();
    row.username = username;
    row.updatedAtUtc = time();
    row.fingerprint = `mark-${++clock}`;
    if (request.password != null) {
      row.password = request.password;
      ended.push(row.id);
    }
    return reply(200, answerOf(row));
  };
  const changePassword = ({ currentPassword, newPassword }) => {
    const row = rows.find((one) => one.id === server.signedInAs);
    if (row.password !== currentPassword)
      return reply(401, { stageKey: 'errors.password.incorrect', error: WRONG_PASSWORD });
    row.password = newPassword;
    row.updatedAtUtc = time();
    row.fingerprint = `mark-${++clock}`;
    return reply(200, { success: true, message: 'changed' });
  };
  server.fetch = async (url, { method = 'GET', body } = {}) => {
    if (method === 'GET') return reply(200, rows.map(answerOf));
    if (late) create(late);
    late = null;
    const path = String(url);
    const id = path.split('/accounts/')[1];
    const lost = server.lose && path.endsWith(server.lose.at ?? '') ? server.lose : null;
    if (lost) server.lose = null;
    const request = structuredClone(body);
    writes.push([method, path, request]);
    if (lost?.when === 'late') late = request;
    const store = () =>
      path.endsWith(PASSWORD_ROUTE)
        ? changePassword(request)
        : id
          ? edit(id, request)
          : create(request);
    const answer = lost && lost.when !== 'stored' ? null : store();
    if (lost) throw lost.failure();
    const held = server.hold;
    server.hold = null;
    if (held) await held.promise;
    return answer;
  };
  return server;
};

/** The shipped accounts hook and the shipped account dialogs, drawn together on `server`. */
const openAccountDialogs = (server) => {
  globalThis.fetch = server.fetch;
  const { hooks, draw, unmount } = hookStore();
  const hub = new Map();
  let fireReload = null;
  const useUserAccounts = make(
    `${USER_FOLDER}useUserAccounts.ts`,
    'useUserAccounts',
    withStubs(`${USER_FOLDER}useUserAccounts.ts`, {
      ...hooks,
      useTranslation: () => ({ t: (key) => key }),
      useErrorHandler: () => ({ notifyError: () => undefined }),
      useSignalR: () => ({
        on: (event, handler) => hub.set(event, handler),
        off: (event) => hub.delete(event),
        isConnected: true
      }),
      useTimeoutCallback: () => (fn) => {
        fireReload = fn;
      },
      useManagerLoading: make('src/hooks/useManagerLoading.ts', 'useManagerLoading', hooks),
      ApiService: {
        getFetchOptions: (options = {}) => options,
        getJsonFetchOptions: (body, options = {}) => ({ ...options, body }),
        handleResponse: async (response) => {
          await assertOk(response);
          return response.json();
        },
        readRefusedSave: async (response) => {
          const { error, current } = await response.json();
          return error === 'changed-elsewhere' ? current : null;
        }
      },
      getErrorMessage: (error) => error.message,
      isUnansweredError,
      ownCreateIn: make('src/utils/ownCreate.ts', 'ownCreateIn', {}),
      SAVE_TIMEOUT_MS: 30_000,
      API_BASE: '/api'
    })
  );
  const AccountDialogs = make(
    `${USER_FOLDER}AccountDialogs.tsx`,
    'AccountDialogs',
    withStubs(`${USER_FOLDER}AccountDialogs.tsx`, {
      React: { ...React, ...hooks },
      ...hooks,
      useTranslation: () => ({ t: (key) => key }),
      useAuth: () => ({ accountId: server.signedInAs }),
      useErrorHandler: () => ({ notifyError: () => undefined }),
      useHeldValue: make('src/hooks/useHeldValue.ts', 'useHeldValue', hooks),
      useRefusedSave: make('src/hooks/useRefusedSave.ts', 'useRefusedSave', { ...hooks, ApiError }),
      getChangeErrorMessage: (error) => error.message,
      failedAttempt
    })
  );
  let editor = null;
  let tree;
  const render = () => {
    tree = draw(() => {
      const { accounts, saveAccount, changeOwnPassword, deleteAccount } = useUserAccounts();
      return AccountDialogs({
        editor,
        onEditorChange: (next) => {
          editor = next;
        },
        onEditorClose: () => {
          editor = null;
        },
        confirmation: null,
        onConfirmationClose: () => undefined,
        accounts,
        saveAccount,
        changeOwnPassword,
        deleteAccount
      });
    });
    return tree;
  };
  const settle = async () => {
    for (let step = 0; step < 6; step += 1) {
      await turns(4);
      render();
    }
  };
  const nameBox = () => elementsIn(render(), {}).find((el) => el.type === 'input');
  const passwordBoxes = () => ofType(render(), 'PasswordField');
  const passwordBox = (...labels) =>
    passwordBoxes().find((el) =>
      labels.some((label) => el.props.label === `user.accounts.form.${label}`)
    );
  const type = (box, value) => {
    box.props.onChange({ target: { value } });
    render();
  };
  const saveButton = () =>
    buttonLabeled(render(), 'common.save') ??
    buttonLabeled(render(), 'user.accounts.actions.create');
  return {
    settle,
    unmount,
    open: async (account = null) => {
      editor = {
        account,
        username: account?.username ?? '',
        currentPassword: '',
        password: ''
      };
      await settle();
    },
    close: async () => {
      buttonLabeled(render(), 'common.cancel').props.onClick();
      await settle();
    },
    typeName: (value) => type(nameBox(), value),
    typePassword: (value) => type(passwordBox('newPassword', 'password'), value),
    typeCurrentPassword: (value) => type(passwordBox('currentPassword'), value),
    passwordLabels: () => passwordBoxes().map((el) => el.props.label.split('.').at(-1)),
    fixedBoxes: () => [nameBox(), ...passwordBoxes()].map((el) => el.props.readOnly === true),
    save: async () => {
      const { disabled, onClick } = saveButton().props;
      assert.equal(disabled, false, 'Save is off');
      onClick();
      await settle();
    },
    saveButton: () => saveButton().props,
    form: () => editor,
    isOpen: () => editor !== null,
    changedElsewhere: () => ofType(render(), 'ChangedElsewhereAlert').length > 0,
    putBack: async () => {
      ofType(render(), 'ChangedElsewhereAlert')[0].props.onPutBack();
      await settle();
    },
    error: () =>
      elementsIn(render(), {}).find((el) => el.props.role === 'alert')?.props.children ?? null,
    title: () => ofType(render(), 'Modal')[0]?.props.title ?? null,
    hasNameBox: () => nameBox() !== undefined,
    passwordHints: () => passwordBoxes().map((el) => el.props.hint),
    warningAlerts: () =>
      ofType(render(), 'Alert')
        .filter((el) => el.props.color === 'warning')
        .map((el) => el.props.children),
    emit: (event) => {
      hub.get(event)?.();
      fireReload?.();
    }
  };
};

/** Runs `run` with the page's dialogs on a server that has alice, whose account the page lists. */
const onAccountsPage = async (run) => {
  const { fetch: shippedFetch, window: shippedWindow } = globalThis;
  // An answer 401 makes the page read its sign-in status again, through an event on the window.
  globalThis.window = new EventTarget();
  const server = accountsServer();
  const alice = server.add('alice', 'alice-password');
  const page = openAccountDialogs(server);
  try {
    await page.settle();
    await run({ server, page, alice });
  } finally {
    page.unmount();
    globalThis.fetch = shippedFetch;
    globalThis.window = shippedWindow;
  }
};

const heldAccounts = (server) =>
  server.rows.map(({ username, password }) => `${username}/${password}`);

/** Opens the create form, fills it and loses the answer of its save. */
const loseCreate = async ({ server, page }, when, failure) => {
  await page.open();
  page.typeName('bob');
  page.typePassword('bob-password');
  server.lose = { when, failure };
  await page.save();
  assert.equal(page.isOpen(), true, 'the lost answer closed the dialog');
  assert.notEqual(page.error(), null, 'the lost answer was not reported');
};

// The reader's own account

/**
 * Opens the edit form of alice's account, for alice herself. `sent` gives every write of the page
 * without the version an edit starts from.
 */
const onOwnAccount = (run) =>
  onAccountsPage(async ({ server, page, alice }) => {
    server.signedInAs = alice.id;
    await page.open(server.listed(alice));
    const sent = () =>
      server.writes.map(([method, path, body]) => [
        method,
        path,
        Object.fromEntries(Object.entries(body).filter(([name]) => !name.startsWith('expected')))
      ]);
    await run({ server, page, alice, sent });
  });
const OWN_ACCOUNT = '/api/accounts/account-1';
const OWN_PASSWORD = `/api${PASSWORD_ROUTE}`;

test('a new name and password on your own account are saved with the current password', async () => {
  await onOwnAccount(async ({ server, page, sent }) => {
    assert.deepEqual(page.passwordLabels(), ['currentPassword', 'newPassword']);
    assert.deepEqual(page.passwordHints(), [
      'user.accounts.form.currentPasswordHint',
      'user.accounts.form.passwordHint'
    ]);
    page.typeName('anna');
    page.typeCurrentPassword('alice-password');
    page.typePassword('new-password');
    const answer = deferred();
    server.hold = answer;
    await page.save();
    assert.deepEqual(page.fixedBoxes(), [true, true, true], 'the text can change under the save');
    answer.resolve();
    await page.settle();
    assert.equal(page.isOpen(), false, `the dialog shows ${page.error()}`);
    assert.deepEqual(heldAccounts(server), ['anna/new-password']);
    assert.deepEqual(sent(), [
      ['PUT', OWN_ACCOUNT, { username: 'anna', password: null }],
      ['POST', OWN_PASSWORD, { currentPassword: 'alice-password', newPassword: 'new-password' }]
    ]);
  });
});

test('a refused current password keeps the form open on the saved name, and the next Save stores the password', async () => {
  await onOwnAccount(async ({ server, page }) => {
    page.typeName('anna');
    page.typeCurrentPassword('mistyped');
    page.typePassword('new-password');
    await page.save();
    assert.equal(page.isOpen(), true, 'the dialog closed over a refused password');
    assert.equal(page.error(), WRONG_PASSWORD);
    assert.deepEqual(heldAccounts(server), ['anna/alice-password']);
    assert.equal(page.form().account.username, 'anna', 'the title names the old account name');
    assert.deepEqual(page.fixedBoxes(), [false, false, false], 'the text cannot be corrected');

    page.typeCurrentPassword('alice-password');
    await page.save();
    assert.equal(page.changedElsewhere(), false, "the page's own save counts as another person's");
    assert.equal(page.isOpen(), false, `the dialog shows ${page.error()}`);
    assert.deepEqual(heldAccounts(server), ['anna/new-password']);
  });
});

test('a refused name sends no password', async () => {
  await onOwnAccount(async ({ server, page, sent }) => {
    server.add('bob', 'bob-password');
    page.typeName('bob');
    page.typeCurrentPassword('alice-password');
    page.typePassword('new-password');
    await page.save();
    assert.equal(page.error(), TAKEN);
    assert.deepEqual(
      sent().map(([method]) => method),
      ['PUT']
    );
    assert.deepEqual(heldAccounts(server), ['alice/alice-password', 'bob/bob-password']);
  });
});

test('your own account that changed elsewhere sends no password and gives the typed text back', async () => {
  await onOwnAccount(async ({ server, page, alice }) => {
    page.typeName('anna');
    page.typeCurrentPassword('alice-password');
    page.typePassword('new-password');
    Object.assign(alice, { username: 'renamed', fingerprint: 'mark-of-another-window' });
    await page.save();
    assert.equal(page.changedElsewhere(), true);
    assert.deepEqual(heldAccounts(server), ['renamed/alice-password']);
    await page.putBack();
    const { username, currentPassword, password } = page.form();
    assert.deepEqual(
      [username, currentPassword, password],
      ['anna', 'alice-password', 'new-password']
    );
    await page.save();
    assert.equal(page.isOpen(), false, `the dialog shows ${page.error()}`);
    assert.deepEqual(heldAccounts(server), ['anna/new-password']);
  });
});

test('Save waits for the current password only when a new one is typed', async () => {
  await onOwnAccount(async ({ server, page, sent }) => {
    page.typePassword('new-password');
    assert.equal(page.saveButton().disabled, true, 'Save sends a password the server refuses');
    page.typePassword('');
    // A browser can fill the box in by itself.
    page.typeCurrentPassword('alice-password');
    page.typeName('anna');
    await page.save();
    assert.equal(page.isOpen(), false, `the dialog shows ${page.error()}`);
    assert.deepEqual(sent(), [['PUT', OWN_ACCOUNT, { username: 'anna', password: null }]]);
    assert.deepEqual(heldAccounts(server), ['anna/alice-password']);
  });
});

test('your own account without a password shows no password box', async () => {
  await onOwnAccount(async ({ server, page, alice }) => {
    alice.password = null;
    await page.open(server.listed(alice));
    assert.deepEqual(page.passwordLabels(), []);
    page.typeName('anna');
    await page.save();
    assert.equal(page.isOpen(), false, `the dialog shows ${page.error()}`);
    assert.equal(alice.username, 'anna');
  });
});

test("somebody else's account keeps its one password box and its one request", async () => {
  await onAccountsPage(async ({ server, page, alice }) => {
    server.signedInAs = server.add('owner', 'owner-password').id;
    await page.open(server.listed(alice));
    assert.deepEqual(page.passwordLabels(), ['newPassword']);
    page.typePassword('new-password');
    await page.save();
    assert.equal(page.isOpen(), false, `the dialog shows ${page.error()}`);
    assert.deepEqual(
      server.writes.map(([method, path]) => [method, path]),
      [['PUT', OWN_ACCOUNT]]
    );
    assert.deepEqual(heldAccounts(server), ['alice/new-password', 'owner/owner-password']);
  });
});

test('a lost answer to your own new password keeps the form open, and Save sends it again', async () => {
  for (const [reason, failure] of Object.entries(LOST_ANSWERS)) {
    await onOwnAccount(async ({ server, page }) => {
      page.typeCurrentPassword('alice-password');
      page.typePassword('new-password');
      server.lose = { when: 'refused', failure, at: PASSWORD_ROUTE };
      await page.save();
      assert.equal(page.isOpen(), true, `${reason}: the lost answer closed the dialog`);
      assert.notEqual(page.error(), null, `${reason}: the lost answer was not reported`);
      await page.save();
      assert.equal(page.isOpen(), false, `${reason}: the dialog shows ${page.error()}`);
      assert.deepEqual(heldAccounts(server), ['alice/new-password'], reason);
    });
  }
});

test('text typed while an account is being saved stays, and the next Save stores it on the same account', async () => {
  for (const mode of ['edit', 'create']) {
    for (const typing of [true, false]) {
      await onAccountsPage(async ({ server, page, alice }) => {
        const label = `${mode}, ${typing ? 'typed during the save' : 'nothing typed'}`;
        const others = mode === 'edit' ? [] : ['alice/alice-password'];
        await page.open(mode === 'edit' ? structuredClone(alice) : null);
        page.typeName('first');
        page.typePassword('first-password');
        const answer = deferred();
        server.hold = answer;
        await page.save();
        if (typing) {
          page.typeName('second');
          page.typePassword('second-password');
        }
        answer.resolve();
        await page.settle();
        assert.deepEqual(heldAccounts(server), [...others, 'first/first-password'], label);
        if (!typing) {
          assert.equal(page.isOpen(), false, `${label}: the dialog did not close`);
          return;
        }

        assert.equal(page.isOpen(), true, `${label}: the dialog closed over the newer text`);
        assert.equal(page.form().username, 'second', label);
        assert.equal(page.form().password, 'second-password', label);
        assert.equal(page.saveButton().loading, false, label);
        await page.save();
        assert.equal(page.isOpen(), false, `${label}: the second save did not close the dialog`);
        assert.deepEqual(heldAccounts(server), [...others, 'second/second-password'], label);
      });
    }
  }
});

test('a name typed during an account save does not send the stored password again', async () => {
  await onAccountsPage(async ({ server, page }) => {
    await page.open();
    page.typeName('first');
    page.typePassword('first-password');
    const answer = deferred();
    server.hold = answer;
    await page.save();
    page.typeName('second');
    answer.resolve();
    await page.settle();
    assert.equal(page.isOpen(), true, 'the dialog closed over the newer name');
    await page.save();
    assert.equal(page.isOpen(), false);
    assert.deepEqual(heldAccounts(server), ['alice/alice-password', 'second/first-password']);
    assert.deepEqual(server.ended, [], 'the second save replaced the password');
  });
});

test('Save after an account create without an answer ends with the one account and closes', async () => {
  for (const [reason, failure] of Object.entries(LOST_ANSWERS)) {
    for (const when of ['stored', 'refused', 'late']) {
      await onAccountsPage(async (opened) => {
        const { server, page } = opened;
        const label = `${reason}, ${when}`;
        await loseCreate(opened, when, failure);
        await page.save();
        assert.equal(page.isOpen(), false, `${label}: the dialog shows ${page.error()}`);
        assert.deepEqual(heldAccounts(server), ['alice/alice-password', 'bob/bob-password'], label);
      });
    }
  }
});

test('a name or password typed after a lost account create is stored on the own account', async () => {
  for (const [reason, failure] of Object.entries(LOST_ANSWERS)) {
    for (const [name, password] of [
      ['bobby', 'bob-password'],
      ['bob', 'newer-password'],
      ['bobby', 'newer-password']
    ]) {
      // The newer text can get lost too: stored, or not.
      for (const secondLost of [null, 'stored', 'refused']) {
        await onAccountsPage(async (opened) => {
          const { server, page } = opened;
          const label = `${reason}, ${name}/${password}, second answer ${secondLost ?? 'arrives'}`;
          await loseCreate(opened, 'stored', failure);
          page.typeName(name);
          page.typePassword(password);
          if (secondLost) {
            const { fetch } = server;
            let edits = 0;
            globalThis.fetch = (url, options) => {
              if (options?.method === 'PUT' && ++edits === 2)
                server.lose = { when: secondLost, failure };
              return fetch(url, options);
            };
            await page.save();
            assert.equal(edits, 2, `${label}: the newer text was not sent as a second edit`);
            assert.equal(page.isOpen(), true, label);
          }
          await page.save();
          assert.equal(page.isOpen(), false, `${label}: the dialog shows ${page.error()}`);
          assert.deepEqual(
            heldAccounts(server),
            ['alice/alice-password', `${name}/${password}`],
            label
          );
        });
      }
    }
  }
});

test('the account another admin made under the name of a lost create keeps its password and sessions', async () => {
  for (const [reason, failure] of Object.entries(LOST_ANSWERS)) {
    for (const newerPassword of [null, 'newer-password']) {
      await onAccountsPage(async (opened) => {
        const { server, page } = opened;
        const label = `${reason}, ${newerPassword ? 'another password typed' : 'nothing typed'}`;
        await loseCreate(opened, 'refused', failure);
        server.add('bob', 'password-of-the-other-admin');
        if (newerPassword) page.typePassword(newerPassword);
        await page.save();
        assert.deepEqual(
          heldAccounts(server),
          ['alice/alice-password', 'bob/password-of-the-other-admin'],
          `${label}: the password of another admin's account was replaced`
        );
        assert.deepEqual(server.ended, [], `${label}: somebody was signed out`);
        assert.equal(page.isOpen(), true, label);
        assert.equal(page.changedElsewhere(), true, `${label}: no notice that it changed`);
        assert.equal(page.error(), null, `${label}: shows ${page.error()}`);

        // The typed text goes back into a create, so saving it never edits that account.
        await page.putBack();
        assert.deepEqual(
          [page.form().account, page.form().username, page.form().password],
          [null, 'bob', newerPassword ?? 'bob-password'],
          label
        );
        await page.save();
        assert.equal(page.error(), TAKEN, label);
        page.typeName('bobby');
        await page.save();
        assert.equal(page.isOpen(), false, `${label}: the dialog shows ${page.error()}`);
        assert.deepEqual(
          heldAccounts(server),
          [
            'alice/alice-password',
            'bob/password-of-the-other-admin',
            `bobby/${newerPassword ?? 'bob-password'}`
          ],
          label
        );
        assert.deepEqual(server.ended, [], label);
      });
    }
  }
});

test('the name of an account that was there before is refused, also after a lost answer', async () => {
  for (const [reason, failure] of Object.entries(LOST_ANSWERS)) {
    for (const lostFirst of [false, true]) {
      await onAccountsPage(async ({ server, page }) => {
        const label = `${reason}, ${lostFirst ? 'after a lost answer' : 'first save'}`;
        await page.open();
        page.typeName('alice');
        page.typePassword('alice-password');
        if (lostFirst) {
          server.lose = { when: 'refused', failure };
          await page.save();
        }
        await page.save();
        assert.equal(page.isOpen(), true, label);
        assert.equal(page.error(), TAKEN, label);
        assert.equal(page.changedElsewhere(), false, label);
        assert.deepEqual(heldAccounts(server), ['alice/alice-password'], label);
        assert.deepEqual(server.ended, [], label);
      });
    }
  }
});

test('an account form opened later does not take the account of an earlier lost create for its own', async () => {
  for (const [reason, failure] of Object.entries(LOST_ANSWERS)) {
    await onAccountsPage(async (opened) => {
      const { server, page } = opened;
      await loseCreate(opened, 'stored', failure);
      await page.close();
      await page.open();
      page.typeName('bob');
      page.typePassword('later-password');
      await page.save();
      assert.equal(page.isOpen(), true, reason);
      assert.equal(page.error(), TAKEN, reason);
      assert.deepEqual(heldAccounts(server), ['alice/alice-password', 'bob/bob-password'], reason);
    });
  }
});

test('the main administrator changes their own password with no username box, no blank hint and no PUT', async () => {
  await onAccountsPage(async ({ server, page }) => {
    const owner = server.add('owner', 'owner-password', { isMainAdmin: true });
    server.signedInAs = owner.id;
    await page.open(server.listed(owner));

    assert.equal(page.title(), 'user.panes.menu.changePassword');
    assert.equal(
      page.hasNameBox(),
      false,
      'the main administrator password dialog drew a username box'
    );
    assert.deepEqual(page.passwordLabels(), ['currentPassword', 'newPassword']);
    assert.deepEqual(
      page.passwordHints(),
      [undefined, undefined],
      'the main administrator password dialog still shows a password hint'
    );
    assert.equal(page.saveButton().disabled, true, 'Save is enabled with both boxes empty');
    page.typeCurrentPassword('wrong-password');
    assert.equal(page.saveButton().disabled, true, 'Save is enabled without a new password');
    page.typePassword('next-password');
    assert.equal(page.saveButton().disabled, false);

    await page.save();
    assert.equal(page.isOpen(), true, 'a wrong current password closed the dialog');
    assert.equal(page.error(), WRONG_PASSWORD);
    assert.deepEqual(
      server.writes.map(([method, path]) => [method, path]),
      [['POST', OWN_PASSWORD]],
      'saving the main administrator password sent a PUT or more than one POST'
    );

    page.typeCurrentPassword('owner-password');
    await page.save();
    assert.equal(page.isOpen(), false, `the dialog shows ${page.error()}`);
    assert.equal(owner.password, 'next-password');
    assert.deepEqual(
      server.writes.map(([method, path]) => [method, path]),
      [
        ['POST', OWN_PASSWORD],
        ['POST', OWN_PASSWORD]
      ]
    );
  });
});

test('an open account editor shows a warning when the account is disabled in the live list, keeping typed text and expectedFingerprint', async () => {
  await onAccountsPage(async ({ server, page, alice }) => {
    server.signedInAs = server.add('owner', 'owner-password', { isMainAdmin: true }).id;
    const originalFingerprint = alice.fingerprint;
    await page.open(server.listed(alice));
    assert.deepEqual(page.warningAlerts(), []);

    page.typeName('alicia');
    alice.isDisabled = true;
    page.emit('AccountsChanged');
    await page.settle();

    assert.deepEqual(page.warningAlerts(), ['user.accounts.form.disabledNotice']);
    assert.equal(page.form().username, 'alicia', 'the live update erased typed text');

    await page.save();
    assert.equal(page.isOpen(), false, `the dialog shows ${page.error()}`);
    assert.equal(alice.username, 'alicia');
    assert.equal(server.writes[0][2].expectedFingerprint, originalFingerprint);
  });
});

test('an account editor opened on an already-disabled account shows the disabled warning immediately', async () => {
  await onAccountsPage(async ({ server, page, alice }) => {
    server.signedInAs = server.add('owner', 'owner-password', { isMainAdmin: true }).id;
    alice.isDisabled = true;
    page.emit('AccountsChanged');
    await page.settle();
    await page.open(server.listed(alice));

    assert.deepEqual(page.warningAlerts(), ['user.accounts.form.disabledNotice']);
  });
});

test('disabling or enabling an account without an answer names the action and shows the shared sentence', async () => {
  const previousFetch = globalThis.fetch;
  globalThis.fetch = async () => {
    throw LOST_ANSWERS['the answer took too long']();
  };
  const { hooks, draw, unmount } = hookStore();
  try {
    const notified = [];
    const useUserAccounts = make(
      `${USER_FOLDER}useUserAccounts.ts`,
      'useUserAccounts',
      withStubs(`${USER_FOLDER}useUserAccounts.ts`, {
        ...hooks,
        useTranslation: () => ({ t: (key) => key }),
        useErrorHandler: () => ({
          notifyError: (message, error) => notified.push([message, error])
        }),
        useSignalR: () => ({ on: () => undefined, off: () => undefined, isConnected: true }),
        useTimeoutCallback: () => () => undefined,
        useManagerLoading: make('src/hooks/useManagerLoading.ts', 'useManagerLoading', hooks),
        ApiService: {
          getFetchOptions: (options = {}) => options,
          getJsonFetchOptions: (body, options = {}) => ({ ...options, body }),
          handleResponse: async (response) => {
            await assertOk(response);
            return response.json();
          },
          readRefusedSave: async () => null
        },
        getErrorMessage: (error) => error.message,
        isUnansweredError,
        ownCreateIn: make('src/utils/ownCreate.ts', 'ownCreateIn', {}),
        SAVE_TIMEOUT_MS: 30_000,
        API_BASE: '/api'
      })
    );
    const account = {
      id: 'alice-1',
      username: 'alice',
      role: 'admin',
      isMainAdmin: false,
      isDisabled: false,
      createdAtUtc: '2026-01-01T00:00:00Z',
      fingerprint: 'mark-1'
    };
    const state = () => draw(() => useUserAccounts());
    await state().setAccountDisabled(account, true);
    await state().setAccountDisabled({ ...account, isDisabled: true }, false);
    assert.deepEqual(notified, [
      ['user.panes.menu.disableAccount', 'common.errors.changeNoAnswer'],
      ['user.panes.menu.enableAccount', 'common.errors.changeNoAnswer']
    ]);
  } finally {
    unmount();
    globalThis.fetch = previousFetch;
  }
});
