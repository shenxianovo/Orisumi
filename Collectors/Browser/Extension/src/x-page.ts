/// <reference lib="dom" />

// Injected from the shared declaration at extension build time.
declare const xOperations: string[];
declare const xActions: [string, [string, string]][];

// One MAIN-world observer per document. Each installation has its own isolated bridge.
(() => {
  const installed = Symbol.for("orisumi.x.observer");
  if (Reflect.has(window, installed)) return;
  Reflect.set(window, installed, true);

  const operations = new Set(xOperations);
  const prefixes = xOperations.filter(name => name.endsWith("*")).map(name => name.slice(0, -1));
  const replies = (operation: string) => operation === "UserTweetsAndReplies" || operation.startsWith("UserReplies");
  const actions = new Map<string, string[]>(xActions);
  actions.set("friendships_create", ["follow"]);
  actions.set("friendships_destroy", ["unfollow"]);

  // GraphQL result types vary by operation. Only these projected fields leave this world.
  type Raw = Record<string, any>;
  type User = { id: string; handle?: string; name?: string };
  type Content = { author?: User; text?: string; textComplete?: boolean; quotedId?: string;
    inReplyToId?: string; retweetOfId?: string; [key: string]: unknown };
  type Post = { id: string; liked?: boolean; bookmarked?: boolean; reposted?: boolean; inFolder?: boolean; inbox?: Inbox; content: Content };
  type Inbox = "reply" | "quote" | "mention";
  const recent = new Map<string, Content>();
  const isName = (v: unknown): v is string => typeof v === "string" && /^[A-Za-z_][A-Za-z0-9_.-]{0,79}$/.test(v);
  const id = (v: unknown): v is string => typeof v === "string" && /^[1-9]\d{0,19}$/.test(v);
  const https = (v: unknown): v is string => typeof v === "string" && v.startsWith("https://");
  const unwrap = (v?: Raw) => v?.__typename === "TweetWithVisibilityResults" ? v.tweet : v;
  const dispatch = (kind: string, data: Raw) =>
    document.dispatchEvent(new CustomEvent("orisumi:x", { detail: { kind, data } }));
  type Emit = (kind: string, data: Raw) => void;
  // Replace each value with a constant of the same JSON type in the page world.
  function shape(row?: Raw) {
    const result: Raw = Object.create(null);
    if (row && typeof row === "object" && !Array.isArray(row))
      for (const [key, value] of Object.entries(row))
        if (isName(key))
          result[key] = value === null ? null : Array.isArray(value) ? [] :
            typeof value === "object" ? {} : typeof value === "string" ? "" : typeof value === "boolean" ? false : 0;
    return result;
  }

  // A result slot can hold an unfamiliar union member with no tweet ID or legacy fields.
  // Posts are described only where they are read: other operations, such as chats, return them in shapes of their own.
  function inspect(operation: string, response: Raw, watched: boolean) {
    let invalidType = false;
    const variants = [{ path: "operation", value: operation, shape: shape(response) }];
    const types = new Map<string, Set<string>>();
    function visit(node: Raw, depth: number, result = false) {
      if (!node || typeof node !== "object" || depth > 64) return;
      if (Array.isArray(node)) { for (const item of node) visit(item, depth + 1); return; }
      const type = node.__typename;
      if (result || type === "Tweet" || type === "TweetWithVisibilityResults") {
        if (isName(type)) {
          const keys = types.get(type) ?? new Set<string>();
          const before = keys.size;
          for (const key of Object.keys(node)) if (isName(key)) keys.add(key);
          if (keys.size > before) variants.push({ path: "__typename", value: type, shape: shape(node) });
          types.set(type, keys);
        } else if (type != null) invalidType = true;
        visit(node.tweet, depth + 1, true);
        visit(node.quoted_status_result?.result, depth + 1, true);
        visit(node.legacy?.retweeted_status_result?.result, depth + 1, true);
        return;
      }
      for (const [key, child] of Object.entries(node)) {
        if (!child || typeof child !== "object" || key === "entities" || !isName(key)) continue;
        if (["tweet_results", "tweetResult", "retweet_results", "quoted_status_result", "retweeted_status_result"].includes(key))
          visit(child.result, depth + 1, true);
        else visit(child, depth + 1);
      }
    }
    if (watched) visit(response?.data, 0);
    return { schema: { operation, variants }, invalidType };
  }
  let reportedHook = false;
  function hookError(operation = "hook") {
    if (reportedHook) return;
    reportedHook = true;
    dispatch("diagnostic", { evidence: "schema_broken", reason: "hook", operation });
  }

  let intercepted = false;
  let silentTimer: number | undefined;
  function visibility() {
    window.clearTimeout(silentTimer);
    if (document.visibilityState !== "visible" || intercepted) return;
    silentTimer = window.setTimeout(() => {
      if (!intercepted && !/^\/(?:login|i\/flow\/login)(?:\/|$)/.test(location.pathname))
        dispatch("diagnostic", { evidence: "hook_silent", operation: "page" });
    }, 30_000);
  }
  document.addEventListener("visibilitychange", visibility);
  visibility();

  function user(value?: Raw, fallback?: string, known?: User): User | undefined {
    const uid = value?.rest_id ?? value?.id_str ?? fallback;
    if (!id(uid)) return;
    const handle = value?.core?.screen_name ?? known?.handle ?? value?.legacy?.screen_name ?? value?.screen_name;
    const name = value?.core?.name ?? known?.name ?? value?.legacy?.name ?? value?.name;
    return { id: uid, handle: handle ?? undefined, name: name ?? undefined };
  }

  // X may drop its startup state after hydration. Keep the last value it assigned.
  let initial: Raw | undefined = Reflect.get(window, "__INITIAL_STATE__");
  try {
    let value = initial;
    Object.defineProperty(window, "__INITIAL_STATE__", { configurable: true, enumerable: true,
      get: () => value, set: next => { value = next; if (next) initial = next; } });
  } catch { /* An existing non-configurable state stays readable through initial. */ }
  // twid holds only the signed-in user ID, which the page itself can read.
  const twid = () => String(document.cookie ?? "").match(/(?:^|;\s*)twid="?u(?:%3D|=)(\d+)/)?.[1];
  const missing = () => !initial ? "state_absent" : !initial.session ? "state_no_session" :
    !initial.session.user_id ? "session_no_user_id" : "state_ok";

  let viewer: User | undefined;
  let latestViewer = 0;
  let confirmed: User | undefined;
  function identity() {
    const state = initial;
    const uid = state?.session?.user_id ?? twid();
    const current = viewer ?? user(state?.entities?.users?.entities?.[uid], uid);
    const link = document.querySelector<HTMLAnchorElement>('a[data-testid="AppTabBar_Profile_Link"]');
    const handle = link?.pathname.match(/^\/([a-zA-Z0-9_]{1,15})\/?$/)?.[1];
    const expected = current?.handle ?? (confirmed?.id === current?.id ? confirmed?.handle : undefined);
    const mismatch = handle && expected && handle.toLowerCase() !== expected.toLowerCase();
    return { current: current && { ...current, handle: current.handle ?? handle }, mismatch };
  }

  function merge(target: Raw, source: Raw) {
    for (const [key, value] of Object.entries(source)) if (value != null) target[key] ??= value;
  }

  function project(tweet: Raw, post: Post) {
    const legacy = tweet.legacy ?? {};
    const note = tweet.note_tweet?.note_tweet_results?.result;
    const content = post.content;
    const author = user(tweet.core?.user_results?.result, legacy.user_id_str, content.author);
    if (author) content.author = author;
    const original = unwrap(legacy.retweeted_status_result?.result);
    // A repost repeats its original's flags. They belong to the original alone.
    if (!original) for (const [key, flag] of [["liked", "favorited"], ["bookmarked", "bookmarked"], ["reposted", "retweeted"]] as const)
      if (typeof legacy[flag] === "boolean") post[key] ??= legacy[flag];
    const text = note?.text ?? legacy.full_text;
    const createdAt = Date.parse(legacy.created_at);
    merge(content, {
      createdAt: Number.isFinite(createdAt) ? createdAt : undefined, lang: legacy.lang,
      conversationId: legacy.conversation_id_str, inReplyToId: legacy.in_reply_to_status_id_str,
      quotedId: legacy.quoted_status_id_str ?? unwrap(tweet.quoted_status_result?.result)?.rest_id,
      retweetOfId: original?.rest_id ?? legacy.retweeted_status_id_str,
      articleTitle: tweet.article?.article_results?.result?.title,
      client: typeof tweet.source === "string" ? tweet.source.replace(/<[^>]*>/g, "") || undefined : undefined,
      editIds: tweet.edit_control?.edit_tweet_ids ?? tweet.edit_control?.edit_control_initial?.edit_tweet_ids,
    });
    if (typeof text === "string" && (!content.textComplete || typeof note?.text === "string")) {
      content.text = text;
      content.textComplete = typeof note?.text === "string" || legacy.truncated !== true;
    }
    const urls = note?.entity_set?.urls ?? legacy.entities?.urls;
    if (Array.isArray(urls)) {
      const expanded = urls.map(u => u.expanded_url ?? u.url).filter(https);
      if (expanded.length || !content.urls) content.urls = expanded;
    }
    const media = legacy.extended_entities?.media ?? legacy.entities?.media;
    if (Array.isArray(media) && (media.length || !content.media))
      content.media = media.filter(m => https(m.media_url_https)).map(m => ({
        type: m.type, url: m.media_url_https, alt: m.ext_alt_text ?? undefined,
      }));
    const bindings = tweet.card?.legacy?.binding_values;
    if (Array.isArray(bindings)) {
      const card: Raw = {};
      for (const { key, value } of bindings) {
        const v = value?.string_value;
        if (typeof v !== "string") continue;
        if (key === "title" || key === "description") card[key] = v;
        if (key === "card_url" && https(v)) card.url = v;
      }
      if (Object.keys(card).length) merge(content.card ??= {}, card);
    }
  }

  // Keep response order for top-level timeline entries. Embedded quotes and originals
  // contribute flags and content, but do not turn into extra entries in list_read.
  function parse(data: Raw, mismatch: (field: string) => void, entry?: (tweet: Raw, post: Post) => void) {
    const posts = new Map<string, Post>();
    const postIds: string[] = [];
    const users: User[] = [];
    let folders: Raw[] | undefined;
    let timeline = false;
    let hasFavorited = false, hasBookmarked = false;
    function visit(node: Raw, embedded: boolean) {
      if (!node || typeof node !== "object") return;
      // A pinned post comes first at any age. Keep its content, but not as a position in the list.
      embedded ||= node.type === "TimelinePinEntry";
      if (Array.isArray(node.instructions) || Array.isArray(node.entries)) timeline = true;
      if (Array.isArray(node.bookmark_collections_slice?.items)) folders = node.bookmark_collections_slice.items;
      if (node.__typename === "User" && !embedded &&
          !node.timeline && !node.timeline_v2 && !node.notification_timeline) {
        const u = user(node);
        if (u) users.push(u);
        return;
      }
      const tweet = unwrap(node);
      if ((node.__typename === "Tweet" || node.__typename === "TweetWithVisibilityResults") && !id(tweet?.rest_id))
        mismatch("rest_id");
      // Chats already return posts with their content under details. Reading one here would silently lose it.
      if ((tweet?.__typename === "Tweet" || node.__typename === "TweetWithVisibilityResults") && tweet?.details && !tweet.legacy) mismatch("legacy");
      if (tweet && (tweet.__typename === "Tweet" || node.__typename === "TweetWithVisibilityResults" ||
          (!tweet.__typename && tweet.legacy?.full_text !== undefined)) && id(tweet.rest_id)) {
        const tid = tweet.rest_id;
        if (!embedded) postIds.push(tid);
        const post = posts.get(tid) ?? { id: tid, content: {} };
        hasFavorited ||= Object.hasOwn(tweet.legacy ?? {}, "favorited");
        hasBookmarked ||= Object.hasOwn(tweet.legacy ?? {}, "bookmarked");
        project(tweet, post);
        posts.set(tid, post);
        if (!embedded) entry?.(tweet, post);
        visit(tweet.quoted_status_result?.result, true);
        visit(tweet.legacy?.retweeted_status_result?.result, true);
        return;
      }
      for (const child of Object.values(node)) if (child && typeof child === "object") visit(child, embedded);
    }
    visit(data, false);
    for (const { id, content } of posts.values()) {
      if (content.text === undefined) continue;
      const cached = recent.get(id);
      if (cached?.textComplete && !content.textComplete) continue;
      recent.delete(id);
      recent.set(id, content);
      if (recent.size > 500) recent.delete(recent.keys().next().value!);
    }
    return { posts, postIds, users, folders, timeline, hasFavorited, hasBookmarked };
  }

  function related(roots: Set<string>, posts: Map<string, Post>, account: string) {
    const selected = new Map<string, Content>();
    function include(tid: string) {
      const content = posts.get(tid)?.content ?? recent.get(tid);
      if (!content || content.text === undefined || (content.retweetOfId && content.author?.id !== account)) return;
      // The posting client describes a person's device; keep only the viewer's own.
      selected.set(tid, content.author?.id === account ? content : { ...content, client: undefined });
      if (recent.has(tid)) {
        recent.delete(tid);
        recent.set(tid, content);
      }
      return content;
    }
    for (const tid of roots) {
      const root = include(tid);
      for (const ref of [root?.quotedId, root?.inReplyToId, root?.retweetOfId]) if (ref) include(ref);
    }
    return selected;
  }

  // Why a post reached the viewer's notifications. Likes of the viewer's own posts stay undefined.
  function inbox(tweet: Raw, account: string): Inbox | undefined {
    const legacy = tweet.legacy ?? {};
    const mentions = legacy.entities?.user_mentions;
    const author = (t?: Raw) => t?.core?.user_results?.result?.rest_id ?? t?.legacy?.user_id_str;
    if (author(tweet) === account) return;
    return legacy.in_reply_to_user_id_str === account ? "reply" :
      author(unwrap(tweet.quoted_status_result?.result)) === account ? "quote" :
      Array.isArray(mentions) && mentions.some(m => m?.id_str === account) ? "mention" : undefined;
  }

  function read(operation: string, variables: Raw, data: Raw, base: Raw, bytes: number, emit: Emit) {
    const { account } = base;
    const own = variables.userId === account;
    if (!own && (operation === "Following" || replies(operation))) return;
    const mismatch = (field: string) => emit("diagnostic", { evidence: "schema_broken", reason: "schema_mismatch", operation, field });
    const { posts, postIds, users, folders, timeline, hasFavorited, hasBookmarked } = parse(data, mismatch,
      operation === "NotificationsTimeline" ? (tweet, post) => { post.inbox = inbox(tweet, account); } : undefined);
    const folderId = variables.bookmark_collection_id;
    const list = operation === "Likes" && own ? "likes" :
      operation === "Bookmarks" || operation === "BookmarksTimeline" ? "bookmarks" :
      operation === "BookmarkFolderTimeline" ? "folder" :
      own && operation === "UserRepostsTimeline" ? "reposts" :
      own && (operation === "UserOriginalsTimeline" || replies(operation)) ? "posts" : undefined;
    if (operation === "BookmarkFoldersSlice") {
      if (folders) emit("folders", { ...base, folders: folders.map(({ id, name }) => ({ id, name })) });
      else if (bytes > 2048) mismatch("bookmark_collections_slice");
      return;
    }
    if (operation === "Following") {
      if (!timeline && bytes > 2048) mismatch("instructions");
      emit("page", { ...base, posts: [], users });
      return;
    }
    const entries = [...posts.values()];
    if (bytes > 2048) {
      if (!timeline && operation !== "TweetResultByRestId") mismatch("instructions");
      else if (entries.length) {
        if (!hasFavorited) mismatch("favorited");
        else if (!hasBookmarked) mismatch("bookmarked");
        else if (entries.every(p => p.content.text === undefined)) mismatch("full_text");
      } else if (operation === "TweetResultByRestId" && !data?.tweetResult) mismatch("tweetResult");
    }
    if (list === "folder" && !id(folderId)) { mismatch("bookmark_collection_id"); return; }
    if (list === "folder") for (const tid of postIds) posts.get(tid)!.inFolder = true;
    const roots = new Set<string>();
    for (const p of entries) {
      if (p.liked || p.bookmarked || p.reposted || p.inFolder || p.inbox || p.content.author?.id === account) roots.add(p.id);
      if (p.content.author?.id === account && p.content.retweetOfId) roots.add(p.content.retweetOfId);
    }
    const selected = related(roots, posts, account);
    const batch = entries.map(({ content, ...post }) => ({ ...post, content: selected.get(post.id) }));
    for (const [id, content] of selected) if (!posts.has(id)) batch.push({ id, content });
    if (batch.length) emit("page", { ...base, posts: batch });
    if (list && timeline) emit("list_read", {
      ...base, list, folderId: list === "folder" ? folderId : undefined, firstPage: !variables.cursor, postIds,
    });
  }

  function action(operation: string, variables: Raw, response: Raw, base: Raw, emit: Emit) {
    if (response?.errors?.length) {
      const codes = Array.isArray(response.errors) ? response.errors.map((e: Raw) => e?.code)
        .filter((v: unknown) => typeof v === "number" && Number.isInteger(v) && v >= -2147483648 && v <= 2147483647) : [];
      return emit("diagnostic", { evidence: "action_failed", operation, codes });
    }
    let [action, key] = actions.get(operation)!;
    const fail = (field: string) => emit("diagnostic", { evidence: "schema_broken", reason: "action_unrecognized", operation, field });
    if (action === "follow" || action === "unfollow") {
      const target = user(response);
      if (!target || target.id !== variables.user_id) return fail("user_id");
      emit("action", { ...base, action, user: target });
      return;
    }
    const result = response?.data?.[key];
    const done = ["like", "unlike", "bookmark", "unbookmark", "folder_add", "folder_remove"].includes(action);
    if (result !== "Done" && (done || !result || typeof result !== "object")) return fail(key);
    if (action === "folder_create" || action === "folder_rename" || action === "folder_delete") {
      const folderId = action === "folder_create" ? result.id : variables.bookmark_collection_id;
      if (!id(folderId) || result.id && result.id !== folderId) return fail("bookmark_collection_id");
      const name = action === "folder_delete" ? undefined : result.name ?? variables.name;
      if (action !== "folder_delete" && typeof name !== "string") return fail("name");
      emit("action", { ...base, action, folderId, name });
      return;
    }
    const folder = action === "folder_add" || action === "folder_remove";
    if (folder && !id(variables.bookmark_collection_id)) return fail("bookmark_collection_id");
    const created = unwrap(result.tweet_results?.result ?? result.retweet_results?.result);
    const postId = action === "post" ? created?.rest_id :
      action === "unrepost" ? variables.source_tweet_id : variables.tweet_id;
    if (!id(postId)) return fail("tweet_id");
    const { posts } = parse(result, fail);
    const roots = new Set<string>([postId]);
    if (action === "post") {
      const content = posts.get(postId)?.content;
      if (!content || content.text === undefined) return fail("tweet_results");
      content.author ??= { id: base.account };
      if (content.author.id !== base.account) return emit("diagnostic", { evidence: "account_mismatch", operation });
      if (content.inReplyToId) action = "reply";
      else if (content.quotedId) action = "quote";
    }
    if (action === "repost" && created?.rest_id) roots.add(created.rest_id);
    const selected = related(roots, posts, base.account);
    emit("action", { ...base, action, postId, folderId: folder ? variables.bookmark_collection_id : undefined,
      posts: [...selected].map(([id, content]) => ({ id, content })) });
  }

  const ok = (status: number) => status >= 200 && status < 300;
  // Operation names this document requested. A sync that waits in vain reads them for its diagnostic.
  const seen: string[] = [];
  Reflect.set(window, Symbol.for("orisumi.x.seen"), seen);
  let requestNumber = 0;
  function observe(target: string, body: () => unknown) {
    const url = new URL(target, location.origin);
    if (url.origin !== "https://x.com" && url.origin !== "https://api.x.com") return;
    if (url.pathname.startsWith("/i/api/")) intercepted = true;
    const rest = url.pathname.match(/^\/i\/api\/1\.1\/friendships\/(create|destroy)\.json$/)?.[1];
    const operation = rest ? "friendships_" + rest : url.pathname.match(/^\/(?:i\/api\/)?graphql\/[\w-]+\/([^/]+)$/)?.[1];
    if (!operation) return;
    const named = isName(operation);
    if (named && !seen.includes(operation)) seen.push(operation);
    const isViewer = operation === "Viewer" || operation === "ViewerV2";
    intercepted = true;
    const watched = !!rest || operations.has(operation) || prefixes.some(prefix => operation.startsWith(prefix));
    const startedAt = Date.now();
    const number = ++requestNumber;
    const previous = watched ? identity().current : undefined;
    const sent = watched ? body() : undefined;
    const projectResponse = (response: Raw, raw: string, requestBody: unknown, emit: Emit) => {
      const data = response?.data;
      if (isViewer) {
        if (number < latestViewer) return;
        latestViewer = number;
        viewer = user((data?.viewer ?? data?.viewer_v2)?.user_results?.result);
        if (!viewer) return emit("diagnostic", { evidence: "account_unresolved", operation });
      }
      const { current, mismatch } = identity();
      if (!current) return emit("diagnostic", { evidence: "account_unresolved", operation,
        field: missing() + (twid() ? "_twid" : "_no_twid") });
      if (mismatch || !isViewer && previous && (previous.id !== current.id ||
          previous.handle && current.handle && previous.handle.toLowerCase() !== current.handle.toLowerCase()))
        return emit("diagnostic", { evidence: "account_mismatch", operation });
      if (confirmed && confirmed.id !== current.id) recent.clear();
      confirmed = current;
      const base = { account: current.id, viewer: current, startedAt };
      if (isViewer) { emit("page", { ...base, posts: [] }); return; }
      let variables: Raw = {};
      if (rest) variables.user_id = new URLSearchParams(String(requestBody)).get("user_id");
      else {
        const query = url.searchParams.get("variables");
        try {
          if (query) variables = JSON.parse(query);
          else if (typeof requestBody === "string" && requestBody) variables = JSON.parse(requestBody).variables ?? {};
        } catch {
          return emit("diagnostic", { evidence: "schema_broken", operation, field: "variables",
            reason: actions.has(operation) ? "action_unrecognized" : "schema_mismatch" });
        }
      }
      if (actions.has(operation)) action(operation, variables, response, base, emit);
      else read(operation, variables, data, base, new TextEncoder().encode(raw).length, emit);
    };
    const receive = (raw: string, status: number, requestBody: unknown) => {
      let response: Raw = {};
      let invalid = false;
      if (ok(status)) {
        try { response = JSON.parse(raw); }
        catch { invalid = true; }
      }
      // Include drift with this response's first delivery so the receiver commits it with the facts.
      const inspection = rest || !named ? undefined : inspect(operation, response, watched);
      let schema = inspection?.schema;
      const issues = new Map<string, Raw>();
      const emit: Emit = (kind, data) => {
        if (data.evidence === "schema_broken") {
          issues.set(data.reason + ":" + data.field, { ...data, shape: shape(response) });
          return;
        }
        if (issues.size && kind !== "diagnostic") {
          data.issues = [...issues.values()];
          issues.clear();
        }
        dispatch(kind, { ...data, schema });
        schema = undefined;
      };
      if (!named || inspection?.invalidType) emit("diagnostic", { evidence: "schema_broken", reason: "invalid_variant",
        operation: named ? operation : "graphql", field: named ? "__typename" : "operation" });
      if (watched && invalid) emit("diagnostic", { evidence: "schema_broken", operation, reason: "invalid_json" });
      else if (watched && ok(status)) projectResponse(response, raw, requestBody, emit);
      else if (watched && status) emit("diagnostic", { evidence: "http_error", operation, field: "status_" + status });
      for (const issue of issues.values()) {
        dispatch("diagnostic", { ...issue, schema });
        schema = undefined;
      }
      if (schema) emit("schema", {});
    };
    return { operation, receive: (raw: string, status: number) =>
      sent && typeof sent === "object" && "then" in sent
        ? Promise.resolve(sent).then(value => receive(raw, status, value)) : receive(raw, status, sent) };
  }

  const fetch = window.fetch;
  window.fetch = function(input, init) {
    let observer;
    try {
      // Request bodies become consumed when passed to fetch. Clone only watched requests.
      observer = observe(input instanceof Request ? input.url : String(input), () =>
        init?.body ?? (input instanceof Request && input.body ? input.clone().text().catch(() => { hookError(); }) : undefined));
    } catch { hookError(); }
    const pending = fetch.call(this, input, init);
    if (observer) {
      const { receive, operation } = observer;
      void pending.then(response => {
        if (!response.ok) return receive("", response.status);
        return response.clone().text().then(text => receive(text, response.status));
      }, () => receive("", 0)).catch(() => hookError(operation));
    }
    return pending;
  };

  const { open, send } = XMLHttpRequest.prototype;
  const urls = new WeakMap<XMLHttpRequest, string>();
  XMLHttpRequest.prototype.open = function(this: XMLHttpRequest, ...args: Parameters<typeof open>) {
    try { urls.set(this, String(args[1])); }
    catch { hookError(); }
    Reflect.apply(open, this, args);
  } as typeof open;
  XMLHttpRequest.prototype.send = function(body) {
    try {
      const observer = observe(urls.get(this) ?? "", () => body);
      if (observer) this.addEventListener("loadend", () => {
        try {
          const raw = !ok(this.status) ? "" : this.responseType === "json" ? JSON.stringify(this.response) : this.responseText;
          observer.receive(raw, this.status)?.catch(() => hookError(observer.operation));
        } catch { hookError(observer.operation); }
      }, { once: true });
    } catch { hookError(); }
    return Reflect.apply(send, this, [body]);
  };
})();
