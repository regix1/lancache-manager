import assert from 'node:assert/strict';
import { mkdirSync, mkdtempSync, readFileSync, rmSync, unlinkSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join, resolve } from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';
import { checkNotices, dependencyList } from './third-party-notices.mjs';

const WEB_ROOT = resolve(dirname(fileURLToPath(import.meta.url)), '..');
const REPO_ROOT = resolve(WEB_ROOT, '..');
const PACKAGE_LOCK_PATH = resolve(REPO_ROOT, 'Web/package-lock.json');
const CARGO_LOCK_PATH = resolve(REPO_ROOT, 'rust-processor/Cargo.lock');
const PROJECT_PATH = resolve(REPO_ROOT, 'Api/LancacheManager/LancacheManager.csproj');
const NOTICES_PATH = resolve(REPO_ROOT, 'THIRD-PARTY-NOTICES.txt');

function createSnapshotRepo() {
  const root = mkdtempSync(join(tmpdir(), 'lmt-notices-test-'));
  const packageLock = readFileSync(PACKAGE_LOCK_PATH, 'utf8');
  const cargoLock = readFileSync(CARGO_LOCK_PATH, 'utf8');
  const project = readFileSync(PROJECT_PATH, 'utf8');
  const notices = readFileSync(NOTICES_PATH, 'utf8');
  const steamKitVersion = /<PackageReference Include="SteamKit2" Version="([^"]+)"/.exec(
    project
  )?.[1];
  assert.ok(steamKitVersion, 'expected SteamKit2 PackageReference in LancacheManager.csproj');

  mkdirSync(join(root, 'Web'), { recursive: true });
  mkdirSync(join(root, 'rust-processor'), { recursive: true });
  mkdirSync(join(root, 'Api/LancacheManager'), { recursive: true });
  mkdirSync(join(root, 'third-party-source'), { recursive: true });

  writeFileSync(join(root, 'Web/package-lock.json'), packageLock, 'utf8');
  writeFileSync(join(root, 'rust-processor/Cargo.lock'), cargoLock, 'utf8');
  writeFileSync(join(root, 'Api/LancacheManager/LancacheManager.csproj'), project, 'utf8');
  writeFileSync(join(root, 'THIRD-PARTY-NOTICES.txt'), notices, 'utf8');
  writeFileSync(join(root, `third-party-source/SteamKit2-${steamKitVersion}.tar.gz`), 'archive');

  return { root, packageLock, cargoLock, project, steamKitVersion };
}

test('checkNotices passes on the repository files', () => {
  const result = checkNotices(REPO_ROOT);
  assert.equal(result.ok, true, result.message);
});

test('dependencyList normalizes CRLF and LF line endings identically', () => {
  const packageLock = readFileSync(PACKAGE_LOCK_PATH, 'utf8');
  const cargoLock = readFileSync(CARGO_LOCK_PATH, 'utf8');
  const project = readFileSync(PROJECT_PATH, 'utf8');

  const lfList = dependencyList({
    packageLock: packageLock.replace(/\r\n/g, '\n'),
    cargoLock: cargoLock.replace(/\r\n/g, '\n'),
    project: project.replace(/\r\n/g, '\n')
  });
  const crlfList = dependencyList({
    packageLock: packageLock.replace(/\r?\n/g, '\r\n'),
    cargoLock: cargoLock.replace(/\r?\n/g, '\r\n'),
    project: project.replace(/\r?\n/g, '\r\n')
  });
  assert.deepEqual(crlfList, lfList);
});

test('checkNotices fails when an npm, Rust, or NuGet version changes', () => {
  const snap = createSnapshotRepo();
  try {
    const lock = JSON.parse(snap.packageLock);
    lock.packages['node_modules/react'].version = '99.0.0';
    writeFileSync(join(snap.root, 'Web/package-lock.json'), JSON.stringify(lock, null, 2));
    let result = checkNotices(snap.root);
    assert.equal(result.ok, false);
    assert.match(result.message, /npm run notices/);

    writeFileSync(join(snap.root, 'Web/package-lock.json'), snap.packageLock);
    const changedCargo = snap.cargoLock.replace(
      /(name = "anyhow"\r?\nversion = ")([^"]+)"/,
      '$199.0.0"'
    );
    assert.notEqual(changedCargo, snap.cargoLock);
    writeFileSync(join(snap.root, 'rust-processor/Cargo.lock'), changedCargo);
    result = checkNotices(snap.root);
    assert.equal(result.ok, false);
    assert.match(result.message, /npm run notices/);

    writeFileSync(join(snap.root, 'rust-processor/Cargo.lock'), snap.cargoLock);
    const changedProject = snap.project.replace(
      /(<PackageReference Include="Cronos" Version=")([^"]+)"/,
      '$199.0.0"'
    );
    assert.notEqual(changedProject, snap.project);
    writeFileSync(join(snap.root, 'Api/LancacheManager/LancacheManager.csproj'), changedProject);
    result = checkNotices(snap.root);
    assert.equal(result.ok, false);
    assert.match(result.message, /npm run notices/);
  } finally {
    rmSync(snap.root, { recursive: true, force: true });
  }
});

