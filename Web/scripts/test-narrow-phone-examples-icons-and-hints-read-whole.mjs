import assert from 'node:assert/strict';
import { makeStub } from './count-dialog-harness.mjs';
import { KEY_STATUS } from './integration-sign-in-page.mjs';
import {
  cachedCorruptionScan,
  downloadsRoute,
  grafanaAnswers,
  openCreateTheme,
  schedulesAnswers
} from './live-refetch-harness.mjs';
import {
  answers,
  expandAll,
  managementCard,
  onPhones,
  POPUP,
  readBy,
  readCutText,
  SIGNED_OUT
} from './tab-page.mjs';
import { browserTest, builtAppOrigin, server, settle } from './transpile-module.mjs';

// Small things of the built app (run `npm run build` first) that a phone has little room for, at 320
// and 390 px, in English and Chinese: the example lines of the Steam key dialog, the Grafana query
// examples, the icons beside a long button or menu text, the hints inside empty text fields, and the
// words of the cache filter on Downloads. Each check reads what is drawn, not how it is laid out.
// Runs only with PLAYWRIGHT_PATH set to a playwright-core install whose Chromium is downloaded.

const READ = 'data-read-text';
const BOX = 'data-drawn-box';
const NO_DOTS = 'data-hint-without-dots';

/**
 * Runs in the page: marks `scope` as the element to read, and every element in it or around it that
 * draws a fill or a side border as a box its text must end in.
 */
const markBoxes = (scope, { read, box }) => {
  scope.setAttribute(read, '');
  const around = [];
  for (let element = scope; element; element = element.parentElement) around.push(element);
  for (const element of [...around, ...scope.querySelectorAll('*')]) {
    const { backgroundColor, borderRightWidth } = globalThis.getComputedStyle(element);
    const filled = globalThis.Number(backgroundColor.match(/[\d.]+/g)[3] ?? 1) > 0;
    if (filled || parseFloat(borderRightWidth) > 0) element.setAttribute(box, '');
  }
};

/**
 * Every text inside `scope` that is hidden, shortened or drawn past the side of a box around it: by
 * default one that draws a fill or a border, else one that `frame` matches. Without `whole`, a text
 * that ends in an ellipsis is fine.
 */
const textPastItsBox = async (page, scope, { frame = `[${BOX}]`, whole = true } = {}) => {
  await page.evaluate(settle);
  await scope.evaluate(markBoxes, { read: READ, box: BOX });
  return (await page.evaluate(readCutText, { within: `[${READ}]`, frame, whole })).cut;
};

/**
 * Runs in the page: the picture of each button in `scopes` that draws one, with the button's text
 * and whether the picture kept the proportions it is drawn in and lies inside its button.
 */
const buttonIcons = (scopes) =>
  scopes
    .flatMap((scope) => [scope, ...scope.querySelectorAll('button')])
    .filter((element) => element.matches('button') && element.checkVisibility())
    .flatMap((button) => {
      const frame = button.getBoundingClientRect();
      return [...button.querySelectorAll('svg')]
        .filter((icon) => icon.checkVisibility())
        .map((icon) => {
          const { left, right, width, height } = icon.getBoundingClientRect();
          const drawn = icon.viewBox.baseVal;
          return {
            label: button.textContent.trim(),
            width,
            wanted: (height * drawn.width) / drawn.height,
            inside: left >= frame.left - 0.5 && right <= frame.right + 0.5
          };
        });
    });

/** What is wrong with `icons` (of `buttonIcons`), after making sure that `label` has one. */
const squeezedIcons = (icons, label) => {
  assert.ok(
    icons.some((icon) => icon.label === label),
    `"${label}" draws an icon`
  );
  return icons.flatMap((icon) => [
    ...(Math.abs(icon.width - icon.wanted) > 0.5
      ? [
          `the icon of "${icon.label}" is ${icon.width.toFixed(1)} px wide instead of ${icon.wanted.toFixed(1)}`
        ]
      : []),
    ...(icon.inside ? [] : [`the icon of "${icon.label}" lies outside its button`])
  ]);
};

const integrations = {
  stored: { 'management-active-section': 'integrations' },
  tab: 'management',
  shown: 'main div[role="button"][aria-expanded]'
};
const steamKeySaved = server({
  ...answers(),
  '/api/steam-api-keys/status': { ...KEY_STATUS, hasApiKey: true }
});

/** Opens the "Edit Key" dialog of the Steam card on Integrations and returns it. */
const openEditKey = async (page, translate) => {
  await expandAll(page, translate);
  await page
    .getByRole('button', { name: translate('management.steamWebApi.updateApiKey'), exact: true })
    .click();
  const dialog = page.locator('[role="dialog"]');
  await dialog.waitFor();
  return dialog;
};

browserTest('every line of the Edit Key dialog ends inside its box', (browser) =>
  onPhones(browser, {
    target: { ...integrations, route: steamKeySaved },
    read: async (page, translate) => {
      const dialog = await openEditKey(page, translate);
      await dialog
        .getByText(translate('modals.steamWebApi.info.step3b'), { exact: true })
        .waitFor();
      return textPastItsBox(page, dialog);
    }
  })
);

