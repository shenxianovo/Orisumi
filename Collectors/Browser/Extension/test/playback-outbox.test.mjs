import assert from "node:assert/strict";
import test from "node:test";
import { IDBFactory, IDBObjectStore } from "fake-indexeddb";
import { openOutbox } from "../bin/test-extension/outbox.js";

const start = {
  phase: "start", play_id: crypto.randomUUID(), segment: 1, account: "3", media_key: "av:1",
  started_at: 1000, from_ms: 2000, ended_at: 1000, to_ms: 2000, muted: false, visible: true, rate: 1.5,
};
const progress = { ...start, phase: "progress", ended_at: 16000, to_ms: 24500 };
const end = { ...progress, phase: "end", ended_at: 17000, to_ms: 26000, end: "seek" };

async function fresh() {
  globalThis.indexedDB = new IDBFactory();
  return openOutbox();
}

test("Playback is finalized in one transaction, survives a lost acknowledgement and ignores late updates", async () => {
  const box = await fresh();
  const key = ["session", 1, "document"];
  const media = [{ media_key: "av:1", title: "A" }];
  await box.playback(...key, { ...start, media });
  await box.playback(...key, progress);
  assert.equal(await box.count(), 0);
  const sameSession = await openOutbox();
  assert.deepEqual(await sameSession.active(), [{ browserSession: "session", tabId: 1, documentId: "document" }]);
  await sameSession.playback(...key, end);
  const row = await sameSession.first();
  const { phase, segment, ...data } = end;
  assert.deepEqual(row, { sequence: 1, scope: "bilibili", kind: "playback", browserSession: "session",
    observedAtUtcMs: 17000, data: { ...data, tab_id: 1, media } });

  const afterCommit = await openOutbox();
  await afterCommit.playback(...key, end);
  await afterCommit.playback(...key, progress);
  await afterCommit.finishPlayback("session", 1);
  assert.deepEqual(await afterCommit.active(), []);
  assert.equal(await afterCommit.count(), 1);
  assert.deepEqual(await afterCommit.first(), row);
  await afterCommit.remove(row.sequence);
  assert.equal(await afterCommit.count(), 0);
});

test("A crash before transaction commit leaves the original last successful checkpoint for recovery", async t => {
  const box = await fresh();
  const key = ["old", 8, "document"];
  await box.playback(...key, start);
  await box.playback(...key, progress);
  const original = IDBObjectStore.prototype.add;
  const fault = t.mock.method(IDBObjectStore.prototype, "add", function (...args) {
    const request = original.apply(this, args);
    if (this.name === "outbox") request.addEventListener("success", () => this.transaction.abort());
    return request;
  });
  await assert.rejects(box.playback(...key, end));
  fault.mock.restore();
  const afterCrash = await openOutbox();
  assert.equal(await afterCrash.count(), 0);
  assert.equal((await afterCrash.active()).length, 1);
  await afterCrash.finishPlayback("old", 8);
  const row = await afterCrash.first();
  assert.equal(row.browserSession, "old");
  assert.equal(row.observedAtUtcMs, 16000);
  assert.equal(row.data.ended_at, 16000);
  assert.equal(row.data.to_ms, 24500);
  assert.equal(row.data.end, "lost");
  assert.deepEqual(await afterCrash.active(), []);
});

test("A late document end, simultaneous tabs, reused tab IDs and racing stops are independent", async () => {
  const box = await fresh();
  const keys = [["session", 1, "old"], ["session", 1, "new"], ["session", 2, "other"], ["earlier", 1, "old"]];
  for (const key of keys) await box.playback(...key, start);
  await box.finishPlayback(...keys[0]);
  await box.playback(...keys[0], end);
  assert.equal((await box.active()).length, 3);
  assert.equal(await box.count(), 1);
  await Promise.all([box.playback(...keys[1], end), box.finishPlayback("session", 1)]);
  assert.equal(await box.count(), 2);
  assert.equal((await box.active()).length, 2);
  await box.finishPlayback("session", 2);
  assert.deepEqual(await box.active(), [{ browserSession: "earlier", tabId: 1, documentId: "old" }]);
  await box.finishPlayback("earlier", 1);
  assert.equal(await box.count(), 4);
  assert.deepEqual(await box.active(), []);
});

test("Outbox upgrade preserves pending sequence, identity and auto-increment state", async () => {
  globalThis.indexedDB = new IDBFactory();
  const previous = await new Promise((resolve, reject) => {
    const request = indexedDB.open("orisumi-outbox", 1);
    request.onupgradeneeded = () => {
      request.result.createObjectStore("identity").add("queue", "queueId");
      request.result.createObjectStore("outbox", { keyPath: "sequence", autoIncrement: true }).add({ scope: "x" });
    };
    request.onsuccess = () => resolve(request.result);
    request.onerror = () => reject(request.error);
  });
  previous.close();
  const box = await openOutbox();
  assert.equal(await box.queueId(), "queue");
  assert.deepEqual(await box.first(), { scope: "x", sequence: 1 });
  await box.playback("session", 1, "doc", start);
  await box.finishPlayback("session", 1);
  await box.remove(1);
  assert.equal((await box.first()).sequence, 2);
});

test("Segments of the same open video remain distinct even if a checkpoint arrives out of order", async () => {
  const box = await fresh();
  const key = ["session", 3, "document"];
  await box.playback(...key, start);
  await box.playback(...key, progress);
  await box.playback(...key, { ...start, phase: "progress" });
  await box.playback(...key, { ...start, segment: 2, started_at: 17000, ended_at: 17000, from_ms: 300000, to_ms: 300000 });
  assert.equal((await box.active()).length, 1);
  await box.finishPlayback(...key);
  const first = await box.first();
  assert.equal(first.data.to_ms, progress.to_ms);
  await box.remove(first.sequence);
  assert.equal((await box.first()).data.from_ms, 300000);
  assert.deepEqual(await box.active(), []);
});
