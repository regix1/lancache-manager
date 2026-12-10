import assert from 'node:assert/strict';
import test from 'node:test';
import { drawCorruptionCard } from './removal-managers.mjs';
import { make } from './transpile-module.mjs';

const isCardDiskActionBlocked = make(
  'src/utils/cardDirectoryNotice.ts',
  'isCardDiskActionBlocked',
  {}
);
const resolveCardNotice = make('src/utils/cardDirectoryNotice.ts', 'resolveCardNotice', {});

const live = {
  cacheReadOnly: false,
  logsReadOnly: false,
  cacheDiskFull: false,
  logsDiskFull: false,
  cacheExist: true,
  logsExist: true,
  checkingPermissions: false,
  nginxReopenGate: { available: true, messageKey: null }
};

test('a full logs disk blocks every action that rewrites the logs, and a full cache disk blocks none', () => {
  const rewritesLogs = { cacheWrite: true, cacheRead: false, logsWrite: true, nginx: false };
  const cacheOnly = { cacheWrite: true, cacheRead: false, logsWrite: false, nginx: false };

  assert.equal(
    isCardDiskActionBlocked(rewritesLogs, { ...live, logsDiskFull: true }),
    true,
    'a full logs disk did not block an action that rewrites the logs'
  );
  assert.equal(
    isCardDiskActionBlocked(rewritesLogs, { ...live, cacheDiskFull: true }),
    false,
    'a full cache disk blocked a removal that frees cache space'
  );
  assert.equal(
    isCardDiskActionBlocked(cacheOnly, { ...live, logsDiskFull: true }),
    false,
    'a full logs disk blocked a cache-only action'
  );
});

test('a full disk is told on the page', () => {
  const cacheNotice = resolveCardNotice(
    { cacheWrite: true, cacheRead: false, logsWrite: false, nginx: false },
    { ...live, cacheDiskFull: true }
  );
  assert.equal(
    cacheNotice?.titleKey,
    'management.directoryNotice.cacheDiskFullTitle',
    'a full cache disk did not report cacheDiskFullTitle'
  );
  assert.equal(
    cacheNotice?.body?.key,
    'management.directoryNotice.cacheDiskFullDescription',
    'a full cache disk did not report cacheDiskFullDescription'
  );

  const logsNotice = resolveCardNotice(
    { cacheWrite: false, cacheRead: false, logsWrite: true, nginx: false },
    { ...live, logsDiskFull: true }
  );
  assert.equal(
    logsNotice?.titleKey,
    'management.directoryNotice.logsDiskFullTitle',
    'a full logs disk did not report logsDiskFullTitle'
  );
});

test('the corruption card refuses a repeated-miss removal on a full logs disk and says why', async () => {
  const mountWith = async (logsDiskFull) => {
    const elements = await drawCorruptionCard([], {
      useDirectoryPermissionsContext: () => ({
        logsReadOnly: false,
        cacheReadOnly: false,
        logsDiskFull,
        cacheDiskFull: false,
        logsExist: true,
        cacheExist: true,
        checkingPermissions: false
      })
    });
    return elements.filter((element) =>
      Object.values(element.props).some(
        (value) =>
          typeof value === 'string' &&
          value.includes('management.directoryNotice.logsDiskFullTitle')
      )
    );
  };

  const blocked = await mountWith(true);
  assert.ok(
    blocked.length > 0,
    'the corruption card did not name logsDiskFullTitle when the logs disk was full'
  );

  const allowed = await mountWith(false);
  assert.equal(
    allowed.length,
    0,
    'the corruption card still named logsDiskFullTitle when the logs disk had free space'
  );
});
