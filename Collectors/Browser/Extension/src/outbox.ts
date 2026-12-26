export type Scope = "tabs" | "downloads" | "bookmarks" | "history" | "x" | "bilibili";
type Delivery = { scope: Scope; kind: string; data: unknown; observedAtUtcMs: number; browserSession: string };
type PlaybackData = { play_id: string; account: string; ended_at: number; [key: string]: unknown };
type Checkpoint = PlaybackData & { phase: "start" | "progress" | "end"; segment: number };
export type Playback = Checkpoint | (PlaybackData & { phase: "identity" }) | (PlaybackData & { phase: "release" });
type SegmentKey = [browserSession: string, tabId: number, documentId: string, playId: string, segment: number];
const active = "activePlayback";

export function openOutbox() {
  return new Promise<IDBDatabase>((resolve, reject) => {
    const open = indexedDB.open("orisumi-outbox", 2);
    open.onupgradeneeded = () => {
      const db = open.result;
      if (!db.objectStoreNames.contains("outbox")) db.createObjectStore("outbox", { keyPath: "sequence", autoIncrement: true });
      if (!db.objectStoreNames.contains("identity")) db.createObjectStore("identity").add(crypto.randomUUID(), "queueId");
      if (!db.objectStoreNames.contains(active)) db.createObjectStore(active);
    };
    open.onsuccess = () => resolve(open.result);
    open.onerror = () => reject(open.error);
  }).then(db => {
    function transact<T>(store: string | string[], mode: IDBTransactionMode, action: (store: IDBObjectStore) => IDBRequest<T>,
                         durability: IDBTransactionDurability = "strict") {
      return new Promise<T>((resolve, reject) => {
        const transaction = db.transaction(store, mode, { durability });
        const request = action(transaction.objectStore(typeof store === "string" ? store : store[0]));
        transaction.oncomplete = () => resolve(request.result);
        transaction.onabort = () => reject(transaction.error ?? new Error("Outbox transaction aborted"));
      });
    }
    function merge(saved: Checkpoint, next: Playback): Checkpoint {
      // Each checkpoint carries the current diagnosis, even when a preceding
      // identity update was lost. Never carry stale candidates forward.
      const { identity_issue, candidates, ...checkpoint } = saved;
      if (next.phase === "release") return saved;
      if (next.phase === "identity") {
        const { phase, ended_at, ...identity } = next;
        return { ...checkpoint, ...identity };
      }
      return { ...checkpoint, ...next };
    }
    // An incomplete end stays durable alongside live checkpoints. A later
    // identity covers the entire play, including pauses before the reply.
    async function finishPlayback(browserSession: string, tabId: number, documentId?: string, message?: Playback) {
      await transact([active, "outbox"], "readwrite", store => {
        const end = message?.phase === "end" ? message : undefined;
        const request = store.openCursor(end ? [browserSession, tabId, documentId!, end.play_id, end.segment] : undefined);
        request.onsuccess = () => {
          const cursor = request.result;
          if (!cursor) return;
          const [session, tab, doc, play] = cursor.key as SegmentKey;
          const saved: Checkpoint = cursor.value;
          if (session === browserSession && tab === tabId && (documentId === undefined || doc === documentId) &&
              (!message || play === message.play_id && saved.account === message.account)) {
            if (end && saved.phase === "end") return;
            const row = message ? merge(saved, message) : saved;
            if (message && message.phase !== "release" && (row.phase !== "end" || row.identity_issue)) {
              cursor.update(row);
            } else {
              const { phase, segment, ...data } = row;
              store.transaction.objectStore("outbox").add({
                scope: "bilibili", kind: "playback", data: { ...data, end: phase === "end" ? data.end : "lost", tab_id: tabId },
                browserSession, observedAtUtcMs: data.ended_at,
              } satisfies Delivery);
              cursor.delete();
            }
          }
          cursor.continue();
        };
        return request;
      });
    }

    async function playback(browserSession: string, tabId: number, documentId: string, data: Playback) {
      if (data.phase !== "start" && data.phase !== "progress") return finishPlayback(browserSession, tabId, documentId, data);
      const key: SegmentKey = [browserSession, tabId, documentId, data.play_id, data.segment];
      await transact(active, "readwrite", store => {
        const request = store.get(key);
        request.onsuccess = () => {
          const saved: Checkpoint | undefined = request.result;
          if (data.phase === "start" && !saved) store.add(data, key);
          if (data.phase === "progress" && saved && saved.phase !== "end" && saved.account === data.account && data.ended_at >= saved.ended_at)
            store.put(merge(saved, data), key);
        };
        return request;
      });
    }

    async function documents() {
      const keys = await transact(active, "readonly", store => store.getAllKeys()) as SegmentKey[];
      // Composite keys are ordered by session, tab and document before the segment.
      return keys.filter(([s, t, d], i) => !i || s !== keys[i - 1][0] || t !== keys[i - 1][1] || d !== keys[i - 1][2])
        .map(([browserSession, tabId, documentId]) => ({ browserSession, tabId, documentId }));
    }

    return {
      playback, active: documents, finishPlayback,
      queueId: () => transact<string>("identity", "readonly", store => store.get("queueId")),
      first: async () => (await transact<IDBCursorWithValue | null>("outbox", "readonly", store => store.openCursor()))
        ?.value as (Delivery & { sequence: number }) | undefined,
      add: (delivery: Delivery) => transact("outbox", "readwrite", store => store.add(delivery)),
      count: () => transact<number>("outbox", "readonly", store => store.count()),
      remove: (sequence: number) => transact("outbox", "readwrite", store => store.delete(sequence), "relaxed"),
    };
  });
}
