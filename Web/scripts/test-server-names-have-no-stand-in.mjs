import assert from 'node:assert/strict';
import path from 'node:path';
import test from 'node:test';
import ts from 'typescript';
import { mount, quietConsole, turns } from './component-hooks.mjs';
import { elementsIn } from './component-tree.mjs';
import {
  collectNodes,
  isTranslationCall,
  location,
  normalizePath,
  parseSource,
  repository,
  sourceFiles,
  unwrap
} from './source-contracts.mjs';

/**
 * A name the server sends (the app a prefill run is on, the Epic account, a theme's name) is shown
 * as sent. It is never swapped for a stand-in when it is missing (`name || t('...')`,
 * `name || id`): a required name is checked where it enters the app, and the label is picked from
 * what that check found. A theme whose read fails says so instead of showing its id as its name.
 */

const FALLBACKS = new Set([ts.SyntaxKind.BarBarToken, ts.SyntaxKind.QuestionQuestionToken]);
const NAME = /^(?:name|[A-Za-z]+Name)$/;
const ID = /^(?:id|[A-Za-z]+Id)$/;

/**
 * Reads of a name whose stand-in cannot be reached, each with why. A row names the file and the id
 * that stands in.
 */
const UNREACHED = [
  // `serviceId` is a `GameServiceId`, a closed union every entry of GAME_SERVICES covers.
  ['Web/src/components/features/management/sections/PrefillSessionsSection.tsx', 'serviceId'],
  // `ownerLoginServices` and `loginServices` come from the same active logins in one
  // `/api/auth/status` answer (AccessService.GetOwnerLoginServices and GetLoginServices).
  ['Web/src/components/initialization/AccessSetup.tsx', 'id']
];

/** The last name a read ends on: `x`, `a.x`, `a?.x`, `a.b.x`. */
const lastName = (node) => {
  const read = unwrap(node);
  if (ts.isIdentifier(read)) return read.text;
  if (ts.isPropertyAccessExpression(read)) return read.name.text;
  return null;
};

/** Every `name || stand-in` and `name ?? stand-in` in the shipped Web app. */
const standIns = () => {
  const reads = [];
  const wrong = [];
  for (const { file, text } of sourceFiles()) {
    if (!/[\\/]Web[\\/]src[\\/].*\.tsx?$/.test(file)) continue;
    const shown = normalizePath(path.relative(repository, file));
    const source = parseSource(shown, text);
    for (const fallback of collectNodes(
      source,
      (node) =>
        ts.isBinaryExpression(node) &&
        FALLBACKS.has(node.operatorToken.kind) &&
        NAME.test(lastName(node.left) ?? '')
    )) {
      reads.push(location(source, fallback));
      const right = unwrap(fallback.right);
      const translated = ts.isCallExpression(right) && isTranslationCall(right);
      const standInId = ID.test(lastName(right) ?? '') ? lastName(right) : null;
      if (!translated && standInId === null) continue;
      if (UNREACHED.some(([unreached, id]) => unreached === shown && id === standInId)) continue;
      const line =
        text.split('\n')[source.getLineAndCharacterOfPosition(fallback.getStart(source)).line];
      wrong.push(`${location(source, fallback)}: ${line.trim()}`);
    }
  }
  return { reads, wrong };
};

const BANNER = 'src/components/ui/ThemePreviewBanner.tsx';
const THEME_ID = 'deleted-theme';

/**
 * The header's preview banner while theme `THEME_ID` is previewed and its read ends with `read`.
 * Returns what the banner shows and the failures it reported.
 */
const bannerAfter = async (read) => {
  const reported = [];
  const { draw, unmount } = mount(BANNER, 'ThemePreviewBanner', {
    themeService: { getTheme: read, stopPreview: async () => undefined },
    useTranslation: () => ({
      t: (key, values) => (values ? `${key} ${JSON.stringify(values)}` : key)
    }),
    useThemePreview: () => THEME_ID,
    useErrorHandler: () => ({ notifyError: (...args) => reported.push(args) })
  });
  await quietConsole(async () => {
    draw({ iconOnly: false });
    await turns(4);
  });
  const shown = elementsIn(draw({ iconOnly: false }));
  unmount();
  const tooltip = shown.find((element) => element.type?.name === 'Tooltip');
  return { content: String(tooltip?.props.content), shown, reported };
};

test('no server-sent name is swapped for a stand-in label, and a failed theme read says so', async () => {
  const { reads, wrong } = standIns();
  assert.ok(reads.length > 0, 'no fallback on a name was found, so this check reads nothing');

  const idAsName = JSON.stringify({ name: THEME_ID });
  const deleted = await bannerAfter(async () => null);
  if (deleted.content.includes(idAsName))
    wrong.push(
      `${BANNER}: a theme the server no longer has is named by its id: "${deleted.content}"`
    );

  const failure = new Error('theme read unavailable');
  const failed = await bannerAfter(async () => {
    throw failure;
  });
  if (failed.content.includes(idAsName))
    wrong.push(`${BANNER}: a theme whose read failed is named by its id: "${failed.content}"`);
  const drawsFailure = JSON.stringify(failed.shown.map((element) => element.props)).includes(
    failure.message
  );
  if (!drawsFailure && failed.reported.length === 0)
    wrong.push(`${BANNER}: a theme read that failed is shown nowhere`);

  assert.deepEqual(
    wrong,
    [],
    `a server-sent name is swapped for a stand-in where it is shown:\n${wrong.join('\n')}`
  );
});
