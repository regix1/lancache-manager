#!/usr/bin/env node
// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

// Regression harness for the dashboard batch cache leak.
//
// Unlike the other test-*.mjs scripts here, this one needs a RUNNING api and a
// Downloads table with enough rows to make a batch response large. It skips with exit 0
// when the api is not answering, so it is safe to run in a loop with the rest.
//
// The bug: InvalidateLiveCache only incremented a counter that formed part of the cache
// key, so nothing was evicted and old entries kept their memory for their whole window
// while new ones were built beside them, each holding the entire Downloads table as
// pre-serialized json. Every dashboard entry also declared a flat size of 50,000 against
// a byte-denominated SizeLimit, so the limit that should have capped this never fired.
//
// What this asserts is the property that was violated: requesting many DISTINCT cache
// keys must not grow retained memory without bound. Each request below uses a different
// startTime, so each one mints its own entry.
//
// Measure the MANAGED heap, not the working set. On Windows the working set does not shrink
// when the collector frees to its own list, so it climbs monotonically whatever the cache
// does and will fail this test against correct code. An earlier draft asserted on working
// set and reported a 2.3 GB "leak" that was not one. managedMB comes from GC.GetTotalMemory,
// which also counts garbage the collector has not freed yet. So each sample is the lowest
// reading of its window: garbage goes when the collector runs, retained entries stay.
//
// Measured on 120,000 rows. Before the fix: 6 distinct keys retained 804 MB and grew
// linearly. After: 18 distinct keys oscillate within roughly the 500 MB SizeLimit and return
// to the starting value more than once, which is the cache being compacted rather than
// accumulating.
//
// Usage:
//   Security__EnableAuthentication=false dotnet run --project Api/LancacheManager
//   node scripts/test-dashboard-cache-memory.mjs [baseUrl]

const BASE = process.argv[2] ?? 'http://127.0.0.1:5000';
const DISTINCT_KEYS = 18;
const SAMPLE_EVERY = 3;

// Managed growth across the run must stay under this multiple of a single entry. Unbounded
// retention shows up as roughly one entry's worth per request, so 18 keys would be far past
// this. The allowance covers the 500 MB SizeLimit the cache is entitled to fill, collector
// timing, and the image cache sharing that same limit.
const MAX_GROWTH_ENTRIES = 10;

async function get(path) {
  const res = await fetch(`${BASE}${path}`);
  if (!res.ok) throw new Error(`${path} -> ${res.status}`);
  return res;
}

async function memoryMb() {
  const body = await (await get('/api/memory')).json();
  return { managed: body.managedMB, unmanaged: body.unmanagedMB };
}

/** Sends each request and returns the lowest managed memory read after any of them. */
async function lowestManagedMb(paths) {
  let lowest = Infinity;
  for (const path of paths) {
    await (await get(path)).arrayBuffer();
    lowest = Math.min(lowest, (await memoryMb()).managed);
  }
  return lowest;
}

async function main() {
  try {
    await get('/api/memory');
  } catch {
    console.log('SKIP: no api answering at ' + BASE + '. Start it with authentication disabled first.');
    process.exit(0);
  }

  const failures = [];

  // The removed garbage-collection feature must stay removed.
  for (const path of ['/api/gc/settings', '/api/gc/trigger', '/api/system/gc-management/status']) {
    const res = await fetch(`${BASE}${path}`);
    if (res.status !== 404) failures.push(`${path} answered ${res.status}, expected 404`);
  }

  // /api/memory must not report a negative unmanaged figure. It used to compute
  // workingSet minus the last collection's heap size, which are different quantities.
  const mem = await memoryMb();
  if (mem.unmanaged < 0) failures.push(`unmanagedMB is ${mem.unmanaged}, which is not a real quantity`);

  const first = await get('/api/dashboard/batch');
  const firstBytes = Number(first.headers.get('content-length') ?? 0)
    || (await first.clone().text()).length;
  const batch = await first.json();
  // The batch carries download rows only in its recent slice ({ groups, rows }); the section is
  // null when its sub-query failed.
  const recentRows = Array.isArray(batch.recentDownloads?.rows) ? batch.recentDownloads.rows : [];
  const rows = recentRows.length;

  if (rows === 0) {
    console.log(`SKIP: Downloads is empty, so a batch response is too small to measure. Seed rows first.`);
    process.exit(0);
  }

  // A field the frontend never reads must not be on the wire. It stays in the database:
  // LastUrl drives Blizzard, Epic and Xbox detection plus the rust session-join queries.
  for (const dead of ['lastUrl']) {
    if (Object.hasOwn(recentRows[0], dead)) failures.push(`batch rows still carry ${dead}`);
  }

  const entryMb = firstBytes / (1024 * 1024);
  // The same key again and again, so the starting window adds no entry.
  const start = await lowestManagedMb(Array(SAMPLE_EVERY).fill('/api/dashboard/batch'));
  const samples = [];
  const now = Math.floor(Date.now() / 1000);

  for (let sent = 0; sent < DISTINCT_KEYS; sent += SAMPLE_EVERY) {
    // A distinct startTime per request means a distinct cache key, so each mints its own entry.
    const managed = await lowestManagedMb(
      Array.from(
        { length: SAMPLE_EVERY },
        (_, i) => `/api/dashboard/batch?startTime=${now - 9_000_000 - (sent + i) * 100}&endTime=${now}`
      )
    );
    samples.push(managed);
    const keys = String(sent + SAMPLE_EVERY).padStart(2);
    console.log(`  after ${keys} distinct keys: managed ${managed.toFixed(0)} MB`);
  }

  const peak = Math.max(...samples);
  const growth = peak - start;
  const budget = entryMb * MAX_GROWTH_ENTRIES;

  console.log(`\n  entry ~${entryMb.toFixed(1)} MB over ${rows} rows`);
  console.log(`  start ${start.toFixed(0)} MB, peak ${peak.toFixed(0)} MB, growth ${growth.toFixed(0)} MB`);
  console.log(`  budget ${budget.toFixed(0)} MB (${MAX_GROWTH_ENTRIES} entries)`);

  if (growth > budget) {
    failures.push(
      `retained memory grew ${growth.toFixed(0)} MB across ${DISTINCT_KEYS} distinct cache keys, ` +
        `over the ${budget.toFixed(0)} MB budget. Entries are accumulating instead of being bounded.`
    );
  }

  if (failures.length > 0) {
    console.error('\nFAIL');
    for (const f of failures) console.error(`  - ${f}`);
    process.exit(1);
  }

  console.log('\nPASS: cache stays bounded across distinct keys, dead wire fields absent, gc endpoints gone.');
}

main().catch((err) => {
  console.error(`ERROR: ${err.message}`);
  process.exit(1);
});
