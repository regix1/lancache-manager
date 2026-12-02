import assert from 'node:assert/strict';
import test from 'node:test';
import { allowedBy, cssLines, refusedLines, tsxLines } from './scan-lines.mjs';
import { withBrowser } from './transpile-module.mjs';

// Feeds small CSS and TSX texts through the line scan's own passes, so each case is checked without
// touching src: a 1 px filled box drawn as a line, an allow entry that must follow its component
// and token rather than a line number, a menu divider counted where it is drawn rather than where it
// is used, and (in Chromium, with PLAYWRIGHT_PATH set) a frame drawn by two stacked boxes.

const PREFILL_SESSIONS = 'components/features/management/sections/PrefillSessionsSection.tsx';

/** Each scanned line as `line text`. */
const shown = (lines) => lines.map(({ line, text }) => `${line} ${text}`);

/** The scanned lines no `ALLOWED_LINES` entry covers, as `line text`. */
const refused = (lines) => shown(lines.filter((line) => !allowedBy(line)));

test('a 1 px filled box is a line in CSS and in TSX; a screen-reader box is not', () => {
  const css = [
    '.x {',
    '  height: 1px;',
    '  background: var(--theme-border);',
    '}',
    '.reader-only {',
    '  width: 1px;',
    '  height: 1px;',
    '  overflow: hidden;',
    '}'
  ].join('\n');
  assert.deepEqual(shown(cssLines(css, 'fixture.css')), ['2 height: 1px']);
  const tsx = [
    'const Rule = () => (',
    '  <div className="flex-1 h-px bg-themed-border-secondary" />',
    ');'
  ].join('\n');
  assert.deepEqual(shown(tsxLines(tsx, 'fixture.tsx')), ['2 h-px']);
});

test('the Prefill Sessions entry allows its list wherever it sits, and nothing else in the component', () => {
  const tsx = [
    'const SessionCard = () => (',
    '',
    '  <div className="divided-list">',
    '    <div className="border-b" />',
    '  </div>',
    ');'
  ].join('\n');
  assert.deepEqual(refused(tsxLines(tsx, PREFILL_SESSIONS)), ['4 border-b']);
});

test('a menu divider is a line where ActionMenuDivider draws it, not at each use', () => {
  const use = [
    'const Menu = () => (',
    '  <ActionMenu>',
    '    <ActionMenuDivider />',
    '  </ActionMenu>',
    ');'
  ].join('\n');
  assert.deepEqual(shown(tsxLines(use, 'fixture.tsx')), []);
  const definition = [
    'const ActionMenuDivider = () => (',
    '  <div className="border-t border-themed-primary my-1" />',
    ');'
  ].join('\n');
  const drawn = tsxLines(definition, 'components/ui/ActionMenu.tsx');
  assert.deepEqual(shown(drawn), ['2 border-t']);
  assert.deepEqual(refused(drawn), []);
});

test(
  'an open-bottom box right above an open-top box is one frame, while one such box alone draws lines',
  { skip: !process.env.PLAYWRIGHT_PATH },
  () =>
    withBrowser(async (browser) => {
      const page = await browser.newPage();
      await page.setContent(`
        <style>
          .box { border: 1px solid #888888; height: 40px; }
          .open-bottom { border-bottom: 0; }
          .open-top { border-top: 0; }
        </style>
        <div class="frame"><div class="box open-bottom"></div><div class="box open-top"></div></div>
        <div class="lone"><div class="box open-bottom"></div></div>
      `);
      const scan = (region) => page.evaluate(refusedLines, { allowed: [], region });
      assert.deepEqual(await scan('.frame'), []);
      assert.deepEqual(
        (await scan('.lone')).map(({ side }) => side),
        ['top', 'right', 'left']
      );
    })
);
