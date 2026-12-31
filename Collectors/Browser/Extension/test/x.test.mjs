import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import test from "node:test";
import { createContext, runInContext } from "node:vm";

const script = name => readFile(new URL("../bin/test-extension/" + name + ".js", import.meta.url), "utf8");
const [page, bridge] = await Promise.all([script("x-page"), script("x-bridge")]);
const url = (op, variables) => "https://x.com/i/api/graphql/query-hash/" + op +
  (variables ? "?variables=" + encodeURIComponent(JSON.stringify(variables)) : "");
const tick = () => new Promise(resolve => setImmediate(resolve));

// Synthetic fixtures. Tweet, visibility, note and timeline shapes follow
// d60/twikit (tweet.py), mikf/gallery-dl (twitter.py), and twitter-web-exporter.
const tweet = (rest_id, flags) => ({ __typename: "Tweet", rest_id, legacy: {
  user_id_str: "99", full_text: "body " + rest_id, favorited: false, bookmarked: false, ...flags,
} });
const timeline = (...results) => ({ instructions: [{ type: "TimelineAddEntries", entries: results.map(result => ({
  content: { itemContent: { tweet_results: { result } } },
})) }] });
// User lists follow fa0311/twitter-openapi (TimelineUser, TimelineTimelineCursor, TimelineTerminateTimeline).
const person = (rest_id, extra) => ({ __typename: "User", rest_id, core: { screen_name: "u" + rest_id }, ...extra });
const listed = (result, item) => ({ entryId: "user-" + result?.rest_id, content: { entryType: "TimelineTimelineItem",
  itemContent: { __typename: "TimelineUser", user_results: { result }, ...item } } });
const cursor = (value, cursorType = "Bottom") => ({ entryId: "cursor-" + value, content: {
  entryType: "TimelineTimelineCursor", cursorType, value } });
const entries = (...entries) => ({ instructions: [{ type: "TimelineAddEntries", entries }] });
const ownList = timeline => ({ user: { result: { __typename: "User", timeline: { timeline } } } });
const visible = tweet => ({ __typename: "TweetWithVisibilityResults", tweet });

function setup({ state = { session: { user_id: "15" } } } = {}) {
  const messages = [], timers = [], schemas = [];
  const document = new EventTarget();
  document.querySelector = () => ({ pathname: "/me" });
  document.visibilityState = "visible";
  class XHR extends EventTarget {
    open(...args) { this.args = args; }
    send(body) { this.body = body; }
    finish(response) {
      this.status = 200;
      this.responseText = JSON.stringify(response);
      this.dispatchEvent(new Event("loadend"));
    }
  }
  const window = {
    ...(state ? { __INITIAL_STATE__: state } : {}),
    fetch: input => {
      if (input instanceof Request) void input.text();
      return window.response;
    },
    setTimeout(callback, delay) { timers.push({ callback, delay }); return timers.length; },
    clearTimeout(timer) { if (timer) timers[timer - 1].cancelled = true; },
  };
  const location = new URL("https://x.com/home");
  const context = createContext({ document, window, CustomEvent, Request, XMLHttpRequest: XHR,
    location, URL, URLSearchParams, TextEncoder });
  // The manifest's minimum Chrome version only has the URL constructor.
  class ChromeURL extends URL { static canParse = undefined; }
  const isolated = createContext({ window: {}, document, URL: ChromeURL, TextEncoder, chrome: {
    runtime: { id: "fixture", sendMessage: async value => {
      const frame = structuredClone(value);
      if (frame.data.schema) {
        schemas.push(frame.data.schema);
        delete frame.data.schema;
      }
      for (const data of frame.data.issues ?? []) messages.push({ kind: "diagnostic", data });
      if (frame.kind !== "schema") messages.push(frame);
    } },
  } });
  runInContext(bridge, isolated);
  runInContext(bridge, isolated);
  runInContext(page, context);
  runInContext(page, context);
  async function load(op, data, variables, status = 200) {
    window.response = Promise.resolve(Response.json({ data }, { status }));
    const result = window.fetch(url(op, variables));
    assert.equal(result, window.response);
    await result;
    await tick();
  }
  function post(op, variables, data, errors) {
    const xhr = new XHR();
    const body = JSON.stringify({ variables, unrelated: "extra" });
    xhr.open("POST", url(op), true);
    xhr.send(body);
    assert.equal(xhr.body, body);
    xhr.finish({ data, errors });
  }
  return { messages, schemas, window, XHR, document, location, timers, load, post };
}

test("X merges repeated IDs, unwraps reposts and visibility and projects just related content", async () => {
  const { messages, load } = setup();
  const original = tweet("1234567890123456789", { favorited: true, bookmarked: undefined, truncated: true,
    created_at: "Wed Oct 10 20:19:24 +0000 2018", favorite_count: 456, entities: {
      urls: [{ expanded_url: "http://example.test" }, { expanded_url: "https://example.test/" }],
    }, extended_entities: { media: [{ type: "photo", media_url_https: "https://img.test/a", ext_alt_text: "alt" }] } });
  original.core = { user_results: { result: { rest_id: "99", core: { screen_name: "writer", name: "A" },
    legacy: { screen_name: "old", name: "B" } } } };
  original.quoted_status_result = { result: visible(tweet("7")) };
  original.card = { legacy: { binding_values: [{ key: "title", value: { string_value: "card" } }] } };
  const copy = tweet(original.rest_id, { favorited: undefined, bookmarked: true, retweeted: true });
  copy.core = { user_results: { result: { rest_id: "99", legacy: { screen_name: "old", name: "B" } } } };
  copy.note_tweet = { note_tweet_results: { result: { text: "note body" } } };
  copy.article = { article_results: { result: { title: "article" } } };
  copy.edit_control = { edit_tweet_ids: ["88", original.rest_id] };
  const shell = author => tweet(author, { user_id_str: author, retweeted_status_result: { result: visible(original) } });
  const own = shell("15");
  own.source = original.source = '<a href="https://example.test" rel="nofollow">Client</a>';
  await load("HomeTimeline", { timeline: timeline(own, shell("90"), copy, tweet("4"),
    { __typename: "TweetTombstone", rest_id: "77" }) });
  assert.equal(messages.length, 1);
  const { posts, account, viewer } = messages[0].data;
  assert.equal(account, "15");
  assert.deepEqual(viewer, { id: "15" });
  assert.equal(messages[0].data.viewerHandle, "me");
  assert.equal(posts.length, 5);
  const byId = Object.fromEntries(posts.map(p => [p.id, p]));
  assert.equal(byId["15"].content.retweetOfId, original.rest_id);
  assert.equal(byId["15"].content.client, "Client");
  assert.equal(byId["90"].content, undefined);
  assert.deepEqual(byId["4"], { id: "4", liked: false, bookmarked: false });
  assert.equal(byId["7"].content.text, "body 7");
  assert.deepEqual(byId[original.rest_id], { id: original.rest_id, liked: true, bookmarked: true, reposted: true,
    content: { author: { id: "99", handle: "writer", name: "A" }, text: "note body", textComplete: true,
      createdAt: Date.parse(original.legacy.created_at), quotedId: "7", urls: ["http://example.test", "https://example.test/"],
      media: [{ type: "photo", url: "https://img.test/a", alt: "alt" }], card: { title: "card" },
      articleTitle: "article", editIds: ["88", original.rest_id] } });
});

