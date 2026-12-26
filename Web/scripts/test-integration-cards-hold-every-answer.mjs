import { iso } from './live-refetch-harness.mjs';
import {
  checkLoadingHeights,
  dockerCard,
  grafanaCard,
  signedIn,
  statusKey
} from './retry-card.mjs';
import { expandAll, managementCard, sectionToggle } from './tab-page.mjs';
import { translator } from './transpile-module.mjs';

/**
 * Cards of Management > Integrations in the states with the most text: while the first read is out
 * they are as high as with its answer, also when they are closed and on a phone, where the status
 * in the header has a line of its own. In the built app. Needs a build and `PLAYWRIGHT_PATH`.
 */

const t = translator('en');

checkLoadingHeights(
  {
    'the closed Epic card': signedIn('epic'),
    'the closed Xbox card': signedIn('xbox'),
    'the closed Battle.net card': dockerCard('battlenet', true),
    'the closed Riot card': dockerCard('riot', true),
    'the closed Grafana card': grafanaCard(false, 'publicOption'),
    'the Xbox card with the end of its login': {
      ...signedIn('xbox', { expiresAtUtc: iso(40.5 * 24 * 3600) }),
      prepare: expandAll,
      arrived: (page) =>
        managementCard(page, `${statusKey('xbox')}.title`).getByText(
          t(`${statusKey('xbox')}.connectedDesc`),
          { exact: true }
        )
    },
    'the Grafana card with secured access': {
      ...grafanaCard(true, 'securedDescription'),
      // Its Prometheus example, closed at first, has more lines with secured access.
      prepare: (page) => sectionToggle(page, 'management.grafana.title').click()
    }
  },
  [1440, 390, 320]
);
