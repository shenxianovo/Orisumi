import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import test from "node:test";
import { runInNewContext } from "node:vm";

const script = await readFile(new URL("../bin/test-extension/bilibili-facts.js", import.meta.url), "utf8");
const create = runInNewContext(script + "\nbilibiliFacts");
const privateValue = "discard-me";
const aid = "45", media_key = "av:45", bvid = "BV1xx411c7mD";
const viewer = "17";
const root = "18014398509481983", parent = "18014398509481985", own = "18014398509481987";

function setup() {
  const videos = [];
  const facts = create({ detail: (view, initial) => videos.push([view.aid, initial]) });
  function project(name, params, data) {
    const value = facts.project(name, params, data, viewer);
    if (value === undefined) return;
    const json = JSON.stringify(value);
    assert.ok(!json.includes(privateValue), name + " leaked a sensitive or unrelated field");
    return JSON.parse(json);
  }
  return { project, videos, facts };
}

test("Bilibili projects View and tags only for related videos, including details arriving late", () => {
  const { project, videos, facts } = setup();
  const details = { View: { aid: 45, bvid, title: "Clip", desc: "Body", owner: { mid: 99, name: "Up", face: privateValue },
    pages: [{ page: 1, cid: 200, part: "One", duration: 3 }], tname: "Music", duration: 3, pubdate: 200, videos: 1 },
    Tags: [{ tag_name: "tag", content: privateValue }], Related: [{ aid: 46, title: privateValue }] };
  const detail = () => project("x.web-interface.wbi.view.detail", { bvid }, details);
  assert.deepEqual(detail(), {});
  assert.deepEqual(videos, [[45, false]]);
  const relation = () => project("x.web-interface.archive.relation", { aid },
    { like: false, favorite: 1, coin: 2, attention: false, season_fav: privateValue });
  const seen = relation();
  assert.deepEqual(seen.media, [{ media_key, title: "Clip", description: "Body", author_id: "99", category: "Music",
    bvid, duration_ms: 3000, published_at: 200000, part_count: 1, tags: ["tag"] }]);
  assert.deepEqual(seen.parts, [{ media_key, cid: "200", page: 1, title: "One", duration_ms: 3000 }]);
  assert.deepEqual(seen.users, [{ mid: "99", name: "Up" }]);
  assert.deepEqual(seen.engagements, [{ media_key, liked: false, favorited: true, coins: 2 }]);
  assert.deepEqual(seen.follows, [{ target: "mid:99", present: false }]);
  facts.clear();
  assert.equal(relation().follows, undefined);
  assert.deepEqual(detail().media, seen.media);
});

test("Bilibili like, coin and triple describe only successful changes and use the response for triple counts", () => {
  const { project } = setup();
  for (const [like, action] of [["1", "like"], ["2", "unlike"]]) {
    const row = project("x.web-interface.archive.like", { aid, like }, null);
    assert.deepEqual(row.actions, [{ action, media_key }]);
    assert.deepEqual(row.engagements, [{ media_key, liked: like === "1" }]);
  }
  assert.throws(() => project("x.web-interface.archive.like", { aid, like: "3" }, null), { field: "like" });
  const coin = like => project("x.web-interface.coin.add", { aid, multiply: "2", select_like: "1" }, { like });
  assert.deepEqual(coin(true).actions, [{ action: "coin", media_key, coins: 2 }]);
  assert.deepEqual(coin(true).engagements, [{ media_key, coin_delta: 2, liked: true }]);
  assert.deepEqual(coin(false).engagements, [{ media_key, coin_delta: 2 }]);
  assert.throws(() => project("x.web-interface.coin.add", { aid }, { like: false }), { field: "multiply" });
  const triple = (like, coin, fav, multiply) =>
    project("x.web-interface.archive.like.triple", { aid }, { like, coin, fav, multiply });
  const all = triple(true, true, true, 1);
  assert.deepEqual(all.actions, [
    { action: "like", media_key }, { action: "coin", media_key, coins: 1 }, { action: "favorite", media_key },
  ]);
  assert.deepEqual(all.engagements, [{ media_key, coin_delta: 1, liked: true, favorited: true }]);
  const favorite = triple(false, false, true, 0);
  assert.deepEqual(favorite.actions, [{ action: "favorite", media_key }]);
  assert.deepEqual(favorite.engagements, [{ media_key, favorited: true }]);
  assert.deepEqual(triple(true, false, false, 2).actions, [{ action: "like", media_key }]);
  assert.deepEqual(triple(false, true, false, 2).actions, [{ action: "coin", media_key, coins: 2 }]);
  assert.deepEqual(triple(false, false, false, 0), {});
  assert.throws(() => triple(false, false, 1, 0), { field: "fav" });
});

