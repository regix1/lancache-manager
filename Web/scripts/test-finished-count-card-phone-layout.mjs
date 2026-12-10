import assert from 'node:assert/strict';
import test from 'node:test';
import { makeFinishedCountRow } from './count-dialog-harness.mjs';
import { makeBaseStub } from './live-refetch-harness.mjs';
import { openTab, tapHeight } from './tab-page.mjs';
import { operationRunRow, server, settle, translator, withBrowser } from './transpile-module.mjs';

// Opens the built app (run `npm run build` first) on the Dashboard with every API answer faked, a
// finished cache-file count beside a running one, and measures the finished card against the
// running card: on a phone its close button keeps the running card's corner, Remove from Cache sits
// small on its own line under the text, and the message reads as one short line; on a desktop the
// card stays one row with Remove then the close button on the right.

const TARGETS = [
  { target: 'Counter-Strike 2', targetKind: 'steam', targetKey: '730' },
  { target: 'Windows Update', targetKind: 'service', targetKey: 'wsus' }
];

// The finished card's height at 390 px wide with the earlier layout (button and close button on a
// row of their own under the two-line message), measured on that build in English, dark.
const HEIGHT_BEFORE = { kept: 165, notKept: 147 };

// The finished message each locale shows (the wording chosen for the card with a Remove button).
const FINISHED_MESSAGE = { en: 'Count finished', zh: '统计完成' };

const runningCount = operationRunRow('count-running', {
  operationType: 'cacheFileCount',
  name: 'Cache File Count (Fortnite)',
  target: 'Fortnite',
  status: 'running',
  percentComplete: 40,
  message: 'signalr.cacheFileCount.running',
  targetKind: 'epic',
  targetKey: 'fn-epic-id'
});

/** The finished count row for `target`, with or without its kept-until time. */
const finishedRow = (target, kept) => {
  const row = makeFinishedCountRow(`count-${target.targetKind}`, target);
  return kept ? row : { ...row, resultExpiresAt: null };
};

/** The signed-in admin's answers with `rows` listed, in `theme`. */
const answersFor = (rows, theme) => {
  const base = makeBaseStub(rows);
  return {
    ...base,
    '/api/user-preferences': { ...base['/api/user-preferences'], selectedTheme: theme }
  };
};

/**
 * Runs in the page: the boxes of the finished count card (the card with the Remove button), its
 * close button, its Remove button and every text line a person sees on it, and of the running
 * card with its cancel button; plus the page's sideways overflow.
 */
const measureCards = ({ removeLabel, dismissLabel, cancelLabel }) => {
  const document = globalThis.document;
  const box = (element) => {
    const rect = element.getBoundingClientRect();
    return { left: rect.left, right: rect.right, top: rect.top, bottom: rect.bottom };
  };
  const cards = [...document.querySelectorAll('.notification-card')];
  const buttonIn = (card, matches) => [...card.querySelectorAll('button')].find(matches);
  const finished = cards.find((card) =>
    buttonIn(card, (button) => button.textContent.trim() === removeLabel)
  );
  const running = cards.find((card) =>
    buttonIn(card, (button) => button.getAttribute('aria-label') === cancelLabel)
  );
  if (!finished || !running) return { found: false, cards: cards.length };
  const remove = buttonIn(finished, (button) => button.textContent.trim() === removeLabel);
  const dismiss = buttonIn(
    finished,
    (button) => button.getAttribute('aria-label') === dismissLabel
  );
  const cancel = buttonIn(running, (button) => button.getAttribute('aria-label') === cancelLabel);
  // The line box a text sits in: its nearest ancestor that is not drawn inline.
  const lineOf = (node) => {
    let element = node.parentElement;
    while (globalThis.getComputedStyle(element).display.startsWith('inline')) {
      element = element.parentElement;
    }
    return element;
  };
  const walker = document.createTreeWalker(finished, globalThis.NodeFilter.SHOW_TEXT);
  const texts = [];
  for (let node = walker.nextNode(); node; node = walker.nextNode()) {
    const text = node.textContent.trim();
    if (text === '' || node.parentElement.closest('.sr-only')) continue;
    const line = lineOf(node);
    const range = document.createRange();
    range.selectNodeContents(node);
    texts.push({
      text,
      inButton: node.parentElement.closest('button') !== null,
      left: range.getBoundingClientRect().left,
      right: range.getBoundingClientRect().right,
      lineBottom: line.getBoundingClientRect().bottom,
      height: line.getBoundingClientRect().height,
      lineHeight: parseFloat(globalThis.getComputedStyle(line).lineHeight)
    });
  }
  const style = globalThis.getComputedStyle(finished);
  const cardBox = box(finished);
  return {
    found: true,
    width: globalThis.innerWidth,
    pageOverflow: document.documentElement.scrollWidth > document.documentElement.clientWidth,
    card: {
      ...cardBox,
      height: finished.getBoundingClientRect().height,
      contentRight:
        cardBox.right - parseFloat(style.borderRightWidth) - parseFloat(style.paddingRight)
    },
    running: box(running),
    remove: {
      ...box(remove),
      height: remove.getBoundingClientRect().height,
      overflows: remove.scrollWidth > remove.clientWidth
    },
    dismiss: dismiss ? box(dismiss) : null,
    cancel: box(cancel),
    rightmost: Math.max(...[...finished.querySelectorAll('button')].map((b) => box(b).right)),
    texts
  };
};

