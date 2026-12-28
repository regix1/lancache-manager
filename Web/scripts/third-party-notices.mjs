#!/usr/bin/env node
/**
 * third-party-notices.mjs
 *
 * Generates THIRD-PARTY-NOTICES.txt from the shipped NuGet, Rust, npm, font, and
 * copied drawing components, downloads the matching SteamKit2 source archive into
 * third-party-source/ when missing, and checks in --check mode that both stay
 * current with the lock files and project file in git.
 *
 * Usage:
 *   node scripts/third-party-notices.mjs
 *   node scripts/third-party-notices.mjs --check
 *
 * Exit codes: 0 = ok, 1 = out of date or failed.
 */

import { execFileSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import {
  existsSync,
  mkdirSync,
  mkdtempSync,
  readdirSync,
  readFileSync,
  renameSync,
  rmSync,
  unlinkSync,
  writeFileSync
} from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join, relative, resolve } from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';

const __dirname = dirname(fileURLToPath(import.meta.url));
const WEB_ROOT = resolve(__dirname, '..');
const REPO_ROOT = resolve(WEB_ROOT, '..');
const LICENSE_TEXTS_DIR = resolve(__dirname, 'license-texts');

const CARGO_ABOUT_VERSION = '0.9.3';
const CARGO_ABOUT_ARCHIVE = `cargo-about-${CARGO_ABOUT_VERSION}-x86_64-unknown-linux-musl`;
const CARGO_ABOUT_URL = `https://github.com/EmbarkStudios/cargo-about/releases/download/${CARGO_ABOUT_VERSION}/${CARGO_ABOUT_ARCHIVE}.tar.gz`;
const CARGO_ABOUT_SHA256 = '3ad1e94ea1e63d69d1961f4fb15ccbbe9575d906111f96d2cb4dce6df48f71b4';
const CARGO_ABOUT_CONTAINER = 'lmt-notices-cargo-about';

const NOTICES_FILE = 'THIRD-PARTY-NOTICES.txt';
const SOURCE_DIR = 'third-party-source';
const PACKAGE_LOCK_FILE = 'Web/package-lock.json';
const CARGO_LOCK_FILE = 'rust-processor/Cargo.lock';
const PROJECT_FILE = 'Api/LancacheManager/LancacheManager.csproj';
const ASSETS_FILE = 'Api/LancacheManager/obj/project.assets.json';
const CARGO_TOML_FILE = 'rust-processor/Cargo.toml';
const REGENERATE_COMMAND = 'npm run notices';
const HASH_PREFIX = 'Dependencies-SHA256: ';

// @microsoft/signalr ships no license file; copyright is from LICENSE.txt in dotnet/aspnetcore.
const SIGNALR_COPYRIGHT = 'Copyright (c) .NET Foundation and Contributors';

const EXTRA_CRATE_COLLECTOR = `
import json, os, sys
with open("/out/crates.json", "r", encoding="utf-8") as fh:
    report = json.load(fh)
own = sys.argv[1]
seen = {}
for lic in report.get("licenses", []):
    for used in lic.get("used_by", []):
        crate = used["crate"]
        if crate["name"] == own:
            continue
        key = f'{crate["name"]}@{crate["version"]}'
        if key not in seen:
            seen[key] = os.path.dirname(crate["manifest_path"])
out = {}
for key in sorted(seen):
    root = seen[key]
    found = []
    for cur, dirs, files in os.walk(root):
        dirs.sort()
        for file_name in sorted(files):
            if file_name.startswith("NOTICE") or file_name in ("LICENSE-THIRD-PARTY", "LICENSE-UNICODE"):
                full = os.path.join(cur, file_name)
                rel = os.path.relpath(full, root).replace(os.sep, "/")
                with open(full, "r", encoding="utf-8") as ef:
                    found.append({"path": rel, "text": ef.read()})
    if found:
        out[key] = found
with open("/out/extra-files.json", "w", encoding="utf-8") as fh:
    json.dump(out, fh)
`;

function normalizeLf(text) {
  const withoutBom = text.charCodeAt(0) === 0xfeff ? text.slice(1) : text;
  return withoutBom.replace(/\r\n/g, '\n').replace(/\r/g, '\n');
}

function compareText(a, b) {
  if (a < b) return -1;
  if (a > b) return 1;
  return 0;
}

function compareParts(a, b) {
  return compareText(a.name, b.name) || compareText(a.version, b.version);
}

function sha256Hex(text) {
  return createHash('sha256').update(text, 'utf8').digest('hex');
}