test("X clones fetch(Request) before consumption and supplies a cached tweet and direct references without flags", async () => {
  const { messages, window, load } = setup();
  const parent = tweet("7", { in_reply_to_status_id_str: "8" });
  parent.quoted_status_result = { result: tweet("9") };
  await load("HomeTimeline", { timeline: timeline(parent, tweet("8")) });
  assert.ok(messages[0].data.posts.every(p => !p.content));
  const input = new Request(url("FavoriteTweet"), { method: "POST", body: JSON.stringify({ variables: { tweet_id: "7" } }) });
  window.response = Promise.resolve(Response.json({ data: { favorite_tweet: "Done" } }));
  const result = window.fetch(input);
  assert.equal(result, window.response);
  assert.equal((await (await result).json()).data.favorite_tweet, "Done");
  await tick();
  const { postId, posts, action } = messages[1].data;
  assert.equal(action, "like");
  assert.equal(postId, "7");
  assert.deepEqual(posts.map(p => p.content.text), ["body 7", "body 9", "body 8"]);
  assert.ok(posts.every(p => !("liked" in p)));
});

test("X limits the page cache to 500 posts and refreshes recently used entries", async () => {
  const { load, post, messages } = setup();
  await load("HomeTimeline", { timeline: timeline(...Array.from({ length: 500 }, (_, i) => tweet(String(i + 1)))) });
  const like = tweet_id => post("FavoriteTweet", { tweet_id }, { favorite_tweet: "Done" });
  like("1");
  await load("HomeTimeline", { timeline: timeline(tweet("501")) });
  like("1");
  like("2");
  assert.equal(messages.at(-2).data.posts[0].id, "1");
  assert.deepEqual(messages.at(-1).data.posts, []);
});

// Mutation names and variables follow twikit/client/gql.py and client.py.
// Folder add/remove acknowledgement keys follow the bird-bookmark-folders operation table.
test("X requires matching acknowledgements for post and folder mutations", () => {
  const { post, messages } = setup();
  const variables = { tweet_id: "999", source_tweet_id: "777", bookmark_collection_id: "32" };
  for (const [op, field] of [["FavoriteTweet", "favorite_tweet"], ["UnfavoriteTweet", "unfavorite_tweet"],
    ["CreateBookmark", "tweet_bookmark_put"], ["DeleteBookmark", "tweet_bookmark_delete"],
    ["bookmarkTweetToFolder", "bookmark_collection_tweet_put"], ["RemoveTweetFromBookmarkFolder", "bookmark_collection_tweet_delete"]]) {
    post(op, variables, { [field]: "Done" });
  }
  const own = tweet("15", { user_id_str: "15", retweeted_status_result: { result: tweet("999") } });
  post("CreateRetweet", variables, { create_retweet: { retweet_results: { result: own } } });
  post("DeleteRetweet", variables, { unretweet: { source_tweet_results: {} } });
  post("CreateTweet", {}, { create_tweet: { tweet_results: { result: tweet("11", { user_id_str: "15" }) } } });
  post("CreateTweet", {}, { create_tweet: { tweet_results: { result: tweet("12", {
    user_id_str: "15", in_reply_to_status_id_str: "11" }) } } });
  post("CreateNoteTweet", {}, { notetweet_create: { tweet_results: { result: tweet("13", {
    user_id_str: "15", quoted_status_id_str: "11" }) } } });
  post("DeleteTweet", variables, { delete_tweet: {} });
  post("createBookmarkFolder", {}, { bookmark_collection_create: { id: "32", name: "Books" } });
  post("EditBookmarkFolder", variables, { bookmark_collection_update: { id: "32", name: "Later" } });
  post("DeleteBookmarkFolder", variables, { bookmark_collection_delete: "Done" });
  assert.deepEqual(messages.map(m => m.data.action), ["like", "unlike", "bookmark", "unbookmark", "folder_add",
    "folder_remove", "repost", "unrepost", "post", "reply", "quote", "delete", "folder_create", "folder_rename", "folder_delete"]);
  assert.equal(messages[4].data.folderId, "32");
  assert.equal(messages[6].data.posts.find(p => p.id === "15").content.retweetOfId, "999");
  assert.equal(messages[7].data.postId, "777");
  assert.equal(messages[13].data.name, "Later");
  post("FavoriteTweet", variables, { wrong: "Done" });
  post("CreateRetweet", {}, { create_retweet: {} });
  assert.deepEqual(messages.slice(-2).map(m => [m.data.evidence, m.data.reason]),
    [["schema_broken", "action_unrecognized"], ["schema_broken", "action_unrecognized"]]);
});

test("X observes form-encoded friendship confirmations and self Following users", async () => {
  const { XHR, messages, load } = setup();
  for (const op of ["create", "destroy"]) {
    const xhr = new XHR();
    xhr.open("POST", "/i/api/1.1/friendships/" + op + ".json");
    xhr.send("other=ignored&user_id=98");
    xhr.finish({ id_str: "98", screen_name: "reader", name: "Reader" });
  }
  assert.deepEqual(messages.map(m => m.data.action), ["follow", "unfollow"]);
  assert.deepEqual(messages[0].data.user, { id: "98", handle: "reader", name: "Reader" });
  const data = ownList(entries(listed({ __typename: "User", rest_id: "97", legacy: { screen_name: "person" } })));
  await load("Following", data, { userId: "97" });
  await load("Following", data, { userId: "15" });
  assert.equal(messages.length, 3);
  assert.equal(messages[2].kind, "people");
  assert.deepEqual(messages[2].data.users, [{ id: "97", handle: "person" }]);
});

test("X keeps list order, cursor and folder identity and accepts empty timelines", async () => {
  const { messages, load } = setup();
  await load("BookmarkFoldersSlice", { viewer: { bookmark_collections_slice: {
    items: [{ id: "99", name: "Folder", media: "private" }] } } });
  const one = tweet("8");
  one.quoted_status_result = { result: tweet("10") };
  await load("BookmarkFolderTimeline", { bookmark_collection_timeline: { timeline: timeline(one, tweet("1")) } },
    { cursor: "next", bookmark_collection_id: "99" });
  await load("Bookmarks", { timeline: timeline(), padding: "a".repeat(3000) });
  for (const userId of ["20", "15"]) for (const op of ["Likes", "UserTweetsAndReplies"])
    await load(op, { user: { result: { __typename: "User", timeline_v2: { timeline: timeline() } } } }, { userId });
  assert.deepEqual(messages[0].data.folders, [{ id: "99", name: "Folder" }]);
  assert.ok(messages.slice(1).every(m => m.kind === "list_read" && Number.isSafeInteger(m.observedAt) && m.observedAt >= m.data.startedAt));
  assert.ok(messages.slice(2).every(m => m.data.posts.length === 0));
  assert.deepEqual(messages[1].data.posts.map(p => p.content.text), ["body 8", "body 10", "body 1"]);
  assert.deepEqual(messages.slice(1).map(m => [m.data.list, m.data.folderId, m.data.firstPage, m.data.postIds]),
    [["folder", "99", false, ["8", "1"]], ["bookmarks", undefined, true, []],
     ["likes", undefined, true, []], ["posts", undefined, true, []]]);
});