const near = (a, b) => Math.abs(a - b) <= 1;
const px = (value) => `${Math.round(value * 10) / 10} px`;

/** Opens the Dashboard with the finished card of `state` beside the running card and measures both. */
const openAndMeasure = async (browser, { width, language, theme, target, kept }) => {
  const t = translator(language);
  const { context, page } = await openTab(browser, {
    width,
    language,
    stored: { selectedTheme: theme },
    route: server(answersFor([finishedRow(target, kept), runningCount], theme)),
    tab: 'dashboard',
    shown: '.notification-card',
    fixedClock: true
  });
  try {
    await page.locator('.notification-card').nth(1).waitFor();
    await page.evaluate(settle);
    const labels = {
      removeLabel: t('modals.cacheRemoval.removeButton'),
      dismissLabel: t('common.dismiss'),
      cancelLabel: t('common.notifications.cancelOperationAria')
    };
    const measured = await page.evaluate(measureCards, labels);
    const removeButton = page
      .locator('.notification-card button')
      .filter({ hasText: labels.removeLabel })
      .first();
    const taps = measured.found ? (await removeButton.evaluate(tapHeight)).taps : 0;
    return { ...measured, taps, message: t('signalr.cacheFileCount.ready') };
  } finally {
    await context.close();
  }
};

/** What is wrong with the finished card on a phone, one line per broken check. */
const phoneProblems = (measured, { width, language, kept }, label) => {
  const problems = [];
  const say = (text) => problems.push(`${label}: ${text}`);
  const { card, running, remove, dismiss, cancel, texts } = measured;
  if (!dismiss) {
    say('the finished card has no close button');
    return problems;
  }
  if (!near(dismiss.right, cancel.right) || !near(dismiss.top - card.top, cancel.top - running.top))
    say(
      `close button sits ${px(dismiss.top - card.top)} below the card top at right ${px(dismiss.right)}, ` +
        `but the running card's sits ${px(cancel.top - running.top)} below at right ${px(cancel.right)}`
    );
  const lines = texts.filter((entry) => !entry.inButton);
  const message = lines.find((entry) => entry.text === measured.message);
  if (!message) {
    say(`no text line reads the finished message "${measured.message}"`);
    return problems;
  }
  if (message.text !== FINISHED_MESSAGE[language])
    say(`message reads "${message.text}", not "${FINISHED_MESSAGE[language]}"`);
  if (!near(message.height, message.lineHeight))
    say(
      `message "${message.text}" draws ${px(message.height)} tall, more than one ${px(message.lineHeight)} line`
    );
  if (!near(remove.left, message.left))
    say(
      `Remove from Cache starts at ${px(remove.left)}, not at the message's left edge ${px(message.left)}`
    );
  const lastBottom = Math.max(...lines.map((entry) => entry.lineBottom));
  if (!near(remove.top - lastBottom, 8))
    say(
      `Remove from Cache starts ${px(remove.top - lastBottom)} below the last text line, not 8 px`
    );
  if (remove.overflows) say('the Remove from Cache label does not fit on one line');
  if (!near(remove.height, 32)) say(`Remove from Cache draws ${px(remove.height)} tall, not 32 px`);
  if (measured.taps < 44)
    say(`Remove from Cache takes taps over ${px(measured.taps)}, under 44 px`);
  if (remove.right > card.contentRight + 0.5)
    say(
      `Remove from Cache ends at ${px(remove.right)}, past the card's content edge ${px(card.contentRight)}`
    );
  const shown = texts.map((entry) => entry.text.toLowerCase());
  shown.forEach((text, index) => {
    shown.forEach((other, otherIndex) => {
      if (index !== otherIndex && other.includes(text))
        say(`"${texts[index].text}" is said again inside "${texts[otherIndex].text}"`);
    });
  });
  if (measured.pageOverflow) say('the page scrolls sideways');
  if (width === 390) {
    const before = kept ? HEIGHT_BEFORE.kept : HEIGHT_BEFORE.notKept;
    if (!(card.height < before))
      say(`the card is ${px(card.height)} tall, not shorter than the earlier ${px(before)}`);
  }
  return problems;
};

