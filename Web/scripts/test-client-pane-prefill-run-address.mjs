import assert from 'node:assert/strict';
import test from 'node:test';
import { MODES } from './clients-page.mjs';
import { answers, openClients, pickRow } from './tab-page.mjs';
import { server, translator, withBrowser } from './transpile-module.mjs';

// Opens the built app (run `npm run build` first) in Chromium with every API answer faked. A
// nickname whose address a prefill run was recorded under keeps its prefill rule's effect line, in
// host mode (the cache logs the LANCACHE_IP alias) and in bridge mode (the cache logs the Docker
// gateway). Runs only with PLAYWRIGHT_PATH set to a playwright-core install whose Chromium is
// downloaded.

const translate = translator('en');

test(
  "a nickname holding a prefill run's address keeps its prefill rule's effect line",
  { skip: !process.env.PLAYWRIGHT_PATH },
  async () => {
    const hidden = translate('management.sections.clients.effect.hide');
    const wrong = [];
    await withBrowser(async (browser) => {
      for (const { mode, runAddress: address } of MODES) {
        const shared = answers();
        const [desk] = shared['/api/client-groups'];
        const noRun = translate('management.sections.clients.prefill.noRunAddress', {
          addresses: address
        });
        const { context, page } = await openClients(browser, {
          width: 1440,
          language: 'en',
          stored: { 'management-active-section': 'clients' },
          route: server({
            ...shared,
            '/api/client-groups': [{ ...desk, memberIps: [address] }],
            '/api/stats/exclusions': {
              ips: [],
              rules: [{ ip: address, mode: 'hide', traffic: 'prefill', services: [] }],
              unmeasuredPrefillPlatforms: [],
              prefillRunAddresses: [address]
            }
          })
        });
        try {
          await pickRow(page, translate, desk.nickname);
          const lines = (
            await page
              .locator('.split-view-detail section')
              .filter({
                has: page.getByRole('heading', {
                  name: translate('management.sections.clients.sections.stats'),
                  exact: true
                })
              })
              .locator('visible=true')
              .first()
              .innerText()
          )
            .split('\n')
            .map((line) => line.trim())
            .filter((line) => line !== '');
          if (!lines.includes(hidden))
            wrong.push(
              `${mode} mode: the rule on ${address} lost "${hidden}": ${JSON.stringify(lines)}`
            );
          if (lines.includes(noRun))
            wrong.push(`${mode} mode: the rule on ${address} says no run came from it`);
        } finally {
          await context.close();
        }
      }
    });
    assert.deepEqual(wrong, [], "a run's own address keeps the rule's effect line");
  }
);