function extractCopyrightLines(text) {
  const lines = normalizeLf(text).split('\n');
  const seen = new Set();
  const result = [];
  for (const raw of lines) {
    const line = raw.trim();
    if (
      !/^(?:Portions\s+)?Copyright(?:\s+(?:\([cC]\)|©|\d{4}|for\b|by\b|The\b|[A-Z]))|^©/.test(line)
    ) {
      continue;
    }
    if (/\[yyyy\]|<year>|<copyright holders>|<name of author>/i.test(line)) {
      continue;
    }
    if (/^COPYRIGHT AND PERMISSION NOTICE$/i.test(line)) {
      continue;
    }
    if (/^Copyright Holder[.(]/i.test(line)) {
      continue;
    }
    if (!seen.has(line)) {
      seen.add(line);
      result.push(line);
    }
  }
  return result;
}

function readStandardLicense(spdx) {
  const filePath = resolve(LICENSE_TEXTS_DIR, `${spdx}.txt`);
  if (!existsSync(filePath)) {
    throw new Error(`Missing standard license text file: ${filePath}`);
  }
  return normalizeLf(readFileSync(filePath, 'utf8')).trimEnd();
}

function fillStandardLicense(spdx, copyright) {
  const template = readStandardLicense(spdx);
  if (spdx !== 'MIT') {
    return template;
  }
  const noticeLine = /^(?:Portions\s+)?Copyright\b|^\(c\)|^©/i.test(copyright)
    ? copyright
    : `Copyright (c) ${copyright}`;
  const updated = template.replace('Copyright (c) <year> <copyright holders>', noticeLine);
  if (updated === template) {
    throw new Error('Could not find MIT copyright template line in MIT.txt');
  }
  return updated;
}

function rtfToPlainText(rtf) {
  const skipped = new Set([
    'fonttbl',
    'colortbl',
    'stylesheet',
    'info',
    'generator',
    'mmathPr',
    'pntxtb',
    'pntxta'
  ]);
  const stack = [];
  let skipDepth = 0;
  let out = '';
  let i = 0;
  while (i < rtf.length) {
    const ch = rtf[i];
    if (ch === '{') {
      stack.push(skipDepth > 0);
      i += 1;
      if (rtf[i] === '\\' && rtf[i + 1] === '*') {
        skipDepth += 1;
        i += 2;
      } else if (rtf[i] === '\\') {
        const match = /^\\([a-zA-Z]+)/.exec(rtf.slice(i));
        if (match && skipped.has(match[1])) {
          skipDepth += 1;
          i += match[0].length;
        }
      }
      continue;
    }
    if (ch === '}') {
      const wasSkipped = stack.pop();
      if (wasSkipped === false && skipDepth > 0) {
        skipDepth -= 1;
      } else if (stack.length === 0) {
        skipDepth = 0;
      }
      i += 1;
      continue;
    }
    if (ch === '\\') {
      const next = rtf[i + 1];
      if (next === '\\' || next === '{' || next === '}') {
        if (skipDepth === 0) out += next;
        i += 2;
        continue;
      }
      if (next === "'") {
        const hex = rtf.slice(i + 2, i + 4);
        if (skipDepth === 0 && /^[0-9a-fA-F]{2}$/.test(hex)) {
          out += String.fromCharCode(parseInt(hex, 16));
        }
        i += 4;
        continue;
      }
      const wordMatch = /^\\([a-zA-Z]+)(-?\d*) ?/.exec(rtf.slice(i));
      if (wordMatch) {
        if (skipDepth === 0) {
          if (wordMatch[1] === 'par' || wordMatch[1] === 'line') out += '\n';
          else if (wordMatch[1] === 'tab') out += '\t';
        }
        i += wordMatch[0].length;
        continue;
      }
      i += 2;
      continue;
    }
    if (skipDepth === 0 && ch !== '\r' && ch !== '\n' && ch !== '\0') {
      out += ch;
    }
    i += 1;
  }
  return out
    .split('\n')
    .map((line) => line.replace(/[ \t]+$/, ''))
    .join('\n')
    .trim();
}

function readSteamKitVersion(project) {
  const normalized = normalizeLf(project);
  const pattern = /<PackageReference\b([^>]*?)(?:\/>|>([\s\S]*?)<\/PackageReference>)/g;
  let match = pattern.exec(normalized);
  while (match !== null) {
    const attrs = match[1];
    const include = /\bInclude="([^"]+)"/.exec(attrs)?.[1];
    if (include === 'SteamKit2') {
      const version = /\bVersion="([^"]+)"/.exec(attrs)?.[1];
      if (!version) {
        throw new Error(`SteamKit2 PackageReference in ${PROJECT_FILE} has no Version attribute.`);
      }
      return version;
    }
    match = pattern.exec(normalized);
  }
  throw new Error(`Could not find SteamKit2 PackageReference in ${PROJECT_FILE}.`);
}

