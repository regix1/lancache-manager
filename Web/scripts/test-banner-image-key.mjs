import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import test from 'node:test';
import ts from 'typescript';
import { compileTree, moduleUrl } from './transpile-module.mjs';

/**
 * A Blizzard, Riot or Xbox banner is asked for by the game's key (product code, patchline, Store
 * product id), never by its title. Two Xbox editions that share a title have two product ids, so each
 * one gets its own banner.
 */

const { bannerImageKey } = await import(await compileTree('../src/utils/gameBannerKey.ts'));
const { getServiceColorVar } = await import(await compileTree('../src/utils/serviceColors.ts'));

test('two editions that share a title get two banner keys', () => {
  const first = bannerImageKey('xbox', '9N1');
  const second = bannerImageKey('xbox', '9N2');
  assert.deepEqual(first, { service: 'xbox', key: '9N1' });
  assert.deepEqual(second, { service: 'xbox', key: '9N2' });
  assert.notDeepEqual(first, second);
});

test('a Blizzard banner is keyed by its product code', () => {
  assert.deepEqual(bannerImageKey('blizzard', 'wow'), { service: 'blizzard', key: 'wow' });
});

test('a Blizzard service with a region suffix gets the Blizzard banner key', () => {
  assert.deepEqual(bannerImageKey('blizzard-eu', 'wow'), { service: 'blizzard', key: 'wow' });
});

test('a Blizzard service with a region suffix gets the Blizzard brand color', () => {
  assert.equal(getServiceColorVar('blizzard-eu'), getServiceColorVar('blizzard'));
});

test('a service outside Blizzard, Riot and Xbox, or a missing key, has no banner key', () => {
  assert.equal(bannerImageKey('steam', '440'), null);
  assert.equal(bannerImageKey('xbox', null), null);
});

/** Runs one component body once, enough to read the element it returns. */
const reactStubUrl = moduleUrl(`
export const useState = (initial) => [initial, () => undefined];
export const useMemo = (build) => build();
export const useCallback = (fn) => fn;
export const useEffect = () => undefined;
export const createElement = (type, props) => ({ type, props });
export default { createElement };
`);

/** Only the Xbox edition `9N2` has a stored version, so a request for any other key reads 0. */
const availableStubUrl = moduleUrl(`
export const useAvailableGameImages = () => ({
  versionOf: (service, id) => (service === 'xbox' && id === '9N2' ? 1756000000 : 0)
});
`);

const gameImageSource = ts.transpileModule(
  readFileSync(new URL('../src/components/common/GameImage.tsx', import.meta.url), 'utf8'),
  {
    fileName: 'GameImage.tsx',
    compilerOptions: {
      module: ts.ModuleKind.ESNext,
      target: ts.ScriptTarget.ES2022,
      jsx: ts.JsxEmit.React
    }
  }
).outputText;
const { GameImage } = await import(
  moduleUrl(
    gameImageSource
      .split("'react'")
      .join(`'${reactStubUrl}'`)
      .split("'@hooks/useAvailableGameImages'")
      .join(`'${availableStubUrl}'`)
      // Vite supplies `import.meta.env`; node does not, and the file only reads an override off it.
      .split('import.meta.env')
      .join('({})')
  )
);

test("an Xbox banner is requested by the edition's product id", () => {
  const element = GameImage({
    bannerService: 'xbox',
    bannerKey: '9N2',
    alt: 'Halo',
    onError: () => undefined
  });
  assert.equal(element.props.src, '/api/game-images/key/xbox/9N2/header/1756000000');
});