browserTest('every Grafana query example can be read to its end', (browser) =>
  onPhones(browser, {
    target: { ...integrations, route: server({ ...answers(), ...grafanaAnswers() }) },
    read: async (page, translate) => {
      await expandAll(page, translate);
      const title = page.getByText(translate('management.grafana.queryExamples'), { exact: true });
      await title.waitFor();
      const examples = title.locator('..');
      const count = await examples.locator('code').filter({ visible: true }).count();
      assert.ok(count > 0, 'the card shows its query examples');
      return textPastItsBox(page, examples);
    }
  })
);

browserTest('the icon beside Continue as Guest keeps its shape', (browser) => {
  const stub = readBy(answers(), SIGNED_OUT);
  return onPhones(browser, {
    target: { route: server(stub), tab: 'dashboard', shown: 'input[autocomplete="username"]' },
    read: async (page, translate) => {
      const label = translate('modals.auth.guestMode.continueButton_other', { count: 6 });
      const button = page.locator('button', { hasText: label });
      await button.waitFor();
      await page.evaluate(settle);
      const icons = await page.locator('body').evaluateAll(buttonIcons);
      return [
        ...squeezedIcons(icons, label),
        // An icon that keeps its room must not push the words out of the button.
        ...(await textPastItsBox(page, button, { frame: 'button' }))
      ];
    }
  });
});

browserTest(
  'the icons of the Corruption menu keep their shape beside its longest text',
  (browser) =>
    onPhones(browser, {
      widths: [320, 390, 1440],
      target: {
        stored: {
          'management-active-section': 'storage',
          'management-corruption-expanded': 'true'
        },
        route: server({
          ...makeStub(),
          '/api/cache/corruption/cached': cachedCorruptionScan(8)
        }),
        tab: 'management',
        shown: 'main div[role="button"][aria-expanded]'
      },
      read: async (page, translate) => {
        const card = managementCard(page, 'management.corruption.title', translate);
        await card.getByText(translate('common.resultsFromPreviousScan')).waitFor();
        await card
          .getByRole('button', { name: translate('management.actions.menuLabel'), exact: true })
          .click();
        const label = translate('management.corruption.removeSelectedSuspects');
        const menu = page.locator(POPUP).filter({ hasText: label });
        await menu.waitFor();
        await page.evaluate(settle);
        const icons = await menu.evaluateAll(buttonIcons);
        const { left, right } = await menu.evaluate((element) => {
          const box = element.getBoundingClientRect();
          return { left: box.left, right: box.right };
        });
        const { innerWidth } = await page.evaluate(() => ({ innerWidth: globalThis.innerWidth }));
        return [
          ...squeezedIcons(icons, label),
          ...(left < 0 || right > innerWidth
            ? [`the menu spans ${Math.round(left)} to ${Math.round(right)} px`]
            : []),
          ...(await textPastItsBox(page, menu, { frame: 'button', whole: false }))
        ];
      }
    })
);

/** Runs in the page: the hint of an empty text field, and the room it needs and has, in px. */
const hintRoom = (field) => {
  const style = globalThis.getComputedStyle(field);
  const ruler = globalThis.document.createElement('canvas').getContext('2d');
  ruler.font = style.font;
  ruler.letterSpacing = style.letterSpacing;
  return {
    hint: field.placeholder,
    needs: ruler.measureText(field.placeholder).width,
    has: field.clientWidth - parseFloat(style.paddingLeft) - parseFloat(style.paddingRight)
  };
};

/**
 * Runs in the page: whether two PNG pictures of one field show different letters. The browser draws
 * a fill one shade off from one picture to the next, so only a clear change of a pixel counts.
 */
const lettersDiffer = async (pictures) => {
  const [before, after] = await Promise.all(
    pictures.map(async (picture) => {
      const image = new globalThis.Image();
      image.src = `data:image/png;base64,${picture}`;
      await image.decode();
      const canvas = globalThis.document.createElement('canvas');
      canvas.width = image.width;
      canvas.height = image.height;
      const drawing = canvas.getContext('2d');
      drawing.drawImage(image, 0, 0);
      return drawing.getImageData(0, 0, image.width, image.height).data;
    })
  );
  return before.some((shade, index) => Math.abs(shade - after[index]) > 24);
};

/**
 * Reads every empty text field drawn on `page` that has a hint, after making sure that `expected` is
 * one of the hints. A hint that does not fit must end in dots: the field's picture then changes when
 * the dots are taken away.
 */
