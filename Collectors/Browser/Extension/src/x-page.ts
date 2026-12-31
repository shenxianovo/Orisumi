/// <reference lib="dom" />

// Injected from the shared declaration at extension build time.
declare const xOperations: string[];
declare const xActions: [string, [string, string]][];

// Share the hook only between installations speaking the same bridge protocol.
(() => {
  const installed = Symbol.for("orisumi.x.observer.v5");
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
  type User = { id: string; handle?: string; name?: string; [key: string]: unknown };
  type Content = { author?: User; text?: string; textComplete?: boolean; quotedId?: string;
    inReplyToId?: string; inReplyToUserId?: string; retweetOfId?: string; mentions?: { id: string; handle?: string; hidden?: boolean }[];
    metrics?: Raw; [key: string]: unknown };
  type Post = { id: string; liked?: boolean; bookmarked?: boolean; reposted?: boolean; inFolder?: boolean; inbox?: Inbox; content: Content };
  type Inbox = "reply" | "quote" | "mention";
  const recent = new Map<string, Content>();
  const isName = (v: unknown): v is string => typeof v === "string" && /^[A-Za-z_][A-Za-z0-9_.-]{0,79}$/.test(v);
  const id = (v: unknown): v is string => typeof v === "string" && /^[1-9]\d{0,19}$/.test(v);
  // The bridge rejects a whole message over one bad value, so apply its rules here first.
  function web(v: unknown, scheme = /^https?:\/\//): v is string {
    if (typeof v !== "string" || !scheme.test(v)) return false;
    try { return !!new URL(v).hostname; }
    catch { return false; }
  }
  const https = (v: unknown): v is string => web(v, /^https:\/\//);
  const text = (v: unknown) => typeof v === "string" ? v : undefined;
  const flag = (v: unknown) => typeof v === "boolean" ? v : undefined;
  const count = (v: unknown) => typeof v === "number" && Number.isSafeInteger(v) && v >= 0 ? v : undefined;
  const handleOf = (v: unknown) => typeof v === "string" && /^\w{1,15}$/.test(v) ? v : undefined;
  const unwrap = (v?: Raw) => v?.__typename === "TweetWithVisibilityResults" ? v.tweet : v;
  const dispatch = (kind: string, data: Raw, observedAt = Date.now()) =>
    document.dispatchEvent(new CustomEvent("orisumi:x:v5", { detail: { kind, data, observedAt } }));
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

  function merge(target: Raw, source: Raw) {
    for (const [key, value] of Object.entries(source)) if (value != null) target[key] ??= value;
  }

  // Newer responses move the legacy fields into groups of their own. REST responses have no legacy object at all.
  function user(value?: Raw, fallback?: string, known?: User): User | undefined {
    const uid = value?.rest_id ?? value?.id_str ?? fallback;
    if (!id(uid)) return;
    const legacy = value?.legacy ?? value ?? {};
    const avatar = value?.avatar?.image_url ?? legacy.profile_image_url_https;
    const result: User = { id: uid,
      handle: handleOf(value?.core?.screen_name ?? known?.handle ?? legacy.screen_name ?? value?.screen_name),
      name: text(value?.core?.name ?? known?.name ?? legacy.name ?? value?.name) };
    merge(result, {
      avatarUrl: https(avatar) ? avatar : undefined,
      bio: text(value?.profile_bio?.description ?? legacy.description),
      followers: count(value?.relationship_counts?.followers ?? legacy.followers_count),
      following: count(value?.relationship_counts?.following ?? legacy.friends_count),
      posts: count(value?.tweet_counts?.tweets ?? legacy.statuses_count),
      likes: count(value?.action_counts?.favorites_count ?? legacy.favourites_count),
      media: count(value?.tweet_counts?.media_tweets ?? legacy.media_count),
      listed: count(legacy.listed_count),
      viewerFollows: flag(value?.relationship_perspectives?.following ?? legacy.following),
      followsViewer: flag(value?.relationship_perspectives?.followed_by ?? legacy.followed_by),
    });
    if (known) merge(result, known);
    return result;
  }
  // Profiles and counts change. Repeating a remembered one later would record an old value as current.
  const lasting = (content: Content): Content =>
    ({ ...content, author: content.author ? { id: content.author.id } : undefined, metrics: undefined });

  // X may drop its startup state after hydration. Keep the last value it assigned.
  let initial: Raw | undefined = Reflect.get(window, "__INITIAL_STATE__");
  try {
    let value = initial;
    const prior = Object.getOwnPropertyDescriptor(window, "__INITIAL_STATE__");
    Object.defineProperty(window, "__INITIAL_STATE__", { configurable: true, enumerable: true,
      get: () => prior?.get ? prior.get.call(window) : value,
      set: next => { prior?.set?.call(window, next); value = next; if (next) initial = next; } });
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
    const body = note?.text ?? legacy.full_text;
    const createdAt = Date.parse(legacy.created_at);
    const article = tweet.article?.article_results?.result;
    const blocks = article?.content_state?.blocks;
    merge(content, {
      createdAt: Number.isFinite(createdAt) ? createdAt : undefined, lang: legacy.lang,
      conversationId: legacy.conversation_id_str, inReplyToId: legacy.in_reply_to_status_id_str,
      inReplyToUserId: id(legacy.in_reply_to_user_id_str) ? legacy.in_reply_to_user_id_str : undefined,
      quotedId: legacy.quoted_status_id_str ?? unwrap(tweet.quoted_status_result?.result)?.rest_id,
      retweetOfId: original?.rest_id ?? legacy.retweeted_status_id_str,
      articleTitle: article?.title,
      articleText: text(article?.plain_text)?.trim() || (Array.isArray(blocks) ? blocks.filter(b => b?.type !== "atomic" && text(b?.text))
        .map(b => b.text).join("\n").trim() : undefined) || undefined,
      client: typeof tweet.source === "string" ? tweet.source.replace(/<[^>]*>/g, "") || undefined : undefined,
      editIds: tweet.edit_control?.edit_tweet_ids ?? tweet.edit_control?.edit_control_initial?.edit_tweet_ids,
    });
    if (typeof body === "string" && (!content.textComplete || typeof note?.text === "string")) {
      content.text = body;
      content.textComplete = typeof note?.text === "string" || legacy.truncated !== true;
    }
    const urls = note?.entity_set?.urls ?? legacy.entities?.urls;
    if (Array.isArray(urls)) {
      const expanded = urls.map(u => u.expanded_url ?? u.url).filter(v => web(v));
      if (expanded.length || !content.urls) content.urls = expanded;
    }
    const named = [legacy.entities?.user_mentions, note?.entity_set?.user_mentions];
    if (named.some(Array.isArray)) {
      const mentions = new Map((content.mentions ?? []).map(m => [m.id, m]));
      for (const [i, items] of named.entries()) {
        if (!Array.isArray(items)) continue;
        const start = (i === 0 ? legacy : note)?.display_text_range?.[0];
        for (const m of items) if (id(m?.id_str)) {
          const hidden = m.indices?.[0] < start;
          if (!hidden || !mentions.has(m.id_str))
            mentions.set(m.id_str, { id: m.id_str, handle: handleOf(m.screen_name), ...hidden ? { hidden: true } : {} });
        }
      }
      content.mentions = [...mentions.values()];
    }
    // A repost repeats its original's counts too.
    if (!content.retweetOfId) {
      const views = tweet.views?.count;
      const metrics: Raw = {};
      merge(metrics, { likes: count(legacy.favorite_count), reposts: count(legacy.retweet_count), replies: count(legacy.reply_count),
        quotes: count(legacy.quote_count), bookmarks: count(legacy.bookmark_count),
        views: count(typeof views === "string" && /^\d+$/.test(views) ? Number(views) : views) });
      if (Object.keys(metrics).length) merge(content.metrics ??= {}, metrics);
    }
    const media = legacy.extended_entities?.media ?? legacy.entities?.media;
    if (Array.isArray(media) && (media.length || !content.media))
      content.media = media.filter(m => https(m.media_url_https)).map(m => ({
        type: m.type, url: m.media_url_https, alt: m.ext_alt_text ?? undefined,
        key: text(m.media_key ?? m.media_results?.result?.media_key), durationMs: count(m.video_info?.duration_millis),
        variants: Array.isArray(m.video_info?.variants) ? m.video_info.variants.filter((v?: Raw) => https(v?.url))
          .map((v: Raw) => ({ url: v.url, contentType: text(v.content_type), bitrate: count(v.bitrate) })) : undefined,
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
  function parse(data: Raw, mismatch: (field: string) => void) {
    const posts = new Map<string, Post>();
    const postIds: string[] = [];
    const instructions: Raw[] = [];
    let folders: Raw[] | undefined;
    let timeline = false;
    let hasFavorited = false, hasBookmarked = false;
    function visit(node: Raw, embedded: boolean) {
      if (!node || typeof node !== "object") return;
      // A pinned post comes first at any age. Keep its content, but not as a position in the list.
      embedded ||= node.type === "TimelinePinEntry";
      if (Array.isArray(node.instructions) || Array.isArray(node.entries)) timeline = true;
      if (Array.isArray(node.instructions)) instructions.push(...node.instructions);
      if (Array.isArray(node.bookmark_collections_slice?.items)) folders = node.bookmark_collections_slice.items;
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
      recent.set(id, { ...lasting(content), articleText: content.articleText ?? cached?.articleText });
      if (recent.size > 500) recent.delete(recent.keys().next().value!);
    }
    return { posts, postIds, instructions, folders, timeline, hasFavorited, hasBookmarked };
  }

  function related(roots: Set<string>, posts: Map<string, Post>, account: string) {
    const selected = new Map<string, Content>();
    function include(tid: string) {
      const content = posts.get(tid)?.content ?? recent.get(tid);
      if (!content || content.text === undefined || (content.retweetOfId && content.author?.id !== account)) return;
      // The posting client describes a person's device and counts describe a post's reach; keep only the viewer's own.
      selected.set(tid, content.author?.id === account ? content : { ...content, client: undefined, metrics: undefined });
      const cached = recent.get(tid);
      if (cached) {
        recent.delete(tid);
        recent.set(tid, cached);
      }
      return content;
    }
    for (const tid of roots) {
      const root = include(tid);
      for (const ref of [root?.quotedId, root?.inReplyToId, root?.retweetOfId]) if (ref) include(ref);
    }
    return selected;
  }

  // How someone else's post addresses the viewer. Only author and post IDs count, never handles.
  function inbox(content: Content, posts: Map<string, Post>, account: string): Inbox | undefined {
    const { author, retweetOfId, inReplyToId, inReplyToUserId, quotedId, mentions } = content;
    if (!author || author.id === account || retweetOfId) return;
    const authorOf = (tid?: string) => tid ? (posts.get(tid)?.content ?? recent.get(tid))?.author?.id : undefined;
    return (inReplyToUserId ?? authorOf(inReplyToId)) === account ? "reply" :
      authorOf(quotedId) === account ? "quote" :
      mentions?.some(m => !m.hidden && m.id === account) ? "mention" : undefined;
  }

  // True only when X says so: a terminating instruction, a spent bottom cursor, or a page with nothing but cursors.
  // A response with errors can be empty for other reasons.
  function ended(instructions: Raw[], partial: boolean) {
    if (partial) return;
    if (instructions.some(i => i?.type === "TimelineTerminateTimeline" && ["Bottom", "TopAndBottom"].includes(i.direction))) return true;
    const entries = instructions.flatMap(i => [i?.entries, i?.moduleItems, i?.entry].flat().filter(Boolean));
    const cursors = entries.map(e => e.content?.cursorType ? e.content : e.content?.itemContent).filter(c => c?.cursorType);
    if (cursors.some(c => c.cursorType === "Bottom" && /^0(?:\||$)/.test(c.value))) return true;
    // Other cursor types, such as ShowMoreThreads, stand for content still to load.
    return instructions.some(i => Array.isArray(i?.entries)) && cursors.length === entries.length &&
      cursors.every(c => c.cursorType === "Top" || c.cursorType === "Bottom") || undefined;
  }

  // Users listed by the timeline itself. Ads, recommendations and users nested in other objects are not members.
  function members(instructions: Raw[], mismatch: (field: string) => void) {
    const users = new Map<string, User>();
    for (const instruction of instructions) {
      if (instruction?.type === "TimelineAddEntries" && !Array.isArray(instruction.entries)) mismatch("entries");
      for (const entry of Array.isArray(instruction?.entries) ? instruction.entries : []) {
        const content = entry?.content, item = content?.itemContent;
        if (content?.cursorType || item?.cursorType || item?.promotedMetadata ||
            /^promoted|who[-_]to[-_]follow|suggest|recommend/i.test(entry?.entryId + " " + content?.clientEventInfo?.component) ||
            ["TimelinePrompt", "TimelineMessagePrompt", "TimelineLabel"].includes(item?.__typename)) continue;
        const result = item?.user_results?.result;
        // Deactivated accounts leave an empty slot.
        if (item?.user_results && !result || result?.__typename === "UserUnavailable") continue;
        const member = result?.__typename === "User" ? user(result) : undefined;
        if (member) users.set(member.id, member);
        else mismatch(result?.__typename === "User" ? "rest_id" : "user_results");
      }
    }
    return [...users.values()];
  }

  const people = new Map([["Favoriters", "likers"], ["Retweeters", "retweeters"], ["Followers", "followers"],
    ["BlueVerifiedFollowers", "verified_followers"], ["Following", "following"]]);
  function read(operation: string, variables: Raw, response: Raw, base: Raw, bytes: number, path: string, emit: Emit) {
    const { account } = base;
    const { data } = response;
    const own = variables.userId === account;
    const partial = !!response.errors?.length;
    const firstPage = !variables.cursor;
    if (operation === "UserByScreenName" || operation === "UserByRestId") {
      const profile = user(data?.user?.result);
      if (profile?.id === account) emit("page", { ...base, viewer: profile, posts: [] });
      return;
    }
    let broken = false;
    const mismatch = (field: string) => {
      broken = true;
      emit("diagnostic", { evidence: "schema_broken", reason: "schema_mismatch", operation, field });
    };
    const names = people.get(operation);
    if (names) {
      const ofPost = names === "likers" || names === "retweeters";
      const postId = ofPost ? variables.tweetId ?? variables.tweet_id : undefined;
      if (!ofPost && !own) return;
      if (ofPost && !id(postId)) return mismatch("tweetId");
      const post = recent.get(postId);
      if (post?.author && post.author.id !== account || post?.retweetOfId) return;
      const { instructions, timeline } = parse(data, mismatch);
      if (!timeline) { if (!partial) mismatch("instructions"); return; }
      const users = members(instructions, mismatch);
      if (users.length || !broken)
        emit("people", { ...base, list: names, postId, users, firstPage, partial: partial || broken || undefined,
          end: ended(instructions, partial || broken) });
      return;
    }
    const { posts, postIds, instructions, folders, timeline, hasFavorited, hasBookmarked } = parse(data, mismatch);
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
    const quoteId = operation === "SearchTimeline" ? path.match(/^\/\w+\/status\/(\d+)\/quotes\/?$/)?.[1] : undefined;
    // List membership can be the only evidence that the viewer saved this post.
    const roots = new Set<string>(list === "likes" || list === "bookmarks" ? postIds : []);
    for (const p of entries) {
      p.inbox = inbox(p.content, posts, account);
      // A fresh quotes page may return only the quoted ID. The receiver verifies ownership.
      if (quoteId && p.content.quotedId === quoteId) roots.add(p.id);
      if (p.liked || p.bookmarked || p.reposted || p.inFolder || p.inbox || p.content.author?.id === account) roots.add(p.id);
      if (p.content.author?.id === account && p.content.retweetOfId) roots.add(p.content.retweetOfId);
    }
    const selected = related(roots, posts, account);
    // A direct quote or reply target can lose its link to the account when
    // opened alone. Offer only that article's text to the backfill worker.
    const focus = path.match(/^\/\w+\/(?:status|article)\/(\d+)\/?$/)?.[1];
    const batch = entries.map(({ content, ...post }) => {
      const articleText = post.id === focus && !selected.has(post.id) && text(content.articleText);
      return { ...post, content: selected.get(post.id), ...(articleText ? { articleText } : {}) };
    });
    for (const [id, content] of selected) if (!posts.has(id)) batch.push({ id, content });
    // A sync waits for these pages, so report them even without a post to record.
    const focal = operation === "TweetDetail" ? { detailId: variables.focalTweetId } : { quoteId };
    const paging = { firstPage, partial: partial || broken || undefined, end: ended(instructions, partial || broken) };
    if (list && timeline) return emit("list_read", {
      ...base, list, folderId: list === "folder" ? folderId : undefined, ...paging, postIds, posts: batch,
    });
    if (timeline && Object.values(focal).some(id)) emit("page", { ...base, posts: batch, ...focal, ...paging });
    else if (batch.length) emit("page", { ...base, posts: batch });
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
      // X can answer before the change shows in this flag. The action itself says what it is now.
      emit("action", { ...base, action, user: { ...target, viewerFollows: undefined } });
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
  Reflect.set(window, Symbol.for("orisumi.x.seen.v5"), seen);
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
    const path = location.pathname;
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
      // identity() can fill the handle from the sidebar. Only the response is profile evidence.
      const base = { account: current.id, viewer: isViewer ? viewer : { id: current.id }, startedAt,
        ...(current.handle && { viewerHandle: current.handle }) };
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
      else read(operation, variables, response ?? {}, base, new TextEncoder().encode(raw).length, path, emit);
    };
    const receive = (raw: string, status: number, requestBody: unknown, observedAt: number) => {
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
        dispatch(kind, { ...data, schema }, observedAt);
        schema = undefined;
      };
      if (!named || inspection?.invalidType) emit("diagnostic", { evidence: "schema_broken", reason: "invalid_variant",
        operation: named ? operation : "graphql", field: named ? "__typename" : "operation" });
      if (watched && invalid) emit("diagnostic", { evidence: "schema_broken", operation, reason: "invalid_json" });
      else if (watched && ok(status)) projectResponse(response, raw, requestBody, emit);
      else if (watched && status) emit("diagnostic", { evidence: "http_error", operation, field: "status_" + status });
      for (const issue of issues.values()) {
        dispatch("diagnostic", { ...issue, schema }, observedAt);
        schema = undefined;
      }
      if (schema) emit("schema", {});
    };
    return { operation, receive: (raw: string, status: number, observedAt = Date.now()) =>
      sent && typeof sent === "object" && "then" in sent
        ? Promise.resolve(sent).then(value => receive(raw, status, value, observedAt)) : receive(raw, status, sent, observedAt) };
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