test("Bilibili one favorite operation expands per folder and removal alone cannot clear global favorite", () => {
  const { project } = setup();
  const deal = (add_media_ids, del_media_ids) =>
    project("x.v3.fav.resource.deal", { rid: aid, type: "2", add_media_ids, del_media_ids }, null);
  const row = deal("11,22", "33");
  assert.deepEqual(row.actions, [
    { action: "favorite", media_key, folder_id: "11" }, { action: "favorite", media_key, folder_id: "22" },
    { action: "unfavorite", media_key, folder_id: "33" },
  ]);
  assert.deepEqual(row.items, [
    { media_key, folder_id: "11", present: true }, { media_key, folder_id: "22", present: true },
    { media_key, folder_id: "33", present: false },
  ]);
  assert.deepEqual(row.engagements, [{ media_key, favorited: true }]);
  assert.equal(deal("", "33").engagements, undefined);
  assert.throws(() => deal("", ""), { field: "add_media_ids" });
});

test("Bilibili follows distinguish uploaders and series and discard unrelated relation actions", () => {
  const { project } = setup();
  for (const following of [true, false]) {
    const name = following ? "follow" : "unfollow";
    const up = project("x.relation.modify", { act: following ? "1" : "2", fid: "88" }, undefined);
    assert.deepEqual(up.actions, [{ action: name, target: "mid:88" }]);
    assert.deepEqual(up.follows, [{ target: "mid:88", present: following }]);
    const season = project(following ? "pgc.web.follow.add" : "pgc.web.follow.del", { season_id: "88" }, {});
    assert.deepEqual(season.actions, [{ action: name + "_season", target: "pgc:88" }]);
    assert.deepEqual(season.follows, [{ target: "pgc:88", present: following }]);
  }
  assert.equal(project("x.relation.modify", { act: "3", fid: "88" }, null), undefined);
  assert.throws(() => project("x.relation.modify", { act: "1" }, null), { field: "fid" });
});

test("Bilibili history filters live and preserves source times, object identity and finished state", () => {
  const { project } = setup();
  const history = "x.web-interface.history.cursor";
  const data = { list: [
    { history: { oid: 1, business: "live" }, title: privateValue, view_at: 330 },
    { history: { oid: 45, business: "archive", cid: 200, bvid, part: "One", page: 1, dt: 2 },
      author_mid: 9, author_name: "Up", title: "Clip", view_at: 320, progress: 10, duration: 400 },
    { history: { oid: 46, business: "pgc", epid: 123 }, view_at: 320, progress: -1 },
    { history: { oid: 47, business: "article" }, view_at: 300 },
  ] };
  const row = project(history, {}, data);
  assert.deepEqual([row.list, row.firstPage, row.historyEnd], ["history", true, false]);
  assert.deepEqual(row.keys, ["archive:45", "pgc:46", "article:47"]);
  assert.deepEqual(row.history, [
    { oid: "45", business: "archive", media_key, cid: "200", page: 1, viewed_at: 320000,
      progress_ms: 10000, finished: false, device_type: 2 },
    { oid: "46", business: "pgc", media_key: "ep:123", viewed_at: 320000, finished: true },
    { oid: "47", business: "article", media_key: "cv:47", viewed_at: 300000 },
  ]);
  assert.deepEqual(row.parts, [{ cid: "200", media_key, page: 1, title: "One" }]);
  assert.deepEqual(row.media[0], { media_key, title: "Clip", author_id: "9", bvid, duration_ms: 400000 });
  assert.deepEqual(row.users, [{ mid: "9", name: "Up" }]);
  assert.deepEqual(project(history, { max: "47", view_at: "300" }, { list: [] }),
    { list: "history", firstPage: false, keys: [], history: [], historyEnd: true });
});

