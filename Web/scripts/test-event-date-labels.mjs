import assert from 'node:assert/strict';
import test from 'node:test';
import { mountDownloadLabels, turn } from './component-hooks.mjs';

/**
 * The event labels on download rows follow each event's start and end. The provider that ships is
 * compiled out of its file and run against a small hook runtime and a fake socket, so a socket
 * event reaches the same handler the page registers, and a label answer can be held and released
 * in any order against it.
 */

const label = (id) => ({ id, name: `Event ${id}`, colorIndex: id });
const answer = (downloadId, eventId) => ({ [downloadId]: { events: [label(eventId)] } });

function mountLabels() {
  const handlers = new Map();
  const signalR = {
    on: (name, handler) => handlers.set(name, handler),
    off: (name) => handlers.delete(name),
    isConnected: true
  };
  const { reads: requests, shown: value, unmount } = mountDownloadLabels(signalR);
  value();
  return {
    requests,
    handlers,
    value,
    /** Event ids labeled on a download, read from a fresh render. */
    eventsOn: (downloadId) =>
      value()
        .getAssociations(downloadId)
        .events.map((event) => event.id),
    unmount
  };
}

for (const [eventName, sent] of [
  ['EventUpdated', { ...label(7), startTimeUtc: '2030-01-11T10:00:00Z' }],
  ['EventCreated', label(8)]
]) {
  test(`${eventName} asks for every label again`, async () => {
    const labels = mountLabels();
    labels.value().fetchAssociations([1]);
    labels.requests[0].resolve(answer(1, 7));
    await turn();
    const before = labels.value().refreshVersion;

    assert.ok(labels.handlers.has(eventName), `${eventName} has no handler`);
    labels.handlers.get(eventName)(sent);
    assert.equal(labels.value().refreshVersion, before + 1, 'the views are not told to refetch');

    labels.value().fetchAssociations([1]);
    assert.equal(labels.requests.length, 2, 'a fetched download keeps its old labels');
    assert.deepEqual(
      [...labels.handlers.keys()].sort(),
      [
        'DatabaseResetProgress',
        'DownloadsRefresh',
        'EventCreated',
        'EventDeleted',
        'EventUpdated',
        'EventsCleared'
      ],
      'the labels listen to something besides event changes and refreshes'
    );
    labels.unmount();
  });
}

test('an answer from before an event edit is dropped', async () => {
  const labels = mountLabels();
  labels.value().fetchAssociations([1]);
  labels.handlers.get('EventUpdated')(label(7));
  labels.value().fetchAssociations([1]);
  assert.equal(labels.requests.length, 2);

  labels.requests[1].resolve(answer(1, 7));
  await turn();
  labels.requests[0].resolve(answer(1, 5));
  await turn();

  assert.deepEqual(labels.eventsOn(1), [7]);
  labels.value().fetchAssociations([1]);
  assert.equal(labels.requests.length, 2, 'the newer answer did not mark the download fetched');
  labels.unmount();
});

test('an answer that lands between the edit and the refetch', async () => {
  const labels = mountLabels();
  labels.value().fetchAssociations([1]);
  labels.handlers.get('EventUpdated')(label(7));
  labels.requests[0].resolve(answer(1, 5));
  await turn();

  assert.deepEqual(labels.eventsOn(1), [], 'the stale answer was merged');
  labels.value().fetchAssociations([1]);
  assert.equal(labels.requests.length, 2, 'the stale answer marked the download fetched');
  labels.unmount();
});

test('a deleted event does not come back from a late answer', async () => {
  const labels = mountLabels();
  labels.value().fetchAssociations([1]);
  labels.handlers.get('EventDeleted')(5);
  labels.requests[0].resolve(answer(1, 5));
  await turn();

  assert.deepEqual(labels.eventsOn(1), []);
  labels.unmount();
});

test('a clear-all drops the late answer and does not refetch', async () => {
  const labels = mountLabels();
  labels.value().fetchAssociations([1]);
  labels.requests[0].resolve(answer(1, 5));
  await turn();
  assert.deepEqual(labels.eventsOn(1), [5]);
  const versionBefore = labels.value().refreshVersion;
  const requestsBefore = labels.requests.length;

  labels.value().fetchAssociations([2]);
  const held = labels.requests.at(-1);
  labels.handlers.get('EventsCleared')();
  labels.value().fetchAssociations([1]);
  if (labels.requests.length > requestsBefore + 1) {
    labels.requests.at(-1).resolve(answer(1, 5));
    await turn();
  }
  held.resolve(answer(2, 5));
  await turn();

  assert.deepEqual(labels.eventsOn(1), []);
  assert.deepEqual(labels.eventsOn(2), []);
  assert.equal(labels.value().refreshVersion, versionBefore, 'the clear started a refetch');
  assert.equal(labels.requests.length, requestsBefore + 1, 'the clear asked for labels again');
  labels.unmount();
});
