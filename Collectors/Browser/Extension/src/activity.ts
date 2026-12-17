import type { Scope } from "./outbox.js";

// What each channel delivered since this browser started, for the popup and the status page.
// Session storage survives worker suspension and clears when Chrome restarts.
export type Channel = {
  confirmed: number;
  rejected: number;
  lastConfirmedAt?: number;
  lastRejectedAt?: number;
  failure?: { at: number; message: string };
  // History only: the last range read from Chrome.
  range?: { direction: string; visits: number };
  // Confirmed deliveries per minute, keyed by minute since the epoch, for the last hour.
  minutes: Record<string, number>;
};
export type Activity = { startedAt: number; channels: Partial<Record<Scope, Channel>> };

const key = "activity";
const hour = 60;

export function activityLog(now = () => Date.now()) {
  let state: Promise<Activity> | undefined;
  let saving: Promise<void> | undefined;
  let dirty = false;
  const load = () => state ??= chrome.storage.session.get<{ activity?: Activity }>(key)
    .then(saved => saved.activity ?? { startedAt: now(), channels: {} });
  function save() {
    // Tab events can arrive many times a second. Changes made during a write go out in the next one.
    dirty = true;
    saving ??= (async () => {
      while (dirty) {
        dirty = false;
        await chrome.storage.session.set({ [key]: await load() });
      }
    })().catch(() => {}).finally(() => { saving = undefined; });
  }
  function prune(channel: Channel, minute: number) {
    for (const at of Object.keys(channel.minutes)) if (Number(at) <= minute - hour) delete channel.minutes[at];
  }
  async function record(scope: Scope, kind: string, rejected: boolean, data?: unknown) {
    const activity = await load();
    const channel = activity.channels[scope] ??= { confirmed: 0, rejected: 0, minutes: {} };
    const at = now();
    if (rejected) {
      channel.rejected++;
      channel.lastRejectedAt = at;
    } else if (kind === "read_failed") {
      // A failure report is delivered like any record but is not captured data.
      channel.failure = { at, message: typeof data === "string" ? data.slice(0, 300) : "读取失败" };
    } else {
      channel.confirmed++;
      channel.lastConfirmedAt = at;
      const minute = Math.floor(at / 60_000);
      channel.minutes[minute] = (channel.minutes[minute] ?? 0) + 1;
      prune(channel, minute);
      if (kind === "snapshot" || kind === "range") delete channel.failure;
      if (scope === "history" && kind === "range") {
        const range = data as { direction?: string; pages?: { visits?: unknown[] }[] };
        channel.range = { direction: range?.direction ?? "forward",
          visits: (range?.pages ?? []).reduce((sum, page) => sum + (page.visits?.length ?? 0), 0) };
      }
    }
    save();
  }
  async function read() {
    const activity = structuredClone(await load());
    const minute = Math.floor(now() / 60_000);
    for (const channel of Object.values(activity.channels)) prune(channel, minute);
    return activity;
  }
  return { record, read };
}