/** What is wrong with the finished card on a desktop, one line per broken check. */
const desktopProblems = (measured, label) => {
  const problems = [];
  const say = (text) => problems.push(`${label}: ${text}`);
  const { card, remove, dismiss, cancel, texts } = measured;
  if (!dismiss) {
    say('the finished card has no close button');
    return problems;
  }
  const middle = (entry) => (entry.top + entry.bottom) / 2;
  if (card.height > 89 + 0.5) say(`the card is ${px(card.height)} tall, over 89 px`);
  if (!near(middle(remove), middle(card)) || !near(middle(dismiss), middle(card)))
    say(
      `Remove (middle ${px(middle(remove))}) and close (middle ${px(middle(dismiss))}) are not centered on the card (middle ${px(middle(card))})`
    );
  const textRight = Math.max(
    ...texts.filter((entry) => !entry.inButton).map((entry) => entry.right)
  );
  if (remove.left <= textRight) say('Remove from Cache is not on the right of the text');
  if (remove.right > dismiss.left) say('Remove from Cache is not before the close button');
  if (!near(dismiss.left - remove.right, 8))
    say(
      `Remove from Cache ends ${px(dismiss.left - remove.right)} before the close button, not 8 px`
    );
  if (!near(dismiss.right, measured.rightmost))
    say('the close button is not the right-most control on the card');
  if (!near(dismiss.right, cancel.right))
    say(`close button ends at ${px(dismiss.right)}, the running card's at ${px(cancel.right)}`);
  return problems;
};

const phoneCases = [];
for (const width of [390, 320]) {
  for (const target of TARGETS) {
    for (const kept of [true, false]) {
      phoneCases.push({ width, language: 'en', theme: 'dark-default', target, kept });
    }
  }
  phoneCases.push({
    width,
    language: 'en',
    theme: 'light-default',
    target: TARGETS[0],
    kept: true
  });
  phoneCases.push({ width, language: 'zh', theme: 'dark-default', target: TARGETS[0], kept: true });
}

const desktopCases = [
  ...TARGETS.flatMap((target) =>
    [true, false].map((kept) => ({ language: 'en', theme: 'dark-default', target, kept }))
  ),
  { language: 'en', theme: 'light-default', target: TARGETS[0], kept: true }
];

const labelOf = ({ width, language, theme, target, kept }) =>
  `${width} px ${theme} ${language} ${target.targetKind}${kept ? ' with kept-until' : ''}`;

test(
  'the finished count card on a phone keeps its close button in the corner and Remove small under its one-line message',
  { skip: !process.env.PLAYWRIGHT_PATH },
  async () => {
    await withBrowser(async (browser) => {
      const problems = [];
      for (const state of phoneCases) {
        const label = labelOf(state);
        const measured = await openAndMeasure(browser, state);
        assert.equal(
          measured.found,
          true,
          `${label}: the finished and running cards are not both shown`
        );
        assert.equal(measured.width, state.width, `${label}: viewport width`);
        problems.push(...phoneProblems(measured, state, label));
      }
      assert.deepEqual(
        problems,
        [],
        'the finished count card on a phone reads busier than its neighbors'
      );
    });
  }
);

test(
  'the finished count card on a desktop stays one row with Remove then the close button on the right',
  { skip: !process.env.PLAYWRIGHT_PATH },
  async () => {
    await withBrowser(async (browser) => {
      const problems = [];
      for (const state of desktopCases) {
        const label = labelOf({ ...state, width: 1440 });
        const measured = await openAndMeasure(browser, { ...state, width: 1440 });
        assert.equal(
          measured.found,
          true,
          `${label}: the finished and running cards are not both shown`
        );
        assert.equal(measured.width, 1440, `${label}: viewport width`);
        problems.push(...desktopProblems(measured, label));
      }
      assert.deepEqual(problems, [], 'the finished count card on a desktop changed its row');
    });
  }
);