test("X keeps the viewer's likes and bookmarks even when the corresponding flag is missing", async () => {
  const { messages, load } = setup();
  const post = tweet("7", { favorited: undefined, bookmarked: undefined });
  post.quoted_status_result = { result: tweet("8") };
  await load("Likes", ownList(timeline(post)), { userId: "15" });
  await load("Bookmarks", { timeline: timeline(post) });
  await load("Likes", ownList(timeline(post)), { userId: "99" });
  assert.deepEqual(messages.map(m => m.kind), ["list_read", "list_read", "page"]);
  for (const { data } of messages.slice(0, 2)) {
    assert.deepEqual(data.postIds, ["7"]);
    assert.deepEqual(data.posts.map(p => p.content?.text), ["body 7", "body 8"]);
  }
  assert.ok(messages[2].data.posts.every(p => !p.content));
});

test("X reads the viewer's profile tabs as posts and reposts, without the pinned post's position", async () => {
  const { messages, load } = setup();
  const own = id => tweet(id, { user_id_str: "15" });
  const posts = timeline(own("30"), own("29"));
  posts.instructions.unshift({ type: "TimelinePinEntry", entry: timeline(own("3")).instructions[0].entries[0] });
  const repost = tweet("28", { user_id_str: "15", retweeted: true, retweeted_status_result: { result: tweet("7", { retweeted: true }) } });
  const profile = (op, timeline, userId = "15") =>
    load(op, { user: { result: { __typename: "User", timeline: { timeline } } } }, { userId });
  await profile("UserOriginalsTimeline", posts);
  await profile("UserRepostsTimeline", timeline(repost));
  await profile("UserOriginalsTimeline", timeline(tweet("40")), "98");
  const lists = messages.filter(m => m.kind === "list_read").map(m => m.data);
  assert.deepEqual(lists.map(l => [l.list, l.postIds]), [["posts", ["30", "29"]], ["reposts", ["28"]]]);
  const pages = lists.map(l => l.posts);
  assert.deepEqual(pages[0].map(p => [p.id, p.content.text]), [["3", "body 3"], ["30", "body 30"], ["29", "body 29"]]);
  assert.deepEqual(pages[1].map(p => [p.id, p.reposted, p.content.text]), [["28", undefined, "body 28"], ["7", true, "body 7"]]);
});

test("X notifications keep only posts that reply to, quote or mention the viewer", async () => {
  const { messages, load } = setup();
  const mentions = { entities: { user_mentions: [{ id_str: "15" }, { id_str: "98" }] } };
  const quote = tweet("33", mentions);
  quote.quoted_status_result = { result: tweet("10", { user_id_str: "15" }) };
  const notifications = timeline(
    tweet("31", { in_reply_to_user_id_str: "15", in_reply_to_status_id_str: "10", ...mentions }),
    tweet("32", { in_reply_to_user_id_str: "98", in_reply_to_status_id_str: "97", ...mentions }),
    quote, tweet("34"), tweet("35", { user_id_str: "15", ...mentions }));
  // Someone liked the viewer's post: the notification only points at that post.
  notifications.instructions[0].entries.push({ content: { itemContent: { __typename: "TimelineNotification",
    rich_message: { text: "private" }, template: { target_objects: [{ tweet_results: { result: tweet("10", { user_id_str: "15" }) } }] } } } });
  await load("NotificationsTimeline", { viewer_v2: { user_results: { result: { __typename: "User",
    notification_timeline: { timeline: notifications } } } } }, { timeline_type: "All", count: 20 });
  assert.equal(messages.length, 1);
  const posts = new Map(messages[0].data.posts.map(p => [p.id, p]));
  assert.deepEqual([...posts].map(([id, p]) => [id, p.inbox, p.content?.text]), [["31", "reply", "body 31"],
    ["32", "mention", "body 32"], ["33", "quote", "body 33"], ["10", undefined, "body 10"],
    ["34", undefined, undefined], ["35", undefined, "body 35"]]);
  assert.ok(!JSON.stringify(messages).includes("private"));
});

test("X viewer identity must match the profile link and in-flight account", async () => {
  const { messages, document, window, load } = setup();
  document.querySelector = () => ({ pathname: "/other" });
  const viewer = id => ({ viewer: { user_results: { result: { rest_id: id, core: { screen_name: "Me" } } } } });
  await load("Viewer", viewer("18"));
  await load("Bookmarks", { timeline: timeline(tweet("1")) });
  assert.deepEqual(messages.map(m => m.data.evidence), ["account_mismatch", "account_mismatch"]);
  document.querySelector = () => ({ pathname: "/me" });
  await load("Viewer", viewer("19"));
  await load("Bookmarks", { timeline: timeline() });
  assert.equal(messages.at(-1).data.account, "19");
  const fresh = setup();
  const loading = fresh.load("HomeTimeline", { timeline: timeline(tweet("11")) });
  fresh.window.__INITIAL_STATE__.session.user_id = "20";
  await loading;
  assert.equal(fresh.messages[0].data.evidence, "account_mismatch");
  // X may delete the startup state after hydration. The value it assigned still identifies the viewer.
  delete fresh.window.__INITIAL_STATE__;
  await fresh.load("Bookmarks", { timeline: timeline() });
  assert.equal(fresh.messages[1].data.account, "20");
  const bare = setup({ state: null });
  await bare.load("Bookmarks", { timeline: timeline() });
  assert.deepEqual(bare.messages[0].data, { evidence: "account_unresolved", operation: "Bookmarks", field: "state_absent_no_twid" });
  bare.document.cookie = "lang=en; twid=u%3D21; ct0=secret";
  await bare.load("Bookmarks", { timeline: timeline() });
  assert.equal(bare.messages[1].data.account, "21");
  const late = setup({ state: null });
  late.window.__INITIAL_STATE__ = { session: { user_id: "22" } };
  await late.load("Bookmarks", { timeline: timeline() });
  assert.equal(late.messages[0].data.account, "22");
  assert.equal(window.__INITIAL_STATE__.session.user_id, "15");
});

test("X diagnostics report changed or unknown operations and visible silent pages without leaking bodies", async () => {
  const { load, messages, timers, window } = setup();
  assert.equal(timers[0].delay, 30000);
  timers[0].callback();
  await load("NewTweetBookmark", { secret: "private" });
  await load("Messages", {});
  await load("UnknownLike", {}, {}, 403);
  await load("UserTweetsAndReplies", { private: "private" }, { userId: "15" }, 429);
  await load("HomeTimeline", { private: "a".repeat(3000) });
  await load("Bookmarks", { timeline: timeline(tweet("9", { favorited: undefined })), padding: "a".repeat(3000) });
  window.response = Promise.resolve(Response.json({ data: { private: "private" } }));
  await window.fetch(url("UnknownLike").replace("x.com", "example.test"));
  await tick();
  assert.deepEqual(messages.filter(m => m.kind === "diagnostic").map(m => m.data.evidence),
    ["hook_silent", "http_error", "schema_broken", "schema_broken"]);
  assert.deepEqual(messages.filter(m => m.data.reason).map(m => m.data.reason), ["schema_mismatch", "schema_mismatch"]);
  assert.equal(messages.find(m => m.data.evidence === "http_error").data.field, "status_429");
  assert.doesNotMatch(JSON.stringify(messages), /private/);
  const login = setup();
  login.location.pathname = "/i/flow/login";
  login.timers[0].callback();
  assert.deepEqual(login.messages, []);
});