function readOwnCrateName(cargoToml) {
  const lines = normalizeLf(cargoToml).split('\n');
  let inPackage = false;
  for (const raw of lines) {
    const line = raw.trim();
    if (/^\[/.test(line)) {
      inPackage = line === '[package]';
      continue;
    }
    if (inPackage) {
      const match = /^name\s*=\s*"([^"]+)"/.exec(line);
      if (match) return match[1];
    }
  }
  throw new Error(`Could not read [package] name from ${CARGO_TOML_FILE}.`);
}

function readNugetCacheRoot() {
  if (process.env.NUGET_PACKAGES) {
    return process.env.NUGET_PACKAGES;
  }
  const output = execFileSync('dotnet', ['nuget', 'locals', 'global-packages', '--list'], {
    cwd: REPO_ROOT,
    encoding: 'utf8'
  });
  const match = /global-packages:\s*(.+)/i.exec(output);
  if (!match) {
    throw new Error(`Could not determine NuGet global-packages folder from: ${output.trim()}`);
  }
  return match[1].trim();
}

/**
 * Computes sorted "name version" lines for the shipped dependencies tracked in git.
 * Limit: Web/package-lock.json contains 42 entries with neither dev nor devOptional,
 * while only 20 are bundled into the page; this check tracks all 42 and will not
 * notice a source file that starts importing one of the other 22.
 */
export function dependencyList({ packageLock, cargoLock, project }) {
  const entries = [];

  const lock = JSON.parse(normalizeLf(packageLock));
  if (!lock || typeof lock !== 'object' || !lock.packages || typeof lock.packages !== 'object') {
    throw new Error(`${PACKAGE_LOCK_FILE} is missing its packages object.`);
  }
  for (const [key, entry] of Object.entries(lock.packages)) {
    if (key === '' || entry.dev || entry.devOptional) {
      continue;
    }
    const name = entry.name ? entry.name : key.replace(/^.*node_modules\//, '');
    if (!name || !entry.version) {
      throw new Error(`Invalid package-lock entry: ${key}`);
    }
    entries.push(`${name} ${entry.version}`);
  }

  let inPackage = false;
  let crateName = '';
  let crateVersion = '';
  let hasChecksum = false;
  const flushCrate = () => {
    if (inPackage && hasChecksum) {
      if (!crateName || !crateVersion) {
        throw new Error(`Incomplete [[package]] block in ${CARGO_LOCK_FILE}.`);
      }
      entries.push(`${crateName} ${crateVersion}`);
    }
  };
  for (const raw of normalizeLf(cargoLock).split('\n')) {
    const line = raw.trim();
    if (line === '[[package]]') {
      flushCrate();
      inPackage = true;
      crateName = '';
      crateVersion = '';
      hasChecksum = false;
      continue;
    }
    if (/^\[/.test(line)) {
      flushCrate();
      inPackage = false;
      continue;
    }
    if (!inPackage) continue;
    const nameMatch = /^name\s*=\s*"([^"]+)"/.exec(line);
    if (nameMatch) crateName = nameMatch[1];
    const versionMatch = /^version\s*=\s*"([^"]+)"/.exec(line);
    if (versionMatch) crateVersion = versionMatch[1];
    if (/^checksum\s*=/.test(line)) hasChecksum = true;
  }
  flushCrate();

  const normalizedProject = normalizeLf(project);
  const refPattern = /<PackageReference\b([^>]*?)(?:\/>|>([\s\S]*?)<\/PackageReference>)/g;
  let refMatch = refPattern.exec(normalizedProject);
  while (refMatch !== null) {
    const attrs = refMatch[1];
    const body = refMatch[2] ? refMatch[2] : '';
    if (!/<PrivateAssets>\s*all\s*<\/PrivateAssets>/i.test(body)) {
      const include = /\bInclude="([^"]+)"/.exec(attrs)?.[1];
      const version = /\bVersion="([^"]+)"/.exec(attrs)?.[1];
      if (!include || !version) {
        throw new Error(`Incomplete PackageReference element in ${PROJECT_FILE}: ${refMatch[0]}`);
      }
      entries.push(`${include} ${version}`);
    }
    refMatch = refPattern.exec(normalizedProject);
  }

  return entries.sort(compareText);
}

// Versions match the releases the copied drawings came from, not installed packages.
function drawingParts() {
  const octiconsBody = readStandardLicense('octicons');
  const lucideBody = readStandardLicense('lucide');
  return [
    {
      name: '@primer/octicons',
      version: '19.44.0',
      license: 'MIT',
      copyright: extractCopyrightLines(octiconsBody).join('; '),
      texts: [{ label: null, body: octiconsBody }]
    },
    {
      name: 'lucide',
      version: '0.542.0',
      license: 'ISC',
      copyright: extractCopyrightLines(lucideBody).join('; '),
      texts: [{ label: null, body: lucideBody }]
    }
  ];
}

