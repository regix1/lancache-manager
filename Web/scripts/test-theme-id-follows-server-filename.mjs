import assert from 'node:assert/strict';
import test from 'node:test';
import { bareAnswer, reply } from './sign-out-auth-service.mjs';
import { customTheme, themePage, withBrowserGlobals } from './theme-page.mjs';

// A theme whose server filename id differs from the inner meta.id (a name truncated to 50 chars by
// ThemeController or an uploaded file renamed to avoid a clash) must take the server id when loaded
// through loadThemes or getTheme so applying and deleting it hit the file the server holds.

const CASES = [
  {
    label: 'name longer than 50 characters truncated by the server',
    serverId: 'a'.repeat(50),
    innerId: 'a'.repeat(60),
    name: 'A'.repeat(60)
  },
  {
    label: 'file name differing from inner meta.id',
    serverId: 'mine-copy',
    innerId: 'mine',
    name: 'Mine Copy'
  }
];

const themeFile = (id, name) => {
  const base = customTheme(id);
  return { ...base, meta: { ...base.meta, name } };
};

test('themes whose server filename differs from inner meta.id load, apply, and delete by server id', async () => {
  await withBrowserGlobals(async () => {
    const page = await themePage();
    const files = new Map(
      CASES.map((entry) => [entry.serverId, themeFile(entry.innerId, entry.name)])
    );
    const deletedIds = [];

    globalThis.fetch = async (url, options = {}) => {
      const pathname = new URL(String(url), 'http://localhost').pathname;
      const method = (options.method ?? 'GET').toUpperCase();
      if (pathname === '/api/themes' && method === 'GET') {
        return reply(
          200,
          [...files.keys()].map((id) => ({ id, name: id, format: 'toml' }))
        );
      }
      if (pathname.startsWith('/api/themes/')) {
        const id = pathname.slice('/api/themes/'.length);
        if (method === 'DELETE') {
          deletedIds.push(id);
          if (!files.delete(id)) return bareAnswer(404);
          return reply(200, { success: true, filesDeleted: [`${id}.toml`], errors: [] });
        }
        const stored = files.get(id);
        if (!stored) return bareAnswer(404);
        return new Response(JSON.stringify(stored), {
          status: 200,
          headers: {
            'Content-Type': 'application/toml',
            'X-Theme-Version': 'v1'
          }
        });
      }
      return bareAnswer(404);
    };

    const failures = [];
    const { themes } = await page.themeService.loadThemes();

    for (const entry of CASES) {
      const loaded = themes.find((theme) => theme.meta.name === entry.name);
      if (!loaded) {
        failures.push(`${entry.label}: theme '${entry.name}' was missing from loadThemes()`);
        continue;
      }
      if (loaded.meta.id !== entry.serverId) {
        failures.push(
          `${entry.label}: loadThemes() exposed inner id '${loaded.meta.id}' instead of server id '${entry.serverId}'`
        );
      }

      const fetchedByLoadedId = await page.themeService.getTheme(loaded.meta.id);
      if (!fetchedByLoadedId) {
        failures.push(
          `${entry.label}: getTheme('${loaded.meta.id}') returned null (404) so the theme cannot be applied`
        );
      } else if (fetchedByLoadedId.meta.id !== entry.serverId) {
        failures.push(
          `${entry.label}: getTheme('${loaded.meta.id}') returned inner id '${fetchedByLoadedId.meta.id}' instead of '${entry.serverId}'`
        );
      }

      const fetchedByServerId = await page.themeService.getTheme(entry.serverId);
      if (!fetchedByServerId) {
        failures.push(`${entry.label}: getTheme('${entry.serverId}') returned null`);
      } else if (fetchedByServerId.meta.id !== entry.serverId) {
        failures.push(
          `${entry.label}: getTheme('${entry.serverId}') returned inner id '${fetchedByServerId.meta.id}' instead of '${entry.serverId}'`
        );
      }

      const deleteResponse = await globalThis.fetch(`/api/themes/${loaded.meta.id}`, {
        method: 'DELETE'
      });
      if (deleteResponse.status !== 200 || files.has(entry.serverId)) {
        failures.push(
          `${entry.label}: DELETE /api/themes/${loaded.meta.id} returned ${deleteResponse.status} and left '${entry.serverId}.toml' on the server`
        );
      }
    }

    assert.equal(
      failures.length,
      0,
      `Theme ids did not follow the server filename: ${failures.join('; ')} (attempted deletes: ${deletedIds.join(', ')})`
    );
  });
});