test("X bridge ignores the old channel and requires the original observation time", () => {
  const { document, messages } = setup();
  const data = { account: "15", viewer: { id: "15" }, startedAt: 80, list: "likes", firstPage: true, postIds: [], posts: [] };
  for (const [channel, observedAt] of [["v4", 81], ["v5", undefined], ["v5", -1], ["v5", 90]])
    document.dispatchEvent(new CustomEvent("orisumi:x:" + channel, { detail: { kind: "list_read", data, observedAt } }));
  assert.deepEqual(messages, [{ type: "x", kind: "list_read", data, observedAt: 90 }]);
});

test("X bridge rejects oversized text and non-HTTPS links, and drops only an oversized attachment", async () => {
  const { load, messages, document } = setup();
  await load("HomeTimeline", { timeline: timeline(tweet("1"), tweet("2", { favorited: true, full_text: "界".repeat(35000) })) });
  const detail = { observedAt: 110, kind: "page", data: { account: "15", viewer: { id: "15" }, startedAt: 100, posts: [
    { id: "1", liked: true, content: { text: "body", textComplete: true, card: { title: "z".repeat(65536) } } },
  ] } };
  const emit = () => document.dispatchEvent(new CustomEvent("orisumi:x:v5", { detail }));
  emit();
  detail.data.posts[0].content.card = { url: "http://example.test/" };
  emit();
  assert.deepEqual(messages.map(m => [m.data.evidence, m.data.field]), [
    ["delivery_rejected", "text"], [undefined, undefined], ["delivery_rejected", "card"], ["delivery_rejected", "url"],
  ]);
  // Only the oversized attachment is lost. The post itself still arrives.
  assert.deepEqual(messages[1].data.posts, [{ id: "1", liked: true, content: { text: "body", textComplete: true } }]);
  assert.equal(messages[0].data.bytes, 105000);
});

test("X finds folder slices inside the viewer and tolerates absent media captions", async () => {
  const { load, messages } = setup();
  await load("BookmarkFoldersSlice", { viewer: { user_results: { result: {
    __typename: "User", rest_id: "15", bookmark_collections_slice: { items: [{ id: "10", name: "One" }] },
  } } } });
  await load("HomeTimeline", { timeline: timeline(tweet("1", { bookmarked: true, extended_entities: {
    media: [{ media_url_https: "https://img.test/a", type: "photo", ext_alt_text: null }],
  } })) });
  assert.deepEqual(messages.map(m => m.kind), ["folders", "page"]);
});

test("X rejects drift between the sidebar and a previously resolved numeric identity", async () => {
  const { messages, document, load } = setup();
  await load("Bookmarks", { timeline: timeline() });
  document.querySelector = () => ({ pathname: "/other" });
  await load("Bookmarks", { timeline: timeline() });
  assert.equal(messages.at(-1).data.evidence, "account_mismatch");
});

test("X reads the renamed replies query of the viewer's own profile as the posts list", async () => {
  const { load, messages } = setup();
  await load("UserReplies", { user: { result: { __typename: "User", timeline: { timeline: timeline(tweet("31", { user_id_str: "15" })) } } } },
    { userId: "15" });
  await load("UserReplies", { user: { result: { __typename: "User", timeline: { timeline: timeline(tweet("32")) } } } },
    { userId: "99" });
  const lists = messages.filter(m => m.kind === "list_read").map(m => m.data);
  assert.deepEqual(lists.map(l => [l.list, l.postIds]), [["posts", ["31"]]]);
});

test("X reports GraphQL operations, post result types and only the shape of their fields", async () => {
  const { load, schemas, window, messages } = setup();
  const secret = "/private/body";
  await load("Messages", { entities: { users: { 81234: { __typename: "User", name: secret } } } });
  await load("GetPostById", { post_result: { result: tweet("76", { secret }) } });
  window.response = Promise.resolve(Response.json({ data: { timeline: timeline({ __typename: "Placeholder", body: secret }) } }));
  await window.fetch(url("HomeLatestTimeline").replace("x.com/i/api", "api.x.com"));
  await tick();
  await load("HomeTimeline", { timeline: timeline(visible({ ...tweet("77"), extra: { secret } })) });
  assert.deepEqual(schemas.map(s => s.operation), ["Messages", "GetPostById", "HomeLatestTimeline", "HomeTimeline"]);
  assert.deepEqual(schemas.flatMap(s => s.variants.map(v => v.value)),
    ["Messages", "GetPostById", "HomeLatestTimeline", "Placeholder", "HomeTimeline", "TweetWithVisibilityResults", "Tweet"]);
  assert.deepEqual(schemas.at(-1).variants.at(-1).shape.extra, {});
  assert.doesNotMatch(JSON.stringify(schemas), /private|81234|secret|body 77/);
  assert.deepEqual(messages.map(m => m.kind), ["page"]);
});

test("X records action errors without the response body or a success fact", () => {
  const { post, messages } = setup();
  post("FavoriteTweet", { tweet_id: "999" }, { favorite_tweet: "Done" },
    [{ code: 145, message: "private" }, { code: 200, path: "/private" }]);
  assert.deepEqual(messages.map(m => m.data), [{ evidence: "action_failed", operation: "FavoriteTweet", codes: [145, 200] }]);
});

test("X reports observation hook exceptions once and leaves rejected page requests alone", async () => {
  const { window, XHR, messages } = setup();
  window.response = Promise.reject(new Error("network"));
  await assert.rejects(window.fetch(url("Bookmarks")), /network/);
  await tick();
  assert.deepEqual(messages, []);
  window.response = Promise.resolve({ ok: true, clone() { throw new Error("private"); } });
  await window.fetch(url("Bookmarks"));
  await tick();
  const xhr = new XHR();
  xhr.open("GET", url("Bookmarks"));
  xhr.send();
  Object.defineProperty(xhr, "responseText", { get() { throw new Error("private"); } });
  xhr.status = 200;
  xhr.dispatchEvent(new Event("loadend"));
  assert.deepEqual(messages.map(m => m.data), [{ evidence: "schema_broken", operation: "Bookmarks", reason: "hook" }]);
});

test("X unwraps posts behind an interstitial and skips unavailable placeholders", async () => {
  const { load, messages } = setup();
  await load("HomeTimeline", { timeline: timeline({ ...visible(tweet("1")), tweetInterstitial: {} },
    { __typename: "TweetUnavailable" }, tweet("2")) });
  assert.deepEqual(messages.filter(m => m.data.evidence === "schema_broken"), []);
  assert.deepEqual(messages.find(m => m.kind === "page").data.posts.map(p => p.id), ["1", "2"]);
});