async function npmParts() {
  const viteEntry = pathToFileURL(resolve(WEB_ROOT, 'node_modules/vite/dist/node/index.js')).href;
  const { build } = await import(viteEntry);
  const outDir = mkdtempSync(join(tmpdir(), 'lmt-notices-vite-'));
  const previousCwd = process.cwd();
  let items;
  try {
    process.chdir(WEB_ROOT);
    await build({
      logLevel: 'warn',
      build: {
        license: { fileName: 'license.json' },
        outDir,
        emptyOutDir: false
      }
    });
    items = JSON.parse(normalizeLf(readFileSync(join(outDir, 'license.json'), 'utf8')));
  } finally {
    process.chdir(previousCwd);
    rmSync(outDir, { recursive: true, force: true });
  }

  const standardUsed = [];
  const parts = [];
  for (const item of items) {
    const { name: packageName, version: packageVersion, identifier, text: rawItemBody } = item;
    const rawBody = typeof rawItemBody === 'string' ? normalizeLf(rawItemBody).trim() : '';
    let licenseBody = rawBody;
    let copyright = '';
    if (!licenseBody && packageName === '@microsoft/signalr') {
      copyright = SIGNALR_COPYRIGHT;
      licenseBody = fillStandardLicense('MIT', copyright);
      standardUsed.push(`${packageName} ${packageVersion} (MIT.txt)`);
    } else if (!licenseBody) {
      throw new Error(`npm package ${packageName} ${packageVersion} has no license text.`);
    } else {
      const copyrightLines = extractCopyrightLines(licenseBody);
      if (copyrightLines.length === 0) {
        throw new Error(`npm package ${packageName} ${packageVersion} has no copyright line.`);
      }
      copyright = copyrightLines.join('; ');
    }
    parts.push({
      name: packageName,
      version: packageVersion,
      license: identifier,
      copyright,
      texts: [{ label: null, body: licenseBody }]
    });
  }
  parts.sort(compareParts);

  const fontDir = resolve(WEB_ROOT, 'node_modules/@fontsource/outfit');
  const fontPkg = JSON.parse(normalizeLf(readFileSync(join(fontDir, 'package.json'), 'utf8')));
  const fontLicense = normalizeLf(readFileSync(join(fontDir, 'LICENSE'), 'utf8')).trim();
  const fontCopyrightLines = extractCopyrightLines(fontLicense);
  if (fontCopyrightLines.length === 0) {
    throw new Error('@fontsource/outfit LICENSE has no copyright line.');
  }
  const font = {
    name: fontPkg.name,
    version: fontPkg.version,
    license: fontPkg.license,
    copyright: fontCopyrightLines.join('; '),
    texts: [{ label: null, body: fontLicense }]
  };

  return { parts, font, standardUsed };
}

