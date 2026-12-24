import test from 'node:test';
import {
  assertFooterFits,
  countRoute,
  finishedCount,
  openRemoveDialog,
  started
} from './remove-dialog-page.mjs';
import { withBrowser } from './transpile-module.mjs';

// The Remove dialog of a game in Management > Storage, in the built app (run `npm run build`
// first): while the background hint shows (a queued count) and while the kept-until line shows (a
// finished count), the footer stays inside the viewport without scrolling (only the shortest size
// scrolls the dialog body to its end first), and nothing spills sideways at every size checked.

const KEPT_UNTIL = new Date(Date.now() + 86_400_000).toISOString();

test(
  'the Remove dialog keeps its footer on screen while the background hint or the kept-until line shows',
  { skip: !process.env.PLAYWRIGHT_PATH },
  async () => {
    await withBrowser(async (browser) => {
      const queued = await openRemoveDialog(
        browser,
        countRoute(started('queued'), { isProcessing: true, percentComplete: 0 })
      );
      try {
        await assertFooterFits(
          queued.page,
          'Counting in the background keeps the result for one hour.'
        );
      } finally {
        await queued.context.close();
      }

      const finished = await openRemoveDialog(
        browser,
        countRoute(started('running'), finishedCount(KEPT_UNTIL))
      );
      try {
        await assertFooterFits(finished.page, 'Count kept until');
      } finally {
        await finished.context.close();
      }
    });
  }
);