test("X reports unreadable responses and broken Tweet records without discarding valid siblings", async () => {
  const { load, window, messages } = setup();
  await load("HomeTimeline", { timeline: timeline(tweet(undefined), tweet("2")) });
  window.response = Promise.resolve(new Response("private"));
  await window.fetch(url("Bookmarks"));
  await tick();
  assert.deepEqual(messages.filter(m => m.kind === "diagnostic").map(m => [m.data.reason, m.data.field]),
    [["schema_mismatch", "rest_id"], ["invalid_json", undefined]]);
  assert.equal(messages.find(m => m.kind === "page").data.posts[0].id, "2");
  assert.doesNotMatch(JSON.stringify(messages), /private/);
});

test("X reports a post whose content moved out of legacy even beside readable ones", async () => {
  const { load, messages } = setup();
  await load("HomeTimeline", { timeline: timeline(tweet("1"), { __typename: "Tweet", rest_id: "2", details: { full_text: "moved" }, counts: {} }) });
  assert.deepEqual(messages.filter(m => m.data.evidence === "schema_broken").map(m => [m.data.operation, m.data.field]), [["HomeTimeline", "legacy"]]);
});

test("X leaves the details of other timeline objects alone", async () => {
  const { load, messages } = setup();
  await load("HomeTimeline", { timeline: timeline(tweet("1")), module: { __typename: "TimelineModule", details: { message: "ok" } } });
  assert.deepEqual(messages.map(m => m.kind), ["page"]);
});

test("X oversized schema and malformed issues leave actions and pages intact", async () => {
  const { post, load, messages, schemas, document } = setup();
  const wide = tweet("1");
  for (let i = 0; i < 1000; i++) wide["extra".repeat(14) + i] = 1;
  post("FavoriteTweet", { tweet_id: "1" }, { favorite_tweet: "Done", wide });
  await load("UserReplies" + "v".repeat(70), timeline(tweet("2")), { userId: "15" });
  for (const extra of [{ issues: [null] }, { schema: { operation: "HomeTimeline", variants: false } }])
    document.dispatchEvent(new CustomEvent("orisumi:x:v5", { detail: { observedAt: 110, kind: "page", data: {
      account: "15", viewer: { id: "15" }, startedAt: 10, posts: [], ...extra,
    } } }));
  assert.deepEqual(messages.filter(m => m.kind !== "diagnostic").map(m => m.data.action ?? m.kind),
    ["like", "list_read", "page", "page"]);
  assert.ok(schemas.every(schema => JSON.stringify(schema).length <= 65536));
  assert.ok(messages.every(m => m.data.evidence !== "delivery_rejected"));
});

test("X filters dynamic keys and reports invalid operations and types without identifiers", async () => {
  const { load, schemas, messages, document, window } = setup();
  await load("81234", {});
  await load("Next.Op-v2", {});
  await load("HomeTimeline", timeline({ __typename: "Result.Item-v2", "a-b.c": 1, "81234": 0, "/private": 0 },
    { __typename: "81234" }, { __typename: null }));
  for (const [operation, value] of [["81234", "Tweet"], ["Feed", "81234"]])
    document.dispatchEvent(new CustomEvent("orisumi:x:v5", { detail: { observedAt: 110, kind: "schema", data: {
      schema: { operation, variants: [{ path: "__typename", value, shape: {} }] },
    } } }));
  assert.doesNotMatch(JSON.stringify([schemas, messages, window[Symbol.for("orisumi.x.seen.v5")]]), /81234|private/);
  assert.deepEqual(schemas.at(-1).variants.at(-1), { path: "__typename", value: "Result.Item-v2", shape: { __typename: "", "a-b.c": 0 } });
  assert.deepEqual(messages.filter(m => m.data.evidence === "schema_broken").map(m => m.data.field), ["operation", "__typename"]);
});

test("X treats explicit null engagement flags as present without writing false", async () => {
  const { load, messages } = setup();
  await load("HomeTimeline", { timeline: timeline(tweet("9", { favorited: null, bookmarked: null })), padding: "x".repeat(3000) });
  assert.deepEqual(messages.map(m => m.kind), ["page"]);
  assert.deepEqual(messages[0].data.posts, [{ id: "9" }]);
});

test("X schema traversal limits do not block acknowledged actions", async () => {
  const { window, messages } = setup();
  const body = '{"data":{"favorite_tweet":"Done","unused":' + "[".repeat(10000) + "0" + "]".repeat(10000) + "}}";
  window.response = Promise.resolve(new Response(body));
  await window.fetch(url("FavoriteTweet", { tweet_id: "77" }));
  await tick();
  assert.deepEqual(messages.map(m => m.data.action), ["like"]);
});

test("X finds replies, quotes and mentions of the viewer in every timeline by author and post ID", async () => {
  const mention = { entities: { user_mentions: [{ id_str: "98", screen_name: "other" }, { id_str: "15", screen_name: "me" }] } };
  const quote = tweet("33");
  quote.quoted_status_result = { result: visible(tweet("10", { user_id_str: "15" })) };
  const quotingMention = tweet("36");
  quotingMention.quoted_status_result = { result: tweet("37", mention) };
  const posts = () => timeline(
    tweet("31", { in_reply_to_user_id_str: "15", in_reply_to_status_id_str: "10", ...mention }), tweet("32", mention), quote,
    tweet("34", { in_reply_to_user_id_str: "98" }), tweet("35", { user_id_str: "15", ...mention }), quotingMention,
    // An ordinary repost repeats the original's text and mentions.
    tweet("38", { ...mention, retweeted_status_result: { result: tweet("39") } }),
    // Neither a handle in the text nor a post without a known author identifies anyone.
    tweet("40", { full_text: "@me hello", entities: { user_mentions: [{ screen_name: "me" }] } }),
    tweet("41", { user_id_str: undefined, ...mention }));
  for (const [op, variables] of [["TweetDetail", { focalTweetId: "10" }], ["SearchTimeline", {}], ["HomeTimeline", {}],
    ["UserTweetsAndReplies", { userId: "99" }], ["UserOriginalsTimeline", { userId: "99" }]]) {
    const { messages, load } = setup();
    await load(op, { any: { timeline: posts() } }, variables);
    assert.deepEqual(messages.map(m => m.kind), ["page"], op);
    const found = Object.fromEntries(messages[0].data.posts.filter(p => p.inbox).map(p => [p.id, p]));
    assert.deepEqual(Object.entries(found).map(([id, p]) => [id, p.inbox]),
      [["31", "reply"], ["32", "mention"], ["33", "quote"], ["37", "mention"]], op);
    assert.equal(found["31"].content.inReplyToId, "10");
    assert.equal(found["31"].content.inReplyToUserId, "15");
    assert.deepEqual(found["32"].content.mentions, [{ id: "98", handle: "other" }, { id: "15", handle: "me" }]);
  }
});

test("X links replies and quotes to the viewer's posts seen earlier when the response carries only their IDs", async () => {
  const { messages, load } = setup();
  await load("HomeTimeline", { timeline: timeline(tweet("10", { user_id_str: "15" })) });
  await load("SearchTimeline", { timeline: timeline(tweet("31", { in_reply_to_status_id_str: "10" }),
    tweet("32", { quoted_status_id_str: "10" }), tweet("33", { quoted_status_id_str: "11" })) });
  assert.deepEqual(messages[1].data.posts.filter(p => p.inbox).map(p => [p.id, p.inbox]), [["31", "reply"], ["32", "quote"]]);
});