function crateParts() {
  const ownPackageId = readOwnCrateName(readFileSync(resolve(REPO_ROOT, CARGO_TOML_FILE), 'utf8'));
  const rustDir = resolve(REPO_ROOT, 'rust-processor');
  const outDir = mkdtempSync(join(tmpdir(), 'lmt-notices-cargo-'));
  writeFileSync(join(outDir, 'extra-collect.py'), EXTRA_CRATE_COLLECTOR, 'utf8');
  const containerScript = [
    'set -euo pipefail',
    `A=${CARGO_ABOUT_ARCHIVE}`,
    'cd /tmp',
    `curl -fsSLO ${CARGO_ABOUT_URL}`,
    `echo "${CARGO_ABOUT_SHA256}  $A.tar.gz" | sha256sum -c -`,
    'tar xzf "$A.tar.gz"',
    '"/tmp/$A/cargo-about" generate --manifest-path /src/Cargo.toml --config /src/about.toml --locked --fail --format json -o /out/crates.json',
    `python3 /out/extra-collect.py ${ownPackageId}`
  ].join('\n');

  let report;
  let extraFiles;
  try {
    execFileSync(
      'docker',
      [
        'run',
        '--rm',
        '--name',
        CARGO_ABOUT_CONTAINER,
        '-v',
        `${rustDir}:/src:ro`,
        '-v',
        `${outDir}:/out`,
        'rust:1.94',
        'bash',
        '-ec',
        containerScript
      ],
      { stdio: ['ignore', 'inherit', 'inherit'] }
    );
    report = JSON.parse(normalizeLf(readFileSync(join(outDir, 'crates.json'), 'utf8')));
    extraFiles = JSON.parse(normalizeLf(readFileSync(join(outDir, 'extra-files.json'), 'utf8')));
  } finally {
    rmSync(outDir, { recursive: true, force: true });
  }

  const authorsByKey = new Map();
  for (const item of report.crates) {
    const pkg = item.package;
    const { name: packageName, version: packageVersion } = pkg;
    if (packageName === ownPackageId) continue;
    authorsByKey.set(
      `${packageName}@${packageVersion}`,
      Array.isArray(pkg.authors) ? pkg.authors : []
    );
  }

  const byKey = new Map();
  for (const lic of report.licenses) {
    const licenseBody = normalizeLf(lic.text).trim();
    if (!licenseBody) {
      throw new Error(`cargo-about returned an empty license text for ${lic.id}.`);
    }
    for (const used of lic.used_by) {
      const { name: crateId, version: crateVersion } = used.crate;
      if (crateId === ownPackageId) continue;
      const key = `${crateId}@${crateVersion}`;
      let entry = byKey.get(key);
      if (!entry) {
        entry = {
          name: crateId,
          version: crateVersion,
          licenseIds: new Set(),
          texts: [],
          seenBodies: new Set()
        };
        byKey.set(key, entry);
      }
      entry.licenseIds.add(lic.id);
      if (!entry.seenBodies.has(licenseBody)) {
        entry.seenBodies.add(licenseBody);
        entry.texts.push({ label: null, body: licenseBody });
      }
    }
  }

  const parts = [];
  for (const [key, entry] of byKey) {
    const extras = extraFiles[key] ? extraFiles[key] : [];
    for (const extra of extras) {
      const extraBody = normalizeLf(extra.text).trim();
      if (extraBody && !entry.seenBodies.has(extraBody)) {
        entry.seenBodies.add(extraBody);
        entry.texts.push({ label: extra.path, body: extraBody });
      }
    }
    if (entry.texts.length === 0) {
      throw new Error(`Rust crate ${entry.name} ${entry.version} has no license text.`);
    }
    const copyrightLines = [];
    const seenCopyright = new Set();
    for (const doc of entry.texts) {
      for (const line of extractCopyrightLines(doc.body)) {
        if (!seenCopyright.has(line)) {
          seenCopyright.add(line);
          copyrightLines.push(line);
        }
      }
    }
    const authors = authorsByKey.get(key) ? authorsByKey.get(key) : [];
    const copyright =
      copyrightLines.length > 0
        ? copyrightLines.join('; ')
        : authors.length > 0
          ? authors.join(', ')
          : 'Copyright holder not stated in crate files';
    parts.push({
      name: entry.name,
      version: entry.version,
      license: [...entry.licenseIds].sort(compareText).join(' AND '),
      copyright,
      texts: entry.texts
    });
  }
  parts.sort(compareParts);
  return { parts };
}

function collectNugetNoticeFiles(dir) {
  const skippedTopDirs = new Set([
    'lib',
    'runtimes',
    'ref',
    'build',
    'buildTransitive',
    'analyzers',
    'tools'
  ]);
  const files = [];
  const walk = (current, isTop) => {
    const items = readdirSync(current, { withFileTypes: true }).sort((a, b) =>
      compareText(a.name, b.name)
    );
    for (const item of items) {
      const fileName = item.name;
      const full = join(current, fileName);
      if (item.isDirectory()) {
        if (isTop && skippedTopDirs.has(fileName)) continue;
        walk(full, false);
      } else if (
        item.isFile() &&
        /^(license|notice|third[-_]?party)/i.test(fileName) &&
        !/\.nuspec$/i.test(fileName)
      ) {
        files.push({
          fileName,
          rel: relative(dir, full).replace(/\\/g, '/'),
          full
        });
      }
    }
  };
  walk(dir, true);
  return files;
}

