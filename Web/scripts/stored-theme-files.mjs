import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import {
  openCreateTheme,
  openEditTheme,
  openThemeMenu,
  openThemes,
  themeAnswers
} from './live-refetch-harness.mjs';
import { deferred } from './login-hook-drivers.mjs';
import { refuseSave, waitFor } from './tab-page.mjs';
import { server, settle, translator, withBrowser } from './transpile-module.mjs';

/**
 * Management > Themes of the built app over a server that stores theme files: uploads, deletes and
 * reads answer from its `files`, and a test can hold, fail or lose an answer. `files` holds each
 * text under its file name without `.toml`. As on the server, the id of a theme is that name with
 * only its letters, digits, hyphens and underscores, a read serves the file named exactly like the
 * id before any other, and an edit or a delete reaches the one file it names.
 */

const t = translator('en');

export const themeToml = (
  id,
  name,
  {
    author = 'Author A',
    description = 'Description A',
    primaryColor = '#00aa88',
    css = '',
    isCommunityTheme = false
  } = {}
) => {
  const communityLine = isCommunityTheme ? 'isCommunityTheme = true\n' : '';
  const cssSection = css ? `\n[css]\ncontent = """\n${css}\n"""\n` : '';
  return `[meta]\nname = "${name}"\nid = "${id}"\nversion = "1.0.0"\nauthor = "${author}"\ndescription = "${description}"\nisDark = true\n${communityLine}\n[colors]\nprimaryColor = "${primaryColor}"\nbgPrimary = "#101018"\ntextPrimary = "#f0f0f0"\nbgSecondary = "#181824"\n${cssSection}`;
};

export const versionOf = (text) => createHash('sha256').update(JSON.stringify(text)).digest('hex');

/** The name line of a theme file. */
export const nameOf = (toml) => /^name = "(.*)"$/m.exec(toml)?.[1];

const cleanId = (file) => file.replace(/[^a-zA-Z0-9-_]/g, '');

export const themeServer = (files, activeTheme = 'dark-default') => {
  const state = {
    files: new Map(Object.entries(files)),
    uploads: [],
    deletes: [],
    loseDelete: false,
    listGets: [],
    documents: 0,
    failReads: false,
    failUploads: false,
    loseAnswer: false,
    uploadHold: null,
    holdList: false,
    heldLists: []
  };
  const base = server(themeAnswers(activeTheme));
  // The file a read of `id` serves, and the file a request names for `id`; undefined when none does
  const servedFile = (id) =>
    state.files.has(id)
      ? id
      : [...state.files.keys()].filter((file) => cleanId(file) === id).sort()[0];
  const namedFile = (id, fileName = `${id}.toml`) =>
    [...state.files.keys()].find((file) => `${file}.toml` === fileName && cleanId(file) === id);
  state.releaseLists = () => {
    state.holdList = false;
    while (state.heldLists.length > 0) {
      const next = state.heldLists.shift();
      next.resolve();
    }
  };
  state.route = async (route) => {
    const request = route.request();
    const url = new URL(request.url());
    if (request.isNavigationRequest() && request.resourceType() === 'document') {
      state.documents += 1;
      return base(route);
    }
    if (!url.pathname.startsWith('/api/themes') || url.pathname.includes('preferences')) {
      return base(route);
    }
    if (url.pathname === '/api/themes/upload' && request.method() === 'POST') {
      const body = request.postData() ?? '';
      const field = (name) => new RegExp(`name="${name}"\\r\\n\\r\\n([^\\r]*)`).exec(body)?.[1];
      const sentName = /filename="([^"]+)\.toml"/.exec(body)[1];
      const uploaded = sentName
        .replace(/[^a-zA-Z0-9-_]/g, '-')
        .toLowerCase()
        .slice(0, 50);
      // A file picked from disk arrives under the type the operating system gives it, and Playwright
      // leaves its text out of the body it hands over, so `text` is empty then.
      const text = /Content-Type: [^\r\n]+\r\n\r\n([\s\S]*?)\r\n------/.exec(body)[1];
      const expectedVersion = field('expectedVersion');
      const createOnly = field('createOnly');
      const keepId = field('keepId');
      const fileName = field('fileName');
      state.uploads.push({ id: uploaded, expectedVersion, createOnly, keepId, fileName, text });
      if (state.uploadHold) await state.uploadHold.promise;
      if (state.failUploads) {
        return route.fulfill({ status: 503, json: { error: 'Storage unavailable' } });
      }
      let id = uploaded;
      if (createOnly === 'true') {
        const repeated = [...state.files].find(
          ([file, stored]) => stored === text && cleanId(file) === file
        );
        const taken =
          keepId === 'true'
            ? servedFile(id) !== undefined
            : [...state.files.values()].some((stored) => nameOf(stored) === nameOf(text));
        if (!repeated && taken) {
          return route.fulfill({
            status: 409,
            json: { error: 'Theme name taken', stageKey: 'errors.themes.nameTaken' }
          });
        }
        if (repeated) id = repeated[0];
        for (let n = 1; !repeated && servedFile(id) !== undefined; n += 1) {
          id = `${uploaded.slice(0, 50 - `-${n}`.length)}-${n}`;
        }
      }
      let file = id;
      if (expectedVersion !== undefined && fileName !== undefined) {
        id = sentName;
        file = namedFile(id, fileName);
      }
      const current = state.files.get(file);
      if (expectedVersion !== undefined && current === undefined) {
        return route.fulfill({
          status: 404,
          json: {
            error: `Theme '${id}' not found on server`,
            stageKey: 'errors.themes.notFound',
            context: { id }
          }
        });
      }
      if (expectedVersion !== undefined && expectedVersion !== versionOf(current)) {
        return refuseSave(route, { version: versionOf(current), content: current });
      }
      state.files.set(file, text);
      if (state.loseAnswer) {
        state.loseAnswer = false;
        return route.abort('connectionreset');
      }
      return route.fulfill({
        json: { success: true, themeId: id, message: '', version: versionOf(text) }
      });
    }
    if (url.pathname.startsWith('/api/themes/') && request.method() === 'DELETE') {
      const id = url.pathname.split('/').at(-1);
      const fileName = url.searchParams.get('fileName') ?? undefined;
      const expectedVersion = url.searchParams.get('expectedVersion') ?? undefined;
      state.deletes.push({ id, fileName, expectedVersion });
      const file = namedFile(id, fileName);
      if (file === undefined) return route.fulfill({ status: 404, json: {} });
      if (expectedVersion !== undefined && expectedVersion !== versionOf(state.files.get(file))) {
        return route.fulfill({
          status: 409,
          json: { error: 'Theme was changed', stageKey: 'errors.themes.changedMeanwhile' }
        });
      }
      state.files.delete(file);
      if (state.loseDelete) {
        state.loseDelete = false;
        return route.abort('connectionreset');
      }
      return route.fulfill({
        json: { success: true, message: 'Deleted', filesDeleted: [`${file}.toml`], errors: [] }
      });
    }
    if (url.pathname === '/api/themes' && request.method() === 'GET') {
      state.listGets.push({ documents: state.documents });
      if (state.holdList) {
        const wait = deferred();
        state.heldLists.push(wait);
        await wait.promise;
      }
      if (state.failReads)
        return route.fulfill({ status: 503, json: { error: 'List read failed' } });
      return route.fulfill({
        json: [...new Set([...state.files.keys()].map(cleanId))].map((id) => ({
          id,
          name: servedFile(id),
          fileName: `${servedFile(id)}.toml`,
          format: 'toml'
        }))
      });
    }
    if (state.failReads)
      return route.fulfill({ status: 503, json: { error: 'Theme read failed' } });
    const id = url.pathname.split('/').at(-1);
    const text = state.files.get(servedFile(id));
    if (text === undefined) return route.fulfill({ status: 404, json: {} });
    return route.fulfill({
      body: text,
      contentType: 'application/toml',
      headers: { 'X-Theme-Version': versionOf(text) }
    });
  };
  return state;
};