test("X keeps a quote candidate for host verification after a fresh navigation", async () => {
  const { messages, load, location } = setup();
  location.pathname = "/me/status/10/quotes";
  await load("SearchTimeline", { timeline: timeline(tweet("32", { quoted_status_id_str: "10" }),
    tweet("33", { quoted_status_id_str: "11" })) });
  assert.equal(messages[0].data.posts[0].content.quotedId, "10");
  assert.equal(messages[0].data.posts[0].inbox, undefined);
  assert.equal(messages[0].data.posts[1].content, undefined);
});

test("X ignores inherited mentions hidden by the reply header but keeps explicit mentions", async () => {
  const { messages, load } = setup();
  const reply = (offset) => ({ in_reply_to_user_id_str: "88", display_text_range: [7, 22],
    entities: { user_mentions: [{ id_str: "15", screen_name: "me", indices: [offset, offset + 3] }] } });
  await load("TweetDetail", { timeline: timeline(tweet("20", reply(3)), tweet("21", reply(11))) }, { focalTweetId: "10" });
  assert.deepEqual(messages[0].data.posts.filter(p => p.inbox).map(p => p.id), ["21"]);
});

test("X names the post of recognized detail and quote pages, even when they hold nothing to record", async () => {
  const { messages, load, location } = setup();
  await load("TweetDetail", { threaded_conversation_with_injections_v2: timeline(tweet("10", { user_id_str: "15" })) }, { focalTweetId: "10" });
  await load("TweetDetail", { threaded_conversation_with_injections_v2: timeline() }, { focalTweetId: "11", cursor: "next" });
  await load("TweetDetail", { moved: {} }, { focalTweetId: "12" });
  await load("HomeTimeline", { timeline: timeline(tweet("10", { user_id_str: "15" })) }, { focalTweetId: "10" });
  const pages = () => messages.splice(0).map(m => [m.kind, m.data.detailId ?? m.data.quoteId, m.data.firstPage, m.data.end]);
  assert.deepEqual(pages(), [["page", "10", true, undefined], ["page", "11", false, true], ["page", undefined, undefined, undefined]]);
  // Folded replies are still to load.
  await load("TweetDetail", { any: entries(cursor("more", "ShowMoreThreads"), cursor("next")) }, { focalTweetId: "10", cursor: "next" });
  assert.deepEqual(pages(), [["page", "10", false, undefined]]);
  const search = (data, variables) => load("SearchTimeline", { search_by_raw_query: { search_timeline: { timeline: data } } }, variables);
  await search(timeline(tweet("5")), {});
  location.pathname = "/me/status/10/quotes";
  const loading = search(timeline(), {});
  // The page may move on before its response arrives.
  location.pathname = "/home";
  await loading;
  location.pathname = "/me/status/10/quotes";
  await search(entries(...timeline(tweet("5")).instructions[0].entries, cursor("next")), { cursor: "a" });
  await search({ moved: {} }, {});
  await load("HomeTimeline", { timeline: timeline() });
  assert.deepEqual(pages(), [["page", undefined, undefined, undefined], ["page", "10", true, true], ["page", "10", false, undefined]]);
});

test("X reads people lists from their own entries and leaves out ads and recommendations", async () => {
  const { messages, load } = setup();
  const suggested = { entryId: "who-to-follow-1", content: { entryType: "TimelineTimelineModule", items: [
    { entryId: "who-to-follow-1-user-70", item: { itemContent: listed(person("70")).content.itemContent } }] } };
  const names = () => entries(listed(person("61", { affiliate: person("71") })), listed(person("62"), { promotedMetadata: {} }),
    listed({ __typename: "UserUnavailable" }), listed(undefined), suggested, listed(person("63")), listed(person("61")),
    cursor("9|top", "Top"), cursor("9|next"));
  for (const [op, list] of [["Followers", "followers"], ["BlueVerifiedFollowers", "verified_followers"], ["Following", "following"]]) {
    await load(op, ownList(names()), { userId: "99" });
    await load(op, ownList(names()), { userId: "15" });
    await load(op, ownList(entries(cursor("0|end"))), { userId: "15", cursor: "9|next" });
    const [first, last, ...rest] = messages.splice(0);
    assert.deepEqual([first, last].map(m => [m.kind, m.data.list, m.data.postId, m.data.firstPage, m.data.end, m.data.users.map(u => u.id)]),
      [["people", list, undefined, true, undefined, ["61", "63"]], ["people", list, undefined, false, true, []]]);
    assert.deepEqual(rest, []);
  }
  // The author of the post is known from an earlier page. Lists of other people's posts are dropped.
  await load("HomeTimeline", { timeline: timeline(tweet("10", { user_id_str: "15" }), tweet("20")) });
  messages.length = 0;
  for (const [op, key, list] of [["Favoriters", "favoriters_timeline", "likers"], ["Retweeters", "retweeters_timeline", "retweeters"]]) {
    for (const tweetId of ["10", "20", "30"]) await load(op, { [key]: { timeline: names() } }, { tweetId });
    const read = messages.splice(0);
    assert.deepEqual(read.map(m => [m.kind, m.data.list, m.data.postId, m.data.users.map(u => u.id)]),
      [["people", list, "10", ["61", "63"]], ["people", list, "30", ["61", "63"]]]);
  }
});

test("X reports people lists it cannot read instead of recording an empty one", async () => {
  const { messages, load } = setup();
  const own = { userId: "15" };
  await load("Followers", { user: { result: { moved: [] } } }, own);
  await load("Followers", ownList({ instructions: [{ type: "TimelineAddEntries", rows: [] }] }), own);
  await load("Followers", ownList(entries({ entryId: "user-61", content: { person: person("61") } })), own);
  await load("Followers", ownList(entries({ entryId: "group-1", content: { items: [{ item: listed(person("61")).content }] } })), own);
  await load("Followers", ownList(entries(listed(person("61")), listed(person(undefined)), listed({ __typename: "Person" }))), own);
  await load("Favoriters", { favoriters_timeline: { timeline: entries() } }, {});
  const issues = messages.filter(m => m.kind === "diagnostic").map(m => [m.data.reason, m.data.field]);
  assert.deepEqual(issues, ["instructions", "entries", "user_results", "user_results", "rest_id", "user_results", "tweetId"]
    .map(field => ["schema_mismatch", field]));
  assert.deepEqual(messages.filter(m => m.kind === "people").map(m => m.data.users.map(u => u.id)), [["61"]]);
});