function nugetParts() {
  const assetsPath = resolve(REPO_ROOT, ASSETS_FILE);
  if (!existsSync(assetsPath)) {
    throw new Error(`Missing ${ASSETS_FILE}; run dotnet restore lancache-manager.sln first.`);
  }
  const projectSteamKitVersion = readSteamKitVersion(
    readFileSync(resolve(REPO_ROOT, PROJECT_FILE), 'utf8')
  );
  const assets = JSON.parse(normalizeLf(readFileSync(assetsPath, 'utf8')));
  const net10 = assets.targets?.['net10.0'];
  if (!net10) {
    throw new Error(`${ASSETS_FILE} has no net10.0 target.`);
  }
  const cacheRoot = readNugetCacheRoot();
  const hasRealFile = (section) =>
    section !== undefined &&
    Object.keys(section).some((key) => key !== '_._' && !key.endsWith('/_._'));

  const standardUsed = [];
  const otherParts = [];
  let steamKit = null;

  for (const [idVersion, target] of Object.entries(net10)) {
    if (
      !hasRealFile(target.runtime) &&
      !hasRealFile(target.runtimeTargets) &&
      !hasRealFile(target.native)
    ) {
      continue;
    }
    const slash = idVersion.indexOf('/');
    const packageName = idVersion.slice(0, slash);
    const packageVersion = idVersion.slice(slash + 1);
    const pkgDir = join(cacheRoot, packageName.toLowerCase(), packageVersion);
    const nuspecPath = join(pkgDir, `${packageName.toLowerCase()}.nuspec`);
    if (!existsSync(nuspecPath)) {
      throw new Error(`Missing NuGet specification file: ${nuspecPath}`);
    }
    const nuspec = normalizeLf(readFileSync(nuspecPath, 'utf8'));
    const licenseMatch = /<license\s+type="([^"]+)"[^>]*>([^<]+)<\/license>/.exec(nuspec);
    const nuspecCopyright = (/<copyright>([\s\S]*?)<\/copyright>/.exec(nuspec)?.[1] ?? '').trim();
    const nuspecAuthors = (/<authors>([\s\S]*?)<\/authors>/.exec(nuspec)?.[1] ?? '').trim();

    const files = collectNugetNoticeFiles(pkgDir);
    const licenseTexts = [];
    const noticeTexts = [];
    for (const file of files) {
      const raw = normalizeLf(readFileSync(file.full, 'utf8'));
      const docBody = /\.rtf$/i.test(file.fileName) ? rtfToPlainText(raw) : raw.trim();
      if (!docBody) continue;
      if (/^license/i.test(file.fileName)) {
        licenseTexts.push({ label: null, body: docBody });
      } else {
        noticeTexts.push({ label: file.rel, body: docBody });
      }
    }

    let licenseId = '';
    if (licenseMatch?.[1] === 'expression') {
      licenseId = licenseMatch[2].trim();
    } else if (licenseMatch?.[1] === 'file' && licenseTexts.length > 0) {
      licenseId = /^The MIT License|^MIT License/m.test(licenseTexts[0].body)
        ? 'MIT'
        : licenseMatch[2].trim();
    } else {
      throw new Error(
        `NuGet package ${packageName} ${packageVersion} has no recognized license entry.`
      );
    }

    const extractedCopyright = licenseTexts
      .flatMap((item) => extractCopyrightLines(item.body))
      .filter((line, index, all) => all.indexOf(line) === index)
      .join('; ');
    const copyright = nuspecCopyright || extractedCopyright || nuspecAuthors;
    if (!copyright) {
      throw new Error(
        `NuGet package ${packageName} ${packageVersion} has no copyright or author line.`
      );
    }

    if (packageName === 'SteamKit2') {
      if (packageVersion !== projectSteamKitVersion) {
        throw new Error(
          `Restored SteamKit2 version (${packageVersion}) does not match ${PROJECT_FILE} (${projectSteamKitVersion}).`
        );
      }
      const commit = /<repository\b[^>]*\bcommit="([0-9a-f]+)"/i.exec(nuspec)?.[1];
      if (!commit) {
        throw new Error(
          `SteamKit2 ${packageVersion} .nuspec is missing a <repository commit="...">.`
        );
      }
      if (licenseTexts.length === 0) {
        throw new Error(`SteamKit2 ${packageVersion} package folder has no license.txt file.`);
      }
      steamKit = {
        name: packageName,
        version: packageVersion,
        license: licenseId,
        copyright,
        commit,
        packageLicenseText: licenseTexts[0].body,
        lgplText: fillStandardLicense('LGPL-2.1-only', '')
      };
      standardUsed.push(`${packageName} ${packageVersion} (LGPL-2.1-only.txt)`);
      continue;
    }

    const texts = [];
    if (licenseTexts.length === 0) {
      texts.push({ label: null, body: fillStandardLicense(licenseId, copyright) });
      standardUsed.push(`${packageName} ${packageVersion} (${licenseId}.txt)`);
    } else {
      texts.push(...licenseTexts);
    }
    texts.push(...noticeTexts);
    otherParts.push({
      name: packageName,
      version: packageVersion,
      license: licenseId,
      copyright,
      texts
    });
  }

  if (!steamKit) {
    throw new Error(`SteamKit2 was not found in shipped net10.0 packages in ${ASSETS_FILE}.`);
  }
  otherParts.sort(compareParts);
  standardUsed.sort(compareText);
  return { steamKit, parts: otherParts, standardUsed };
}

async function steamKitSource({ version, commit, repoRoot = REPO_ROOT }) {
  const dir = resolve(repoRoot, SOURCE_DIR);
  const archiveFileName = `SteamKit2-${version}.tar.gz`;
  const targetPath = join(dir, archiveFileName);
  if (existsSync(targetPath)) {
    return { path: targetPath, downloaded: false };
  }
  const url = `https://github.com/SteamRE/SteamKit/archive/${commit}.tar.gz`;
  const response = await fetch(url);
  if (!response.ok) {
    throw new Error(`GET ${url} returned HTTP ${response.status}; archive was not saved.`);
  }
  const bytes = Buffer.from(await response.arrayBuffer());
  mkdirSync(dir, { recursive: true });
  const tempPath = `${targetPath}.tmp`;
  writeFileSync(tempPath, bytes);
  renameSync(tempPath, targetPath);
  for (const entryFile of readdirSync(dir)) {
    if (entryFile !== archiveFileName && /^SteamKit2-.*\.tar\.gz$/.test(entryFile)) {
      unlinkSync(join(dir, entryFile));
    }
  }
  return { path: targetPath, downloaded: true };
}