test("Bilibili verifies favorite ownership before projecting folder membership and source times", () => {
  const { project } = setup();
  const folders = "x.v3.fav.folder.created.list-all", items = "x.v3.fav.resource.list";
  const folder = { id: 15, mid: 17, title: "Music", attr: 1, is_default: true, media_count: 2 };
  const listing = { info: folder, medias: [
    { type: 2, id: 45, upper: { mid: 9, name: "Up", face: privateValue }, title: "Clip", fav_time: 11 },
    { type: 99, id: 8, title: "Link", fav_time: 12 },
  ] };
  assert.equal(project(folders, { up_mid: "66" }, { list: [folder] }), undefined);
  assert.equal(project(folders, { up_mid: viewer }, { list: [folder, { ...folder, mid: 66 }] }), undefined);
  assert.equal(project(items, {}, { ...listing, info: { ...folder, mid: 66 } }), undefined);
  assert.equal(project(items, { media_id: "0" }, null), undefined);
  const own = project(folders, { up_mid: viewer }, { list: [folder] });
  assert.deepEqual(own.folders, [{ folder_id: "15", name: "Music", private: true, default: true, media_count: 2 }]);
  const row = project(items, { media_id: "15", pn: "2" }, listing);
  assert.deepEqual([row.list, row.folderId, row.firstPage, row.keys], ["folder", "15", false, ["av:45", "fav99:8"]]);
  assert.deepEqual(row.items, [
    { folder_id: "15", media_key, present: true, favorited_at: 11000 },
    { folder_id: "15", media_key: "fav99:8", present: true, favorited_at: 12000 },
  ]);
  assert.deepEqual(row.users, [{ mid: "9", name: "Up" }]);
  assert.deepEqual(row.engagements, [{ media_key, favorited: true }, { media_key: "fav99:8", favorited: true }]);
});

test("Bilibili space lists require the viewer and separate invisible, empty and positive evidence", () => {
  const { project } = setup();
  const likes = "x.space.like.video", coins = "x.space.coin.video";
  const follow = "x.relation.followings", seasons = "x.space.bangumi.follow.list";
  for (const endpoint of [likes, coins, follow, seasons]) {
    assert.equal(project(endpoint, { vmid: "66" }, { list: [privateValue] }), undefined);
    assert.equal(project(endpoint, { vmid: viewer, up_mid: "66" }, { list: [privateValue] }), undefined);
    assert.throws(() => project(endpoint, {}, { list: [] }), { field: "vmid" });
  }
  const p = { vmid: viewer };
  const videos = [{ aid: 45, title: "Video", owner: { mid: 88, name: "Up" }, duration: 20 }];
  assert.deepEqual(project(likes, p, null), { list: "likes", firstPage: true, keys: [], invisible: true });
  assert.deepEqual(project(likes, p, []), { list: "likes", firstPage: true, keys: [] });
  assert.deepEqual(project(likes, p, videos).engagements, [{ media_key, liked: true }]);
  const coin = project(coins, p, [{ ...videos[0], coins: 2, time: 30 }]);
  assert.deepEqual([coin.keys, coin.engagements, coin.media[0].title],
    [[media_key], [{ media_key, coins: 2, coined_at: 30000 }], "Video"]);
  const users = project(follow, p, { list: [{ mid: 88, uname: "Up", mtime: 22, attribute: 6, sign: privateValue }] });
  assert.deepEqual(users.follows, [{ target: "mid:88", present: true, followed_at: 22000 }]);
  assert.deepEqual(users.users, [{ mid: "88", name: "Up" }]);
  const series = project(seasons, { mid: viewer }, { list: [{ season_id: 33, title: "Show" }] });
  assert.deepEqual(series.media, [{ media_key: "pgc:33", season_id: "33", title: "Show" }]);
  assert.deepEqual(series.follows, [{ target: "pgc:33", present: true }]);
});

