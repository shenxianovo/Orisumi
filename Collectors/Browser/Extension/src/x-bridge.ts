/// <reference lib="dom" />

// Each installation has a separate isolated world. Ignore duplicate injections.
(() => {
  const installed = Symbol.for("orisumi.x.bridge");
  if (Reflect.has(window, installed)) return;
  Reflect.set(window, installed, true);

  // Page events are untrusted. Copy only declared fields, checking byte limits
  // on the projected values. The worker alone supplies sync IDs and sync events.
  type Check = (value: unknown, field: string) => unknown;
  type Shape = Record<string, Check>;
  class Invalid {
    constructor(readonly field: string, readonly bytes?: number) {}
  }
  const check = (valid: (v: any) => boolean): Check => (v, field) => {
    if (!valid(v)) throw new Invalid(field);
    return v;
  };
  const optional = (read: Check): Check => (v, field) => v === undefined ? undefined : read(v, field);
  const array = (read: Check): Check => (v, field) => {
    if (!Array.isArray(v)) throw new Invalid(field);
    return v.map(item => read(item, field));
  };
  const object = (fields: Shape): Check => (v, field) => {
    if (!v || typeof v !== "object" || Array.isArray(v)) throw new Invalid(field);
    const projected: Record<string, unknown> = {};
    for (const [key, read] of Object.entries(fields)) {
      const value = read(Reflect.get(v, key), key);
      if (value !== undefined) projected[key] = value;
    }
    return projected;
  };
  const bounded = (read: Check, json = true): Check => (v, field) => {
    const result = read(v, field);
    const bytes = new TextEncoder().encode(json ? JSON.stringify(result) : result as string).length;
    if (bytes > (json ? 64 : 100) * 1024) throw new Invalid(field, bytes);
    return result;
  };
  const id = check(v => typeof v === "string" && /^[1-9]\d{0,19}$/.test(v));
  const token = check(v => typeof v === "string" && /^\w{1,80}$/.test(v));
  const string = check(v => typeof v === "string");
  const bool = check(v => typeof v === "boolean");
  const number = check(v => Number.isSafeInteger(v) && v >= 0);
  const url = check(v => {
    if (typeof v !== "string" || !v.startsWith("https://")) return false;
    try { return !!new URL(v).hostname; }
    catch { return false; }
  });
  const user = object({ id, handle: optional(check(v => typeof v === "string" && /^\w{1,15}$/.test(v))), name: optional(string) });
  const content = object({
    author: optional(user), createdAt: optional(number), text: bounded(string, false), textComplete: bool,
    lang: optional(string), conversationId: optional(id), inReplyToId: optional(id), quotedId: optional(id),
    retweetOfId: optional(id), articleTitle: optional(string), editIds: optional(bounded(array(id))),
    urls: optional(bounded(array(url))),
    media: optional(bounded(array(object({ type: optional(string), url, alt: optional(string) })))),
    card: optional(bounded(object({ title: optional(string), description: optional(string), url: optional(url) }))),
  });
  const base = { account: id, viewer: user, startedAt: number };
  const schemas = new Map<string, Check>([
    ["page", object({ ...base, users: optional(array(user)), posts: array(object({
      id, liked: optional(bool), bookmarked: optional(bool), reposted: optional(bool),
      inFolder: optional(bool), content: optional(content),
    })) })],
    ["folders", object({ ...base, folders: array(object({ id, name: string })) })],
    ["list_read", object({ ...base, firstPage: bool, postIds: bounded(array(id)), folderId: optional(id),
      list: check(v => ["bookmarks", "likes", "posts", "folder"].includes(v)) })],
    ["action", object({ ...base, action: token, postId: optional(id), folderId: optional(id), name: optional(string),
      user: optional(user), posts: optional(array(object({ id, content }))) })],
    ["diagnostic", object({ evidence: token, operation: token, field: optional(token), bytes: optional(number) })],
  ]);
  function send(kind: string, data: unknown) {
    void chrome.runtime.sendMessage({ type: "x", kind, data }).catch(() => {});
  }
  document.addEventListener("orisumi:x", event => {
    if (!chrome.runtime?.id) return;
    const { kind, data } = (event as CustomEvent).detail ?? {};
    const read = schemas.get(kind);
    if (!read) return;
    try { send(kind, read(data, "data")); }
    catch (error) {
      if (error instanceof Invalid)
        send("diagnostic", { evidence: "delivery_rejected", operation: kind, field: error.field, bytes: error.bytes });
    }
  });
})();