test("X marks the end of a list only on an explicit signal", async () => {
  const { messages, window, load } = setup();
  const post = timeline(tweet("8")).instructions[0].entries[0];
  const ends = async (data, op = "Bookmarks", variables = {}) => {
    await load(op, data, variables);
    return messages.findLast(m => m.kind === "list_read").data.end;
  };
  const stop = direction => ({ instructions: [...entries(post, cursor("next")).instructions, { type: "TimelineTerminateTimeline", direction }] });
  assert.equal(await ends({ timeline: entries(post, cursor("next")) }), undefined);
  assert.equal(await ends({ timeline: entries(post) }), undefined);
  assert.equal(await ends({ timeline: { instructions: [] } }), undefined);
  assert.equal(await ends({ timeline: entries({ entryId: "tombstone-1", content: { itemContent: {} } }, cursor("next")) }), undefined);
  assert.equal(await ends({ timeline: entries(post, cursor("0", "Top")) }), undefined);
  assert.equal(await ends({ timeline: stop("Top") }), undefined);
  for (const data of [entries(), entries(cursor("a", "Top"), cursor("next")), entries(post, cursor("0")), entries(post, cursor("0|123")),
    stop("Bottom"), stop("TopAndBottom")]) assert.equal(await ends({ timeline: data }), true);
  assert.equal(await ends(ownList(entries(cursor("next"))), "Likes", { userId: "15" }), true);
  // A failed read can also come back with an empty timeline.
  window.response = Promise.resolve(Response.json({ data: { timeline: entries(cursor("next")) }, errors: [{ code: 131 }] }));
  await window.fetch(url("Bookmarks"));
  await tick();
  assert.equal(messages.at(-1).kind, "list_read");
  assert.equal(messages.at(-1).data.end, undefined);
  assert.equal(messages.at(-1).data.partial, true);
});

test("X reads profiles from both user shapes and leaves missing or invalid values out", async () => {
  const { messages, load } = setup();
  await load("Followers", ownList(entries(
    listed(person("61", { avatar: { image_url: "https://img.test/61" }, profile_bio: { description: "" },
      relationship_counts: { followers: 5, following: 0 }, tweet_counts: { tweets: 7, media_tweets: 2 },
      action_counts: { favorites_count: 3 }, relationship_perspectives: { following: false, followed_by: true } })),
    listed({ __typename: "User", rest_id: "62", legacy: { screen_name: "old", profile_image_url_https: "https://img.test/62",
      description: "bio", followers_count: 1, friends_count: 2, statuses_count: 3, favourites_count: 4, media_count: 5,
      listed_count: 6, following: true, followed_by: false } }),
    listed(person("63", { avatar: { image_url: "http://img.test/63" }, legacy: { followers_count: -1, friends_count: 1.5,
      statuses_count: "3", listed_count: null, following: "yes" } })))), { userId: "15" });
  assert.deepEqual(messages[0].data.users, [
    { id: "61", handle: "u61", avatarUrl: "https://img.test/61", bio: "", followers: 5, following: 0, posts: 7, likes: 3, media: 2,
      viewerFollows: false, followsViewer: true },
    { id: "62", handle: "old", avatarUrl: "https://img.test/62", bio: "bio", followers: 1, following: 2, posts: 3, likes: 4, media: 5,
      listed: 6, viewerFollows: true, followsViewer: false },
    { id: "63", handle: "u63" },
  ]);
});

test("An article opened on its own can supply just its body without engagement flags", async () => {
  const { location, load, messages } = setup();
  location.pathname = "/i/status/20";
  const article = { article_results: { result: { title: "title", plain_text: "body" } } };
  await load("TweetDetail", { timeline: timeline({ ...tweet("20"), article }, { ...tweet("21"), article }) },
    { focalTweetId: "20" });
  const [target, unrelated] = messages.at(-1).data.posts;
  assert.equal(target.articleText, "body");
  assert.equal(target.content, undefined);
  assert.equal(unrelated.articleText, undefined);
  article.article_results.result.plain_text = "  ";
  await load("TweetDetail", { timeline: timeline({ ...tweet("20"), article }) }, { focalTweetId: "20" });
  assert.equal(messages.at(-1).data.posts[0].articleText, undefined);
});

test("X reads article bodies, reply targets, video details and the viewer's own counts", async () => {
  const { messages, load } = setup();
  const counts = { favorite_count: 4, retweet_count: 0, reply_count: 2, quote_count: 1, bookmark_count: null };
  const article = result => ({ article: { article_results: { result: { title: "title", ...result } } } });
  const own = { ...tweet("10", { user_id_str: "15", ...counts, extended_entities: { media: [
    { type: "video", media_url_https: "https://img.test/a", media_key: "13_1", video_info: { duration_millis: 1500, variants: [
      { url: "https://video.test/a.mp4", content_type: "video/mp4", bitrate: 832000 },
      { url: "https://video.test/a.m3u8", content_type: "application/x-mpegURL" }, { url: "http://video.test/a.mp4" }] } },
    { type: "photo", media_url_https: "https://img.test/b" }] } }), views: { count: "120", state: "EnabledWithCount" },
    ...article({ plain_text: "plain body" }) };
  const other = { ...tweet("20", { favorited: true, ...counts }), views: { count: "9" }, ...article({ content_state: { blocks: [
    { type: "unstyled", text: "one" }, { type: "atomic", text: " " }, { type: "header-two", text: "two" }] } }) };
  const repost = tweet("30", { user_id_str: "15", ...counts, retweeted_status_result: { result: other } });
  await load("HomeTimeline", { timeline: timeline(own, other, repost, { ...tweet("11", { user_id_str: "15" }), views: { state: "Enabled" } }) });
  const posts = Object.fromEntries(messages[0].data.posts.map(p => [p.id, p.content]));
  assert.deepEqual(posts["10"].metrics, { likes: 4, reposts: 0, replies: 2, quotes: 1, views: 120 });
  assert.equal(posts["10"].articleText, "plain body");
  assert.deepEqual(posts["10"].media, [{ type: "video", url: "https://img.test/a", key: "13_1", durationMs: 1500, variants: [
    { url: "https://video.test/a.mp4", contentType: "video/mp4", bitrate: 832000 },
    { url: "https://video.test/a.m3u8", contentType: "application/x-mpegURL" }] }, { type: "photo", url: "https://img.test/b" }]);
  assert.equal(posts["20"].articleText, "one\ntwo");
  for (const id of ["11", "20", "30"]) assert.equal(posts[id].metrics, undefined);
});

test("X sends counts and profiles only from the response that carried them", async () => {
  const { messages, load, post } = setup({ state: { session: { user_id: "15" }, entities: { users: { entities: {
    15: { screen_name: "me", name: "Me", followers_count: 1, description: "old" } } } } } });
  const own = tweet("10", { user_id_str: "15", favorite_count: 4 });
  own.core = { user_results: { result: person("15", { legacy: { followers_count: 8 } }) } };
  own.article = { article_results: { result: { plain_text: "body" } } };
  await load("HomeTimeline", { timeline: timeline(own) });
  assert.deepEqual(messages[0].data.viewer, { id: "15" });
  assert.equal(messages[0].data.viewerHandle, "me");
  assert.equal(messages[0].data.posts[0].content.author.followers, 8);
  // A later page without the article body does not erase it from the cache.
  await load("HomeTimeline", { timeline: timeline({ ...own, article: undefined }) });
  post("CreateBookmark", { tweet_id: "10" }, { tweet_bookmark_put: "Done" });
  const cached = messages.at(-1).data.posts[0].content;
  assert.equal(cached.articleText, "body");
  assert.equal(cached.metrics, undefined);
  assert.deepEqual(cached.author, { id: "15" });
  await load("Viewer", { viewer: { user_results: { result: person("15", { core: { screen_name: "me" }, legacy: { followers_count: 9 } }) } } });
  assert.deepEqual(messages.at(-1).data.viewer, { id: "15", handle: "me", followers: 9 });
  await load("HomeTimeline", { timeline: timeline(own) });
  assert.deepEqual(messages.at(-1).data.viewer, { id: "15" });
  assert.equal(messages.at(-1).data.viewerHandle, "me");
});