export const openThemePage = async (browser, files, activeTheme = 'dark-default') => {
  const state = themeServer(files, activeTheme);
  const opened = await openThemes(browser, state.route, t);
  const { page } = opened;
  await page.evaluate(settle);

  const openDelete = async (name) => {
    await openThemeMenu(page, name);
    await page.getByText(t('management.themes.actions.delete'), { exact: true }).click();
    const confirm = page.locator('[role="dialog"]').last();
    await confirm.waitFor({ state: 'visible' });
    return confirm;
  };

  const deleteTheme = async (name) => {
    const confirm = await openDelete(name);
    await confirmButton(confirm).click();
    await confirm.waitFor({ state: 'hidden' });
    await page.evaluate(settle);
  };

  return {
    ...opened,
    state,
    openEdit: (name) => openEditTheme(page, t, name),
    openCreate: () => openCreateTheme(page, t),
    openDelete,
    deleteTheme
  };
};

/** The body of a test: `run` on `openThemePage` over `files` in a fresh browser. */
export const onThemePage = (files, run) => async () => {
  await withBrowser(async (browser) => {
    const v = await openThemePage(browser, files);
    try {
      await run(v);
    } finally {
      await v.context.close();
    }
  });
};

/** The button of an open delete dialog that deletes. */
export const confirmButton = (dialog) =>
  dialog.getByRole('button', { name: t('modals.theme.delete.confirmButton') });

export const nameInput = (dialog) => dialog.locator('input[type="text"]').nth(0);
export const descriptionInput = (dialog) => dialog.locator('textarea').nth(0);
export const createSaveButton = (dialog) =>
  dialog.getByRole('button', { name: t('modals.theme.create.saveButton') });
export const editSaveButton = (dialog) =>
  dialog.getByRole('button', { name: t('modals.theme.edit.saveButton') });

/** What an open create or edit dialog says about its last save. */
export const message = (dialog) => dialog.locator('p[role="alert"]');

/** Presses Save, whose upload is stored and gets no answer, and waits for the message. */
export const saveWithoutAnswer = async (v, dialog, button) => {
  v.state.loseAnswer = true;
  await button(dialog).click();
  await waitFor(async () => (await message(dialog).count()) === 1, 'the lost save says nothing');
  assert.equal(await dialog.isVisible(), true);
};