function groupByText(parts) {
  const groups = new Map();
  for (const part of parts) {
    for (const item of part.texts) {
      const docBody = item.body;
      let group = groups.get(docBody);
      if (!group) {
        group = { entries: [], body: docBody };
        groups.set(docBody, group);
      }
      group.entries.push({
        name: part.name,
        version: part.version,
        license: item.label ? item.label : part.license,
        copyright: part.copyright
      });
    }
  }
  const list = [...groups.values()];
  for (const group of list) {
    group.entries.sort(
      (a, b) =>
        compareText(a.name, b.name) ||
        compareText(a.version, b.version) ||
        compareText(a.license, b.license)
    );
  }
  list.sort((a, b) => compareParts(a.entries[0], b.entries[0]));
  return list;
}

function renderGroups(groups) {
  const separator = '-'.repeat(80);
  return groups
    .map((group) => {
      const header = group.entries
        .map((entry) => `- ${entry.name} ${entry.version} | ${entry.license} | ${entry.copyright}`)
        .join('\n');
      return `${separator}\n${header}\n\n${group.body}`;
    })
    .join('\n\n');
}

function formatNotices({
  depsHash,
  steamKit,
  nuget,
  crates,
  npm,
  font,
  drawings,
  dockerCliNotice,
  dockerComposeNotice
}) {
  const separator = '-'.repeat(80);
  const steamKitBlock = [
    separator,
    `- ${steamKit.name} ${steamKit.version} | ${steamKit.license} | ${steamKit.copyright}`,
    '',
    'LANCache Manager uses SteamKit2. SteamKit2 and its use are covered by the GNU Lesser General Public License, version 2.1.',
    `Source: SteamKit2-${steamKit.version}.tar.gz, in /licenses/ of the Docker image and in third-party-source/ of the repository. Origin: https://github.com/SteamRE/SteamKit/tree/${steamKit.version}`,
    '',
    steamKit.packageLicenseText,
    '',
    steamKit.lgplText
  ].join('\n');

  const lines = [
    'Third-Party Notices for LANCache Manager',
    `${HASH_PREFIX}${depsHash}`,
    '',
    'This file lists the software, font and icon components by other authors included in',
    'LANCache Manager and its Docker image, with their versions, licenses, copyright',
    'lines, and license texts. Where several components share the exact same text,',
    'that text appears once under the list of those components.',
    '',
    '## NuGet packages',
    '',
    steamKitBlock,
    '',
    renderGroups(groupByText(nuget)),
    '',
    '## Rust crates',
    '',
    renderGroups(groupByText(crates)),
    '',
    '## npm packages',
    '',
    renderGroups(groupByText(npm)),
    '',
    '## Font',
    '',
    renderGroups(groupByText([font])),
    '',
    '## Drawings copied into the app',
    '',
    renderGroups(groupByText(drawings)),
    '',
    '## Other components in the Docker image',
    '',
    'The programs in `/app/rust-processor/` contain the Rust standard library, licensed under MIT or Apache-2.0: https://github.com/rust-lang/rust',
    '',
    'The .NET runtime comes with its own license and notices in `/usr/share/dotnet/`.',
    '',
    'docker-ce-cli, docker-buildx-plugin and docker-compose-plugin are licensed under Apache-2.0. Source: https://github.com/docker/cli, https://github.com/docker/buildx, https://github.com/docker/compose',
    '',
    separator,
    'docker-ce-cli NOTICE:',
    '',
    dockerCliNotice,
    '',
    separator,
    'docker-compose-plugin NOTICE:',
    '',
    dockerComposeNotice,
    '',
    separator,
    'The Ubuntu and PostgreSQL packages in the image are unchanged. Their licenses are in `/usr/share/doc/<package>/copyright`. Source: https://launchpad.net/ubuntu and https://apt.postgresql.org',
    '',
    'The game pictures and company logos in the app are described in NOTICE.md: https://github.com/regix1/lancache-manager/blob/HEAD/NOTICE.md',
    ''
  ];
  return lines.join('\n');
}