test("X bookmarking an earlier post cannot replay its author's previous profile", async () => {
  const { messages, load, post } = setup();
  for (const [id, handle, name] of [["10", "before", "Old"], ["11", "after", "New"]]) {
    const item = tweet(id, { favorited: true });
    item.core = { user_results: { result: person("99", { core: { screen_name: handle, name } }) } };
    await load("HomeTimeline", { timeline: timeline(item) });
    assert.deepEqual(messages.at(-1).data.posts[0].content.author, { id: "99", handle, name });
  }
  post("CreateBookmark", { tweet_id: "10" }, { tweet_bookmark_put: "Done" });
  assert.deepEqual(messages.at(-1).data.posts[0].content.author, { id: "99" });
});

test("X uses remembered handles for navigation without repeating the viewer profile", async () => {
  const { messages, load, document } = setup({ state: { session: { user_id: "15" }, entities: { users: { entities: {
    15: { screen_name: "before", name: "Old" } } } } } });
  document.querySelector = () => null;
  const home = () => load("HomeTimeline", { timeline: timeline(tweet("10")) });
  await home();
  assert.deepEqual(messages.at(-1).data.viewer, { id: "15" });
  assert.equal(messages.at(-1).data.viewerHandle, "before");
  await load("Viewer", { viewer: { user_results: { result: person("15", { core: { screen_name: "after", name: "New" } }) } } });
  assert.deepEqual(messages.at(-1).data.viewer, { id: "15", handle: "after", name: "New" });
  await home();
  assert.deepEqual(messages.at(-1).data.viewer, { id: "15" });
  assert.equal(messages.at(-1).data.viewerHandle, "after");
  document.querySelector = () => ({ pathname: "/after" });
  await load("ViewerV2", { viewer_v2: { user_results: { result: { rest_id: "15" } } } });
  assert.deepEqual(messages.at(-1).data.viewer, { id: "15" });
  assert.equal(messages.at(-1).data.viewerHandle, "after");
});

test("X leaves the follow state out of a follow confirmation, which X may answer before applying it", () => {
  const { XHR, messages } = setup();
  const xhr = new XHR();
  xhr.open("POST", "/i/api/1.1/friendships/create.json");
  xhr.send("user_id=98");
  xhr.finish({ id_str: "98", screen_name: "reader", followers_count: 3, following: false, followed_by: true });
  assert.deepEqual(messages[0].data.user, { id: "98", handle: "reader", followers: 3, followsViewer: true });
});

test("X keeps a page whose article is too large or whose links and handles are unusual", async () => {
  const { messages, load } = setup();
  const large = tweet("10", { favorited: true, entities: { urls: [{ expanded_url: "http://plain.test/" }, { expanded_url: "https://" },
    { expanded_url: "javascript:alert(1)" }], user_mentions: [{ id_str: "98", screen_name: "a handle" }] } });
  large.article = { article_results: { result: { title: "title", plain_text: "界".repeat(35000) } } };
  await load("HomeTimeline", { timeline: timeline(large, tweet("11", { favorited: true })) });
  const [page, dropped] = messages;
  assert.deepEqual(page.data.posts.map(p => p.id), ["10", "11"]);
  assert.equal(page.data.posts[0].content.articleTitle, "title");
  assert.equal(page.data.posts[0].content.articleText, undefined);
  assert.equal(page.data.posts[0].articleTooLarge, true);
  assert.deepEqual(page.data.posts[0].content.urls, ["http://plain.test/"]);
  assert.deepEqual(page.data.posts[0].content.mentions, [{ id: "98" }]);
  assert.deepEqual([dropped.data.evidence, dropped.data.field, dropped.data.bytes], ["delivery_rejected", "articleText", 105000]);
  assert.equal(messages.length, 2);
});

test("X bridge projects forged people, profiles and content to the declared fields", () => {
  const { messages, document } = setup();
  const emit = (kind, data) => {
    document.dispatchEvent(new CustomEvent("orisumi:x:v5", { detail: { observedAt: 110, kind, data: {
      account: "15", viewer: { id: "15" }, startedAt: 100, ...data } } }));
    return messages.splice(0).map(m => m.kind === "diagnostic" ? m.data.field : m.data);
  };
  const people = { list: "likers", postId: "10", firstPage: true, users: [{ id: "61", secret: "x" }] };
  assert.deepEqual(emit("people", { ...people, secret: "x" })[0].users, [{ id: "61" }]);
  for (const [change, field] of [[{ postId: undefined }, "postId"], [{ list: "followers" }, "postId"], [{ list: "blocked" }, "list"],
    [{ users: undefined }, "users"], [{ users: [{ id: "x" }] }, "id"], [{ firstPage: 1 }, "firstPage"], [{ end: "yes" }, "end"],
    [{ users: [{ id: "61", followers: -1 }] }, "followers"], [{ users: [{ id: "61", avatarUrl: "http://img.test/" }] }, "avatarUrl"],
    [{ users: [{ id: "61", viewerFollows: 1 }] }, "viewerFollows"]])
    assert.deepEqual(emit("people", { ...people, ...change }), [field]);
  const page = content => emit("page", { posts: [{ id: "10", content: { text: "body", textComplete: true, ...content } }] });
  assert.deepEqual(page({ metrics: { likes: 1, secret: 2 }, mentions: [{ id: "98", name: "x" }] })[0].posts[0].content,
    { text: "body", textComplete: true, metrics: { likes: 1 }, mentions: [{ id: "98" }] });
  for (const [content, field] of [[{ metrics: { views: "1" } }, "views"], [{ mentions: [{ handle: "me" }] }, "id"],
    [{ urls: ["file:///etc/hosts"] }, "urls"], [{ media: [{ url: "http://img.test/" }] }, "url"],
    [{ media: [{ url: "https://img.test/", variants: [{ url: "http://video.test/" }] }] }, "url"], [{ inReplyToUserId: "me" }, "inReplyToUserId"]])
    assert.deepEqual(page(content), [field]);
  for (const [change, field] of [[{ detailId: "ten" }, "detailId"], [{ quoteId: 10 }, "quoteId"], [{ firstPage: 1 }, "firstPage"], [{ end: 1 }, "end"]])
    assert.deepEqual(emit("page", { posts: [], ...change }), [field]);
});

test("X reads the account profile itself, not unrelated profile lookups", async () => {
  const { messages, load } = setup();
  const lookup = id => ({ user: { result: person(id, { legacy: { followers_count: 14 } }) } });
  await load("UserByScreenName", lookup("13"));
  await load("UserByScreenName", lookup("15"));
  assert.deepEqual(messages.map(m => [m.kind, m.data.viewer.id, m.data.viewer.followers]), [["page", "15", 14]]);
});