test('checkNotices fails when a shipped dependency is added', () => {
  const snap = createSnapshotRepo();
  try {
    const lock = JSON.parse(snap.packageLock);
    lock.packages['node_modules/added-pkg'] = { version: '1.0.0' };
    writeFileSync(join(snap.root, 'Web/package-lock.json'), JSON.stringify(lock, null, 2));
    const result = checkNotices(snap.root);
    assert.equal(result.ok, false);
    assert.match(result.message, /npm run notices/);
  } finally {
    rmSync(snap.root, { recursive: true, force: true });
  }
});

test('checkNotices fails when the SteamKit2 source archive is missing', () => {
  const snap = createSnapshotRepo();
  try {
    unlinkSync(join(snap.root, `third-party-source/SteamKit2-${snap.steamKitVersion}.tar.gz`));
    const result = checkNotices(snap.root);
    assert.equal(result.ok, false);
    assert.match(result.message, /npm run notices/);
  } finally {
    rmSync(snap.root, { recursive: true, force: true });
  }
});

test('checkNotices fails when the copied drawings section is changed', () => {
  const snap = createSnapshotRepo();
  try {
    const notices = readFileSync(join(snap.root, 'THIRD-PARTY-NOTICES.txt'), 'utf8');
    const changedNotices = notices.replace(
      '- @primer/octicons 19.44.0 | MIT |',
      '- @primer/octicons 19.43.0 | MIT |'
    );
    assert.notEqual(changedNotices, notices);
    writeFileSync(join(snap.root, 'THIRD-PARTY-NOTICES.txt'), changedNotices, 'utf8');
    const result = checkNotices(snap.root);
    assert.equal(result.ok, false);
    assert.match(result.message, /npm run notices/);
  } finally {
    rmSync(snap.root, { recursive: true, force: true });
  }
});

test('checkNotices still passes when app version, typescript, or Roslynator.Analyzers change', () => {
  const snap = createSnapshotRepo();
  try {
    const lock = JSON.parse(snap.packageLock);
    lock.version = '99.99.99';
    lock.packages[''].version = '99.99.99';
    lock.packages['node_modules/typescript'].version = '99.0.0';
    writeFileSync(join(snap.root, 'Web/package-lock.json'), JSON.stringify(lock, null, 2));

    const changedCargo = snap.cargoLock.replace(
      /(name = "lancache_processor"\r?\nversion = ")([^"]+)"/,
      '$199.0.0"'
    );
    assert.notEqual(changedCargo, snap.cargoLock);
    writeFileSync(join(snap.root, 'rust-processor/Cargo.lock'), changedCargo);

    const changedProject = snap.project.replace(
      /(<PackageReference Include="Roslynator\.Analyzers" Version=")([^"]+)"/,
      '$199.0.0"'
    );
    assert.notEqual(changedProject, snap.project);
    writeFileSync(join(snap.root, 'Api/LancacheManager/LancacheManager.csproj'), changedProject);

    const result = checkNotices(snap.root);
    assert.equal(result.ok, true, result.message);
  } finally {
    rmSync(snap.root, { recursive: true, force: true });
  }
});

test('notices validation is wired into Web/package.json lint', () => {
  const scripts = JSON.parse(readFileSync(join(WEB_ROOT, 'package.json'), 'utf8')).scripts;
  assert.equal(scripts.notices, 'node scripts/third-party-notices.mjs');
  assert.equal(scripts['validate:notices'], 'node scripts/third-party-notices.mjs --check');
  assert.match(scripts.lint, /npm run validate:notices/);
});