export function checkNotices(repoRoot = REPO_ROOT) {
  const packageLock = readFileSync(resolve(repoRoot, PACKAGE_LOCK_FILE), 'utf8');
  const cargoLock = readFileSync(resolve(repoRoot, CARGO_LOCK_FILE), 'utf8');
  const project = readFileSync(resolve(repoRoot, PROJECT_FILE), 'utf8');
  const expectedHash = sha256Hex(dependencyList({ packageLock, cargoLock, project }).join('\n'));

  const noticesPath = resolve(repoRoot, NOTICES_FILE);
  if (!existsSync(noticesPath)) {
    return {
      ok: false,
      message: `${NOTICES_FILE} is missing. Run \`${REGENERATE_COMMAND}\` in Web/.`
    };
  }
  const noticesText = normalizeLf(readFileSync(noticesPath, 'utf8'));
  const recordedHash = new RegExp(`^${HASH_PREFIX}([0-9a-f]{64})$`, 'm').exec(noticesText)?.[1];
  if (!recordedHash) {
    return {
      ok: false,
      message: `${NOTICES_FILE} is missing ${HASH_PREFIX}<hash>. Run \`${REGENERATE_COMMAND}\` in Web/.`
    };
  }
  if (recordedHash !== expectedHash) {
    return {
      ok: false,
      message: `${NOTICES_FILE} is out of date with the dependency files (${recordedHash} != ${expectedHash}). Run \`${REGENERATE_COMMAND}\` in Web/.`
    };
  }

  const steamKitVersion = readSteamKitVersion(project);
  const archivePath = resolve(repoRoot, SOURCE_DIR, `SteamKit2-${steamKitVersion}.tar.gz`);
  if (!existsSync(archivePath)) {
    return {
      ok: false,
      message: `Missing ${SOURCE_DIR}/SteamKit2-${steamKitVersion}.tar.gz. Run \`${REGENERATE_COMMAND}\` in Web/.`
    };
  }

  const drawingsSection = renderGroups(groupByText(drawingParts()));
  if (!noticesText.includes(drawingsSection)) {
    return {
      ok: false,
      message: `${NOTICES_FILE} is missing or out of date in its copied drawings section. Run \`${REGENERATE_COMMAND}\` in Web/.`
    };
  }

  return {
    ok: true,
    message: `${NOTICES_FILE} and SteamKit2-${steamKitVersion}.tar.gz are current.`
  };
}

async function writeNotices() {
  const packageLock = readFileSync(resolve(REPO_ROOT, PACKAGE_LOCK_FILE), 'utf8');
  const cargoLock = readFileSync(resolve(REPO_ROOT, CARGO_LOCK_FILE), 'utf8');
  const project = readFileSync(resolve(REPO_ROOT, PROJECT_FILE), 'utf8');
  const depsHash = sha256Hex(dependencyList({ packageLock, cargoLock, project }).join('\n'));

  const nugetResult = nugetParts();
  const sourceResult = await steamKitSource({
    version: nugetResult.steamKit.version,
    commit: nugetResult.steamKit.commit
  });
  const npmResult = await npmParts();
  const crateResult = crateParts();

  const dockerCliNotice = normalizeLf(
    readFileSync(resolve(LICENSE_TEXTS_DIR, 'docker-cli-NOTICE.txt'), 'utf8')
  ).trimEnd();
  const dockerComposeNotice = normalizeLf(
    readFileSync(resolve(LICENSE_TEXTS_DIR, 'docker-compose-NOTICE.txt'), 'utf8')
  ).trimEnd();

  const drawings = drawingParts();
  const content = formatNotices({
    depsHash,
    steamKit: nugetResult.steamKit,
    nuget: nugetResult.parts,
    crates: crateResult.parts,
    npm: npmResult.parts,
    font: npmResult.font,
    drawings,
    dockerCliNotice,
    dockerComposeNotice
  });
  const outputPath = resolve(REPO_ROOT, NOTICES_FILE);
  writeFileSync(outputPath, content, 'utf8');

  console.log(
    `Wrote ${NOTICES_FILE} (${Buffer.byteLength(content, 'utf8')} bytes, sha256=${sha256Hex(content)})`
  );
  console.log(
    `Parts: ${nugetResult.parts.length + 1} NuGet, ${crateResult.parts.length} Rust, ${npmResult.parts.length} npm, 1 font, ${drawings.length} copied drawings`
  );
  console.log(
    `SteamKit2 source: ${sourceResult.path} (${sourceResult.downloaded ? 'downloaded' : 'already present'})`
  );
  console.log('Parts using Web/scripts/license-texts/:');
  for (const item of [...nugetResult.standardUsed, ...npmResult.standardUsed].sort(compareText)) {
    console.log(`  - ${item}`);
  }
}

async function main() {
  if (process.argv.includes('--check')) {
    const result = checkNotices(REPO_ROOT);
    if (!result.ok) {
      console.error(result.message);
      return 1;
    }
    console.log(`Notices OK: ${result.message}`);
    return 0;
  }
  await writeNotices();
  return 0;
}

if (process.argv[1] && pathToFileURL(resolve(process.argv[1])).href === import.meta.url) {
  try {
    process.exitCode = await main();
  } catch (err) {
    console.error(err instanceof Error ? err.message : String(err));
    process.exitCode = 1;
  }
}
