import assert from 'node:assert/strict';
import test from 'node:test';
import { mount, turns } from './component-hooks.mjs';
import { elementsIn, passThrough } from './component-tree.mjs';
import { withBrowserGlobals } from './theme-page.mjs';
import { make } from './transpile-module.mjs';

// A community update may only replace the copy of that community theme, in the state the page read.

const FOLDER = 'src/components/features/management/theme';
const COMMUNITY = { id: 'charcoal-brown', name: 'Timber & Stone', version: '3.4.5' };
const FILES = [{ name: 'charcoal-brown.toml', type: 'file' }];

/**
 * The importer over `installedThemes`, after its first load: its tree and the forms it uploaded.
 * GitHub lists `files`, each theme's id is its file name, and `onUpload` runs before each upload is
 * answered.
 */
const importerOver = async (installedThemes, { files = FILES, onUpload } = {}) => {
  const uploads = [];
  const ApiService = { mockMode: false, getFetchOptions: (options) => options };
  globalThis.window = new EventTarget();
  globalThis.fetch = async (url, options) => {
    if (url === '/api/themes/upload') {
      uploads.push(options.body);
      await onUpload?.(uploads.length);
      return new Response('{}');
    }
    return new Response(
      url.startsWith('https://api.github.com')
        ? JSON.stringify(files)
        : `[meta] ${url.split('/').at(-1).replace('.toml', '')}`
    );
  };
  const importer = mount(`${FOLDER}/CommunityThemeImporter.tsx`, 'CommunityThemeImporter', {
    AccordionSection: passThrough,
    API_BASE: '/api',
    APP_EVENTS: { SHOW_TOAST: 'show-toast' },
    MANAGER_REPO_URL: '',
    ApiService,
    assertOk: async (response) => response,
    getErrorMessage: (error) => error.message,
    isUnansweredError: () => false,
    storage: { getItem: () => null, setItem: () => undefined },
    themeService: {
      parseTomlTheme: (content) => ({
        meta: { ...COMMUNITY, id: content.replace('[meta] ', '') },
        colors: {}
      })
    },
    uploadBody: make(`${FOLDER}/uploadBody.ts`, 'uploadBody', {}),
    useAccordionGroupItem: () => undefined,
    useErrorHandler: () => ({ notifyError: () => undefined }),
    useTranslation: () => ({ t: (key) => key })
  });
  // The update check runs in an effect of the draw, and its uploads end before the next step
  const drawWith = async (themes) => {
    const tree = importer.draw({ isAdmin: true, installedThemes: themes });
    await turns(20);
    return tree;
  };
  await drawWith(installedThemes);
  return { uploads, drawWith, ApiService, tree: await drawWith(installedThemes) };
};

const THREE_FILES = ['one', 'two', 'three'].map((id) => ({ name: `${id}.toml`, type: 'file' }));
const outdatedCopies = () =>
  THREE_FILES.map(({ name }) => ({
    meta: { id: name.replace('.toml', ''), version: '1.0.0', isCommunityTheme: true }
  }));
const uploadedNames = (uploads) => uploads.map((body) => body.get('file').name);

test('a community update leaves a theme the person made', () =>
  withBrowserGlobals(async () => {
    const own = { meta: { id: COMMUNITY.id, version: '1.0.0' }, fileVersion: 'own' };
    const { uploads } = await importerOver([own]);
    assert.equal(uploads.length, 0, 'the own theme was uploaded over');
  }));

test('a community update replaces only the file the page read', () =>
  withBrowserGlobals(async () => {
    const copy = {
      meta: { id: COMMUNITY.id, version: '1.0.0', isCommunityTheme: true },
      fileVersion: 'read-before'
    };
    const { uploads } = await importerOver([copy]);
    assert.equal(uploads.length, 1);
    assert.equal(uploads[0].get('expectedVersion'), 'read-before');
  }));

test('an import never replaces a theme', () =>
  withBrowserGlobals(async () => {
    const { uploads, tree } = await importerOver([]);
    const button = elementsIn(tree).find(
      ({ props }) => props.children === 'management.themes.community.import'
    );
    button.props.onClick();
    await turns(10);
    assert.equal(uploads.length, 1);
    assert.equal(uploads[0].get('createOnly'), 'true');
    assert.equal(uploads[0].get('keepId'), 'true');
  }));

test('an installed theme that a later read of the list adds is updated once', () =>
  withBrowserGlobals(async () => {
    const { uploads, drawWith } = await importerOver([
      { meta: { id: 'dark-default', version: '1.0.0' } }
    ]);
    assert.equal(uploads.length, 0);

    const copy = {
      meta: { id: COMMUNITY.id, version: '1.0.0', isCommunityTheme: true },
      fileVersion: 'read-late'
    };
    await drawWith([copy]);
    assert.equal(uploads.length, 1, 'the theme of the later list was not updated');
    // The list is read again after each upload, also after one that changed nothing
    await drawWith([{ ...copy }]);
    assert.equal(uploads.length, 1, 'the same update was sent twice');
  }));

test('updates left when Demo Mode goes on are sent by the next check after it is off', () =>
  withBrowserGlobals(async () => {
    const { uploads, drawWith, ApiService } = await importerOver([], {
      files: THREE_FILES,
      onUpload: (count) => {
        if (count === 1) ApiService.mockMode = true;
      }
    });
    await drawWith(outdatedCopies());
    assert.deepEqual(uploadedNames(uploads), ['one.toml'], 'an update was tried in Demo Mode');

    ApiService.mockMode = false;
    const [updated, ...left] = outdatedCopies();
    updated.meta.version = COMMUNITY.version;
    await drawWith([updated, ...left]);
    assert.deepEqual(uploadedNames(uploads), ['one.toml', 'two.toml', 'three.toml']);
  }));

test('a list read again while the updates run sends none of them twice', () =>
  withBrowserGlobals(async () => {
    const held = [];
    const { uploads, drawWith } = await importerOver([], {
      files: THREE_FILES,
      onUpload: () => new Promise((resolve) => held.push(resolve))
    });
    await drawWith(outdatedCopies());
    held.shift()();
    await drawWith(outdatedCopies());
    while (held.length > 0) {
      held.shift()();
      await turns(5);
    }
    assert.deepEqual(uploadedNames(uploads), ['one.toml', 'two.toml', 'three.toml']);
  }));
