/// <reference lib="dom" />

// Each installation has a separate isolated world. Ignore duplicate injections.
(() => {
  const installed = Symbol.for("orisumi.x.bridge.v5");
  if (Reflect.has(window, installed)) return;
  Reflect.set(window, installed, true);

  const { Invalid, check, optional, array, object, bounded, token, string, bool, number, shape } = bridgeChecks();
  const id = check(v => typeof v === "string" && /^[1-9]\d{0,19}$/.test(v));
  const link = (scheme: RegExp) => check(v => {
    if (typeof v !== "string" || !scheme.test(v)) return false;
    try { return !!new URL(v).hostname; }
    catch { return false; }
  });
  const url = link(/^https:\/\//);
  // Attachments that only outgrow their limit are dropped and reported. The rest of the message still counts.
  let oversized: InstanceType<typeof Invalid>[] = [];
  const fitting = (read: Check): Check => optional((v, field) => {
    try { return read(v, field); }
    catch (error) {
      if (!(error instanceof Invalid) || error.bytes === undefined) throw error;
      oversized.push(error);
    }
  });
  const handle = optional(check(v => typeof v === "string" && /^\w{1,15}$/.test(v)));
  const count = optional(number);
  const user = object({ id, handle, name: optional(string), avatarUrl: optional(url),
    bio: fitting(bounded(string, false)),
    followers: count, following: count, posts: count, likes: count, media: count, listed: count,
    followsViewer: optional(bool), viewerFollows: optional(bool) });
  const content = object({
    author: optional(user), createdAt: optional(number), text: bounded(string, false), textComplete: bool,
    lang: optional(string), conversationId: optional(id), inReplyToId: optional(id),
    inReplyToUserId: optional(id), quotedId: optional(id),
    retweetOfId: optional(id), articleTitle: optional(string), client: optional(string), editIds: optional(bounded(array(id))),
    articleText: fitting(bounded(string, false)), mentions: fitting(bounded(array(object({ id, handle, hidden: optional(bool) })))),
    metrics: optional(object({ likes: count, reposts: count, replies: count, quotes: count, bookmarks: count, views: count })),
    urls: fitting(bounded(array(link(/^https?:\/\//)))),
    media: fitting(bounded(array(object({ type: optional(string), url, alt: optional(string), key: optional(string), durationMs: count,
      variants: optional(array(object({ url, contentType: optional(string), bitrate: count }))) })))),
    card: fitting(bounded(object({ title: optional(string), description: optional(string), url: optional(url) }))),
  });
  const base = { account: id, viewer: user, viewerHandle: handle, startedAt: number, partial: optional(bool) };
  const post = object({
    id, liked: optional(bool), bookmarked: optional(bool), reposted: optional(bool),
    inFolder: optional(bool), inbox: optional(check(v => v === "reply" || v === "quote" || v === "mention")),
    content: optional(content), articleText: fitting(bounded(string, false)),
  });
  // Identify the affected post before diagnostic messages are deduplicated by field.
  const pagePost: Check = (value, field) => {
    const before = oversized.length;
    const result = post(value, field) as Record<string, unknown>;
    if (oversized.length > before && oversized.slice(before).some(error => error.field === "articleText"))
      result.articleTooLarge = true;
    return result;
  };
  const schema = bounded(object({ operation: token, variants: array(object({
    path: check(v => v === "operation" || v === "__typename"), value: token, shape,
  })) }));
  const code = check(v => Number.isInteger(v) && v >= -2147483648 && v <= 2147483647);
  const diagnostic = object({ evidence: token, operation: token, field: optional(token), bytes: optional(number),
    reason: optional(token), codes: optional(bounded(array(code))), shape: optional(shape) });
  const issues = bounded(array(diagnostic));
  const people = object({ ...base, users: array(user), postId: optional(id), firstPage: bool, end: optional(bool),
    list: check(v => ["likers", "retweeters", "followers", "verified_followers", "following"].includes(v)) });
  const schemas = new Map<string, Check>([
    ["page", object({ ...base, users: optional(array(user)), detailId: optional(id), quoteId: optional(id),
      firstPage: optional(bool), end: optional(bool), posts: array(pagePost) })],
    ["folders", object({ ...base, folders: array(object({ id, name: string })) })],
    ["list_read", object({ ...base, firstPage: bool, end: optional(bool), posts: array(pagePost), postIds: bounded(array(id)), folderId: optional(id),
      list: check(v => ["bookmarks", "likes", "posts", "reposts", "folder"].includes(v)) })],
    ["people", (v, field) => {
      const read = people(v, field) as { list: string; postId?: string };
      if ((read.list === "likers" || read.list === "retweeters") !== (read.postId !== undefined)) throw new Invalid("postId");
      return read;
    }],
    ["action", object({ ...base, action: token, postId: optional(id), folderId: optional(id), name: optional(string),
      user: optional(user), posts: optional(array(object({ id, content }))) })],
    ["schema", object({})],
    ["diagnostic", bounded(diagnostic)],
  ]);
  document.addEventListener("orisumi:x:v5", event => {
    if (!chrome.runtime?.id) return;
    const { kind, data, observedAt } = (event as CustomEvent).detail ?? {};
    const read = schemas.get(kind);
    if (!read || !Number.isSafeInteger(observedAt) || observedAt <= 0) return;
    function send(kind: string, data: unknown) {
      void chrome.runtime.sendMessage({ type: "x", kind, data, observedAt }).catch(() => {});
    }
    oversized = [];
    try {
      const payload = read(data, "data") as Record<string, unknown>;
      // Size and validate each optional attachment independently of the facts.
      for (const [key, project] of [["schema", schema], ["issues", issues]] as const) {
        try {
          if (data[key] !== undefined) payload[key] = project(data[key], key);
        } catch { /* Drop only this attachment. */ }
      }
      if (kind !== "schema" || payload.schema) send(kind, payload);
      for (const { field, bytes } of new Map(oversized.map(e => [e.field, e])).values())
        send("diagnostic", { evidence: "delivery_rejected", operation: kind, field, bytes });
    }
    catch (error) {
      if (error instanceof Invalid)
        send("diagnostic", { evidence: "delivery_rejected", operation: kind, field: error.field, bytes: error.bytes });
    }
  });
})();