test("Bilibili caches discussion pages in memory and exports only the directly replied-to parent plus own comment", () => {
  const { project } = setup();
  const p = { oid: aid, type: "1" };
  const reply = (rpid_str, message) => ({ rpid_str, rpid: Number(rpid_str), root_str: root, parent_str: root,
    mid: 77, member: { uname: "Author", level_info: privateValue }, content: { message, device: privateValue },
    reply_control: { location: privateValue }, ctime: 20 });
  const thread = reply(root, privateValue);
  assert.deepEqual(project("x.v2.reply.wbi.main", p, { replies: [thread] }), {});
  assert.deepEqual(project("x.v2.reply.reply", p, { root: thread, replies: [reply(parent, "Parent")] }), {});
  const add = "x.v2.reply.add";
  const row = project(add, { ...p, message: privateValue, parent: root }, {
    rpid_str: own, root_str: root, parent_str: parent, reply: { content: { message: "Reply" }, ctime: 24 },
  });
  assert.deepEqual(row.actions, [{ action: "reply", comment_id: own, media_key }]);
  assert.deepEqual(row.users, [{ mid: "77", name: "Author" }]);
  assert.deepEqual(row.comments, [
    { rpid: parent, oid: aid, oid_type: 1, media_key, root_id: root, parent_id: root, author_id: "77", text: "Parent", created_at: 20000 },
    { rpid: own, oid: aid, oid_type: 1, media_key, root_id: root, parent_id: parent, author_id: viewer, text: "Reply", created_at: 24000 },
  ]);
  const standalone = project(add, { ...p, message: "Comment" }, { rpid_str: own, root_str: "0", parent_str: "" });
  assert.deepEqual(standalone.comments, [{ rpid: own, oid: aid, oid_type: 1, media_key, root_id: "", parent_id: "",
    author_id: viewer, text: "Comment" }]);
  assert.equal(standalone.actions[0].action, "comment");
  assert.throws(() => project(add, p, { rpid_str: Number(own) }), { field: "rpid_str" });
  assert.deepEqual(project("x.v2.reply.del", { ...p, rpid: own }, null).actions,
    [{ action: "comment_delete", media_key, comment_id: own }]);
});

test("Bilibili evicts old comments and clears potential parents across accounts", () => {
  const { project, facts } = setup();
  const p = { oid: aid, type: "1" };
  const replies = Array.from({ length: 501 }, (_, index) =>
    ({ rpid_str: String(index + 1), mid: 90, content: { message: "Parent" } }));
  project("x.v2.reply.wbi.main", p, { replies });
  const reply = id => project("x.v2.reply.add", { ...p, message: "Reply" },
    { rpid_str: own, root_str: root, parent_str: id });
  assert.equal(reply("1").comments.length, 1);
  assert.equal(reply("501").comments.length, 2);
  facts.clear();
  assert.equal(reply("501").comments.length, 1);
});

test("Bilibili inbox projects replies and mentions with the comment they answer, without duplicating latest items", () => {
  const { project } = setup();
  const item = { subject_id: 45, business_id: 1, source_id: 310, target_id: 300, root_id: 300, source_content: "Reply",
    root_reply_content: "Comment", target_reply_content: "", title: "Video", uri: privateValue };
  const entry = { id: 110, item, user: { mid: 88, nickname: "Author", avatar: privateValue }, reply_time: 34 };
  const list = (...items) => project("x.msgfeed.reply", {}, { items });
  const row = project("x.msgfeed.reply", {}, { latest: { items: [entry] }, items: [entry] });
  assert.deepEqual(row.keys, ["110"]);
  assert.deepEqual(row.users, [{ mid: "88", name: "Author" }]);
  assert.deepEqual(row.messages, [{ kind: "reply", message_id: "110", sender_id: "88", happened_at: 34000,
    oid: aid, oid_type: 1, media_key, source_id: "310", target_id: "300", root_id: "300",
    source_text: "Reply", target_text: "Comment", title: "Video" }]);
  const nested = list({ ...entry, item: { ...item, target_id: 305, target_reply_content: "Nested" } },
    { ...entry, id: 111, item: { ...item, target_id: 305 } });
  // The root's text isn't the comment that was answered.
  assert.deepEqual(nested.messages.map(m => m.target_text), ["Nested", undefined]);
  const at = project("x.msgfeed.at", { id: "12" }, { items: [
    { id: 111, at_time: 35, item: { business_id: 12, subject_id: 46, source_content: "Mention", source_id: 310, target_id: 45, root_id: 0 } },
  ] });
  assert.equal(at.firstPage, false);
  assert.deepEqual(at.messages, [{ kind: "at", message_id: "111", happened_at: 35000, oid: "46", oid_type: 12,
    media_key: "cv:46", source_id: "310", target_id: "45", root_id: "", source_text: "Mention" }]);
});
