/// <reference lib="dom" />
(() => {
  const installed = Symbol.for(BiliProtocol.Channel + ":bridge");
  if (Reflect.has(window, installed)) return;
  Reflect.set(window, installed, true);

  const { Invalid, check, optional, array, object, bounded, token, string, bool, number, shape } = bridgeChecks();
  const oneOf = (...names: string[]) => check(v => names.includes(v));
  const id = check(v => typeof v === "string" && /^[1-9]\d{0,19}$/.test(v));
  const parent = optional(check(v => typeof v === "string" && /^(?:[1-9]\d{0,19})?$/.test(v)));
  const media_key = check(v => typeof v === "string" && /^(?:av|cv|ep|pgc|fav[1-9]\d*):[1-9]\d{0,19}$/.test(v));
  const target = check(v => typeof v === "string" && /^(?:pgc|mid):[1-9]\d{0,19}$/.test(v));
  const content = optional(bounded(string, false));
  const count = optional(number);
  const ref = optional(id);
  const flag = optional(bool);
  const key = optional(media_key);
  const schema = bounded(object({ variants: array(object({ path: oneOf("endpoint", "data", "item"), value: token, shape })) }));
  const diagnostic = object({ operation: token, field: optional(token),
    evidence: oneOf("schema_broken", "account_mismatch", "account_unresolved", "action_failed", "hook_silent", "http_error", "risk_blocked"),
    reason: optional(oneOf("hook", "invalid_json", "schema_mismatch", "player_not_found")),
    codes: optional(array(check(v => Number.isInteger(v) && v >= -2147483648 && v <= 2147483647))) });
  const common = {
    account: id, users: optional(array(object({ mid: id, name: content }))),
    media: optional(array(object({ media_key, bvid: optional(check(v => typeof v === "string" && /^BV[a-z0-9]+$/i.test(v))),
      season_id: ref, title: content, description: content, author_id: ref, category: content,
      tags: optional(bounded(array(string))), duration_ms: count, published_at: count, part_count: count }))),
    parts: optional(array(object({ media_key, cid: id, page: count, title: content, duration_ms: count }))),
  };
  const observation = object({ ...common, operation: token, startedAt: number,
    list: optional(oneOf("history", "folders", "folder", "likes", "coins", "seasons", "followings", "reply", "at")),
    keys: optional(bounded(array(check(v => typeof v === "string" && /^(?:[\w.-]{1,80}:)?[1-9]\d{0,19}$/.test(v))))),
    firstPage: flag, historyEnd: flag, invisible: flag, folderId: ref,
    history: optional(array(object({ oid: id, business: token, media_key: key, cid: ref, page: count, viewed_at: number,
      progress_ms: count, finished: flag, device_type: count }))),
    engagements: optional(array(object({ media_key, liked: flag, coins: count, coined_at: count, favorited: flag, attention: flag, coin_delta: count }))),
    folders: optional(array(object({ folder_id: id, name: bounded(string, false), private: flag, media_count: count, default: flag }))),
    items: optional(array(object({ folder_id: id, media_key, present: bool, favorited_at: count }))),
    follows: optional(array(object({ target, following: bool, followed_at: count }))),
    comments: optional(array(object({ rpid: id, oid: id, oid_type: number, media_key: key, root_id: parent, parent_id: parent,
      author_id: id, text: bounded(string, false), created_at: count }))),
    messages: optional(array(object({ kind: oneOf("reply", "at"), message_id: id, sender_id: ref, happened_at: count,
      oid: ref, oid_type: count, media_key: key, source_id: ref, target_id: ref, root_id: parent,
      source_text: content, target_text: content, title: content }))),
    actions: optional(array(object({ action: oneOf("like", "unlike", "coin", "triple", "favorite", "unfavorite",
      "follow", "unfollow", "follow_season", "unfollow_season", "comment", "reply", "comment_delete"),
      media_key: key, target: optional(target), folder_id: ref, comment_id: ref, coins: count }))),
  });
  const bvid = optional(check(v => typeof v === "string" && /^BV[a-zA-Z0-9]{10}$/.test(v)));
  const candidate = optional(object({ aid: ref, bvid, ep: ref, cid: ref, page: count }));
  const candidates = object({ route: candidate, click: candidate, player: candidate, heartbeat: candidate,
    initial: candidate, detail: candidate, stream: candidate, prefetch: candidate, duration_ms: count, expected_ms: count });
  const identity = { ...common, media_key: key, bvid, cid: ref, page: count,
    play_id: check(v => typeof v === "string" && /^[a-f\d]{8}(?:-[a-f\d]{4}){3}-[a-f\d]{12}$/i.test(v)), ended_at: number,
    identity_issue: optional(oneOf("bv_unmapped", "missing_video", "missing_part", "previous_source",
      "video_conflict", "part_conflict", "duration_mismatch")),
    candidates: optional(candidates) };
  const update = object({ ...identity, phase: oneOf("identity", "release") });
  const segment = object({ ...identity, phase: oneOf("start", "progress", "end"), segment: number,
    started_at: number, from_ms: number, to_ms: number,
    rate: check(v => Number.isFinite(v) && v > 0), muted: bool, visible: bool,
    end: optional(oneOf("pause", "seek", "rate", "muted", "visibility", "source", "ended", "leave")) });
  const playback: Check = (row: any, field) =>
    (row?.phase === "identity" || row?.phase === "release" ? update : segment)(row, field);
  const schemas = new Map<string, Check>([["observation", observation], ["playback", playback], ["logout", object({})],
    ["schema", object({})], ["diagnostic", bounded(diagnostic)]]);
  document.addEventListener(BiliProtocol.Channel, event => {
    if (!chrome.runtime?.id) return;
    const { kind, data, observedAt } = (event as CustomEvent).detail ?? {};
    const read = schemas.get(kind);
    if (!read || !Number.isSafeInteger(observedAt) || observedAt < 0) return;
    const send = (kind: string, data: unknown) => {
      void chrome.runtime.sendMessage({ type: "bilibili", version: BiliProtocol.Version, kind, data, observedAt }).catch(() => {});
    };
    try {
      const payload = read(data, "data") as Record<string, unknown>;
      if (data.schema !== undefined) {
        try { payload.schema = schema(data.schema, "schema"); } catch { /* Preserve valid facts. */ }
      }
      if (kind === "schema" && !payload.schema) return;
      const bytes = new TextEncoder().encode(JSON.stringify(payload)).length;
      if (bytes > 4 * 1024 * 1024) throw new Invalid("data", bytes);
      send(kind, payload);
    } catch (error) {
      if (error instanceof Invalid && kind !== "diagnostic" && kind !== "schema")
        send("diagnostic", { evidence: "delivery_rejected", operation: kind, field: error.field, bytes: error.bytes });
    }
  });
  // After an extension update this bridge joins a page that may already be playing.
  document.dispatchEvent(new Event(BiliProtocol.Channel + ":attached"));
})();
