import assert from 'node:assert/strict';
import test from 'node:test';
import { textsIn } from './component-tree.mjs';
import { markupOf, mountPanel } from './prefill-panel.mjs';
import { appTranslator } from './transpile-module.mjs';

/**
 * Recent Played takes the games of the last two weeks from Steam. The Xbox daemon takes the games
 * played last, whatever their date. So the button and its confirm window name two weeks on the Steam
 * page and no length of time on the Xbox page, in both languages.
 */

const COMMANDS = 'src/components/features/prefill/PrefillCommandButtons.tsx';
const icon = () => null;

/** The words the page of `serviceId` shows for Recent Played: on its button and in the window it opens. */
const recentPlayedWords = async (serviceId, language) => {
  const useTranslation = () => ({ t: appTranslator.getFixedT(language) });
  const page = await mountPanel({ serviceId, bindings: { useTranslation } });
  try {
    const card = markupOf(
      COMMANDS,
      'PrefillCommandButtons',
      {
        PREFILL_COMMANDS: [
          { id: 'prefill', icon },
          { id: 'prefill-recent', icon }
        ],
        UTILITY_COMMANDS: [],
        OS_OPTIONS: [],
        getThreadOptions: () => [],
        useTranslation
      },
      {
        ...page.propsOf('PrefillCommandButtons'),
        supportedCommands: ['prefill', 'prefill-recent']
      }
    );
    page.propsOf('PrefillCommandButtons').onCommandClick('prefill-recent');
    await page.settle();
    return { button: card, window: textsIn(page.propsOf('ConfirmationModal').children).join(' ') };
  } finally {
    page.unmount();
  }
};

const WORDS = {
  en: {
    label: 'Recent Played',
    twoWeeks: /last 2 weeks/i,
    lastPlayed: /games played most recently/i,
    time: /\d|week|month|day/i
  },
  zh: {
    label: '最近游玩',
    twoWeeks: /最近 2 周/,
    lastPlayed: /最近玩过的游戏/,
    time: /\d|周|天|月/
  }
};

/** The part of the card that belongs to the Recent Played button. */
const tileOf = (card, label) => {
  const tile = card.split('<x-button').find((part) => part.includes(label));
  assert.ok(tile, `the card draws no ${label} button`);
  return tile.replace(/<[^>]*>/g, ' ').replace(/^[^>]*>/, ' ');
};

for (const [language, words] of Object.entries(WORDS)) {
  test(`${language}: the Xbox page names no length of time for Recent Played`, async () => {
    const shown = await recentPlayedWords('xbox', language);
    for (const text of [tileOf(shown.button, words.label), shown.window]) {
      assert.doesNotMatch(text, words.time);
      assert.match(text, words.lastPlayed);
    }
  });

  test(`${language}: the Steam page says Recent Played covers two weeks`, async () => {
    const shown = await recentPlayedWords('steam', language);
    assert.match(tileOf(shown.button, words.label), words.twoWeeks);
    assert.match(shown.window, words.twoWeeks);
  });
}
