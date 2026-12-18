export type Scope = "tabs" | "downloads" | "bookmarks" | "history" | "x" | "bilibili";
type Delivery = { scope: Scope; kind: string; data: unknown; observedAtUtcMs: number; browserSession: string };
export type Playback = {
  phase: "start" | "progress" | "end"; play_id: string; segment: number; account: string; ended_at: number;
  [key: string]: unknown;
};
type SegmentKey = [browserSession: string, tabId: number, documentId: string, playId: string, segment: number];
const active = "activePlayback";

export function openOutbox() {
  return new Promise<IDBDatabase>((resolve, reject) => {
    const open = indexedDB.open("orisumi-outbox", 2);
    open.onupgradeneeded = event => {
      if (event.oldVersion < 1) {
        open.result.createObjectStore("outbox", { keyPath: "sequence", autoIncrement: true });
        open.result.createObjectStore("identity").add(crypto.randomUUID(), "queueId");
      }
      if (event.oldVersion < 2) open.result.createObjectStore(active);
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
    // Both normal and interrupted endings consume an existing checkpoint. No
    // checkpoint means another ending already committed or playback never began.
    async function finishPlayback(browserSession: string, tabId: number, documentId?: string, end?: Playback) {
      await transact([active, "outbox"], "readwrite", store => {
        const request = store.openCursor(end ? [browserSession, tabId, documentId!, end.play_id, end.segment] : undefined);
        request.onsuccess = () => {
          const cursor = request.result;
          if (!cursor) return;
          const [session, tab, doc] = cursor.key as SegmentKey;
          if (session === browserSession && tab === tabId && (documentId === undefined || doc === documentId)) {
            const saved: Playback = cursor.value;
            const { phase, segment, ...data } = { ...saved, ...end };
            store.transaction.objectStore("outbox").add({
              scope: "bilibili", kind: "playback", data: { ...data, end: end?.end ?? "lost", tab_id: tabId },
              browserSession, observedAtUtcMs: data.ended_at,
            } satisfies Delivery);
            cursor.delete();
          }
          cursor.continue();
        };
        return request;
      });
    }

    async function playback(browserSession: string, tabId: number, documentId: string, data: Playback) {
      if (data.phase === "end") return finishPlayback(browserSession, tabId, documentId, data);
      const key: SegmentKey = [browserSession, tabId, documentId, data.play_id, data.segment];
      await transact(active, "readwrite", store => {
        const request = store.get(key);
        request.onsuccess = () => {
          const saved: Playback | undefined = request.result;
          if (data.phase === "start" && !saved) store.add(data, key);
          if (data.phase === "progress" && saved && data.ended_at >= saved.ended_at)
            store.put({ ...saved, ...data }, key);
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
