import { createHash } from 'node:crypto';
import { openCreateTheme, openThemes, themeAnswers } from './live-refetch-harness.mjs';
import { deferred } from './login-hook-drivers.mjs';
import { refuseSave } from './tab-page.mjs';
import { server, settle, translator } from './transpile-module.mjs';

/**
 * Management > Themes of the built app over a server that stores theme files: uploads, deletes and
 * reads answer from its `files`, and a test can hold, fail or lose an answer. Moved unchanged from
 * `test-theme-save-refused-after-other-change.mjs`.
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

const themeServer = (files, activeTheme = 'dark-default') => {
  const state = {
    files: new Map(Object.entries(files)),
    uploads: [],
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
      const uploaded = /filename="([^"]+)\.toml"/
        .exec(body)[1]
        .replace(/[^a-zA-Z0-9-_]/g, '-')
        .toLowerCase()
        .slice(0, 50);
      // A file picked from disk arrives under the type the operating system gives it, and Playwright
      // leaves its text out of the body it hands over, so `text` is empty then.
      const text = /Content-Type: [^\r\n]+\r\n\r\n([\s\S]*?)\r\n------/.exec(body)[1];
      const expectedVersion = field('expectedVersion');
      const createOnly = field('createOnly');
      const keepId = field('keepId');
      state.uploads.push({ id: uploaded, expectedVersion, createOnly, keepId, text });
      if (state.uploadHold) await state.uploadHold.promise;
      if (state.failUploads) {
        return route.fulfill({ status: 503, json: { error: 'Storage unavailable' } });
      }
      let id = uploaded;
      if (createOnly === 'true') {
        const repeated = [...state.files].find(([, stored]) => stored === text);
        const taken =
          keepId === 'true'
            ? state.files.has(id)
            : [...state.files.values()].some((stored) => nameOf(stored) === nameOf(text));
        if (!repeated && taken) {
          return route.fulfill({
            status: 409,
            json: { error: 'Theme name taken', stageKey: 'errors.themes.nameTaken' }
          });
        }
        if (repeated) id = repeated[0];
        for (let n = 1; !repeated && state.files.has(id); n += 1) {
          id = `${uploaded.slice(0, 50 - `-${n}`.length)}-${n}`;
        }
      }
      const current = state.files.get(id);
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
      state.files.set(id, text);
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
      state.files.delete(id);
      return route.fulfill({
        json: { success: true, message: 'Deleted', filesDeleted: [`${id}.toml`], errors: [] }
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
        json: [...state.files.keys()].map((id) => ({ id, name: id, format: 'toml' }))
      });
    }
    if (state.failReads)
      return route.fulfill({ status: 503, json: { error: 'Theme read failed' } });
    const id = url.pathname.split('/').at(-1);
    const text = state.files.get(id);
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

  const openCardMenu = async (name) => {
    const card = page.locator('.grid > *', { has: page.getByText(name, { exact: true }) }).first();
    await card.locator('button').last().click();
    await page.evaluate(settle);
  };

  const openEdit = async (name) => {
    await openCardMenu(name);
    await page.getByText(t('management.themes.actions.editTheme'), { exact: true }).click();
    const dialog = page.locator('[role="dialog"]').last();
    await dialog.waitFor({ state: 'visible' });
    await page.evaluate(settle);
    return dialog;
  };

  const deleteTheme = async (name) => {
    await openCardMenu(name);
    await page.getByText(t('management.themes.actions.delete'), { exact: true }).click();
    const confirm = page.locator('[role="dialog"]').last();
    await confirm.waitFor({ state: 'visible' });
    await confirm.getByRole('button', { name: t('modals.theme.delete.confirmButton') }).click();
    await confirm.waitFor({ state: 'hidden' });
    await page.evaluate(settle);
  };

  return { ...opened, state, openEdit, openCreate: () => openCreateTheme(page, t), deleteTheme };
};

export const descriptionInput = (dialog) => dialog.locator('textarea').nth(0);
export const editSaveButton = (dialog) =>
  dialog.getByRole('button', { name: t('modals.theme.edit.saveButton') });