const hintsCutShort = async (page, expected) => {
  await page.mouse.move(0, 0);
  await page.addStyleTag({
    content: `[${NO_DOTS}], [${NO_DOTS}]::placeholder { text-overflow: clip !important; }`
  });
  // The browser shows no dots in a field that is being typed in.
  await page.evaluate(() => globalThis.document.activeElement?.blur());
  await page.evaluate(settle);
  const cut = [];
  const hints = [];
  for (const field of await page.locator('input[placeholder]').filter({ visible: true }).all()) {
    const { hint, needs, has } = await field.evaluate(hintRoom);
    if (!hint || (await field.inputValue()) !== '') continue;
    hints.push(hint);
    if (needs <= has + 1) continue;
    const picture = async () => (await field.screenshot()).toString('base64');
    const shown = await picture();
    await field.evaluate((element, mark) => element.setAttribute(mark, ''), NO_DOTS);
    if (!(await page.evaluate(lettersDiffer, [shown, await picture()]))) {
      cut.push(`"${hint}" needs ${Math.round(needs - has)} px more and ends without dots`);
    }
  }
  assert.ok(hints.includes(expected), `the hint "${expected}" is drawn, among ${hints.join(', ')}`);
  return cut;
};

const management = (section, stub, stored = {}) => ({
  stored: { 'management-active-section': section, ...stored },
  route: server(stub),
  tab: 'management',
  shown: `#tab-${section}`
});

/** Each place with a hint that is longer than its field: how to reach it, and the hint it shows. */
const HINTS = {
  'the Downloads search': {
    target: { route: downloadsRoute(), tab: 'downloads', shown: '.downloads-header' },
    hint: 'downloads.tab.searchPlaceholder'
  },
  'the Game Cache search': {
    target: management('storage', makeStub(), { 'management-game-cache-expanded': 'true' }),
    hint: 'management.gameDetection.placeholders.searchGames'
  },
  'the Run history search': {
    target: management('schedules', schedulesAnswers('dark-default')),
    open: (page, translate) =>
      page.getByText(translate('management.schedules.history.title'), { exact: true }).click(),
    hint: 'management.schedules.history.searchPlaceholder'
  },
  'the Clients search': {
    target: management('clients', answers()),
    hint: 'management.sections.clients.searchPlaceholder'
  },
  'the Create New Theme dialog': {
    target: management('preferences', answers()),
    open: openCreateTheme,
    hint: 'modals.theme.placeholders.themeName'
  },
  'the Edit Key dialog': {
    target: { ...integrations, route: steamKeySaved },
    open: openEditKey,
    hint: 'modals.steamWebApi.placeholder'
  },
  'the connection string of an import': {
    target: management('data', answers()),
    open: async (page, translate) => {
      await page
        .getByText(translate('management.dataImporter.title'), { exact: true })
        .first()
        .click();
      await page
        .getByRole('button', {
          name: translate('initialization.importHistorical.useConnectionString')
        })
        .click();
    },
    text: 'Host=localhost;Port=5432;Database=lancache;Username=postgres;Password=...'
  },
  'the Microsoft tenant in the access settings': {
    target: { route: server(answers()), tab: 'dashboard', shown: '[data-card-key]' },
    open: async (page, translate) => {
      await page.goto(`${builtAppOrigin}/?accessSetup=1`);
      const form = page.locator('.access-setup');
      await form.waitFor();
      await page.evaluate(settle);
      await form.locator('input[type="radio"][value="oidc"]').check({ force: true });
      await page
        .getByRole('button', { name: translate('accessSetup.continue'), exact: true })
        .click();
      const microsoft = form.locator('input[name="login-kind"][value="microsoft"]');
      await microsoft.waitFor();
      // A forced click does not wait for the new step to stand still.
      await page.evaluate(settle);
      await microsoft.check({ force: true });
    },
    text: '00000000-0000-0000-0000-000000000000'
  }
};

for (const [place, { target, open, hint, text }] of Object.entries(HINTS))
  browserTest(`a hint too long for its field ends in dots in ${place}`, (browser) =>
    onPhones(browser, {
      target,
      read: async (page, translate) => {
        await open?.(page, translate);
        const expected = text ?? translate(hint);
        await page.getByPlaceholder(expected, { exact: true }).first().waitFor();
        return hintsCutShort(page, expected);
      }
    })
  );

browserTest('the cache filter on Downloads keeps each word inside its button', (browser) =>
  onPhones(browser, {
    target: { route: downloadsRoute(), tab: 'downloads', shown: '.downloads-header' },
    read: async (page, translate) => {
      const words = ['hitMissAll', 'hitMissHit', 'hitMissMiss'].map((key) =>
        translate(`downloads.tab.filters.${key}`)
      );
      const filter = page
        .getByRole('radiogroup')
        .filter({ visible: true })
        .filter({ hasText: words.join('') });
      await filter.waitFor();
      const past = await textPastItsBox(page, filter, { frame: `[${BOX}], [role="radio"]` });
      const outside = await page
        .getByRole('radiogroup')
        .filter({ visible: true })
        .evaluateAll((groups) =>
          groups
            .filter((group) => group.getBoundingClientRect().right > globalThis.innerWidth)
            .map((group) => `the buttons "${group.textContent}" end outside the window`)
        );
      return [...past, ...outside];
    }
  })
);
