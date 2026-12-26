import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import test from "node:test";
import { runInNewContext } from "node:vm";

const script = await readFile(new URL("../bin/test-extension/bilibili-player.js", import.meta.url), "utf8");
const view = { aid: 11, bvid: "BV1xx411c7mD", cid: 81, p: 1,
  pages: [{ cid: 81, page: 1, duration: 400 }, { cid: 82, page: 2, duration: 400 }] };
const click = "x.click-interface.click.web.h5";
const beat = "x.click-interface.web.heartbeat";
const stream = "x.player.wbi.playurl";
const player = "x.player.wbi.v2";
const part1 = { aid: "11", cid: "81", part: "1" };
const part2 = { aid: "11", cid: "82", part: "2" };
function video() {
  return Object.assign(new EventTarget(), {
    currentTime: 0, duration: 400, muted: false, playbackRate: 1, paused: true, readyState: 4,
    fire(name, fields) { Object.assign(this, fields); this.dispatchEvent(new Event(name)); },
    play() { this.fire("playing", { paused: false }); },
    pause() { this.fire("pause", { paused: true }); },
  });
}
function setup(path = "/zh-Hans/video/" + view.bvid, main = video()) {
  const window = new EventTarget(), document = new EventTarget(), timers = new Map();
  const location = new URL("https://www.bilibili.com" + path);
  let changed, id = 0, now = 1000;
  class MutationObserver {
    constructor(fn) { changed = fn; }
    observe() {}
  }
  function tick(ms) {
    const end = now + ms;
    for (;;) {
      const next = [...timers].sort(([, a], [, b]) => a.at - b.at)[0];
      if (!next || next[1].at > end) break;
      timers.delete(next[0]);
      now = next[1].at;
      next[1].fn();
    }
    now = end;
  }
  window.setTimeout = (fn, delay) => (timers.set(++id, { fn, at: now + delay }), id);
  window.clearTimeout = id => timers.delete(id);
  document.visibilityState = "visible";
  const preview = video();
  document.querySelector = selector => selector === "video" ? preview : main;
  const records = [], issues = [];
  const hook = runInNewContext(script + "\nbilibiliPlayer", { window, document, location, URL,
    MutationObserver, Date: { now: () => now }, crypto })(r => records.push(structuredClone(r)), r => issues.push(r));
  return { hook, window, document, issues, records, location, main, preview, tick,
    ends: () => records.filter(r => r.phase === "end"),
    replace(newVideo) { main = newVideo; changed(); } };
}

test("Bilibili ignores hover previews, reports a missing main player after 10 seconds and detects late insertion", () => {
  const home = setup("/");
  home.main.play();
  home.hook.request(click, part1);
  home.tick(10_000);
  assert.deepEqual([home.records, home.issues], [[], []]);
  const { hook, preview, records, issues, tick, replace } = setup(undefined, null);
  hook.request(click, part1);
  preview.play();
  tick(9999);
  assert.deepEqual([records, issues], [[], []]);
  tick(1);
  assert.deepEqual(issues, ["player_not_found"]);
  const v = video();
  replace(v);
  v.play();
  assert.equal(records[0].cid, "81");
});

test("Bilibili cuts at the last valid position, checkpoints at 15 s and keeps one play ID across segment changes", () => {
  const { hook, main, tick, document, records, ends, window, issues } = setup();
  hook.detail(view, true);
  main.play();
  main.currentTime = 15;
  tick(15_000);
  assert.deepEqual(records.map(r => [r.phase, r.from_ms, r.to_ms, r.ended_at]), [
    ["start", 0, 0, 1000], ["progress", 0, 15000, 16000],
  ]);
  main.fire("timeupdate", { currentTime: 30 });
  main.fire("seeking", { currentTime: 300, seeking: true });
  main.fire("seeked", { seeking: false });
  main.fire("ratechange", { playbackRate: 1.25, currentTime: 303 });
  main.fire("volumechange");
  main.fire("volumechange", { muted: true, currentTime: 304 });
  document.visibilityState = "hidden";
  document.dispatchEvent(new Event("visibilitychange"));
  main.pause();
  main.play();
  window.dispatchEvent(new Event("pagehide"));
  tick(60_000);
  assert.deepEqual(ends().map(r => [r.end, r.from_ms, r.to_ms, r.rate, r.muted, r.visible]), [
    ["seek", 0, 30000, 1, false, true], ["rate", 300000, 303000, 1, false, true],
    ["muted", 303000, 304000, 1.25, false, true], ["visibility", 304000, 304000, 1.25, true, true],
    ["pause", 304000, 304000, 1.25, true, false], ["leave", 304000, 304000, 1.25, true, false],
  ]);
  assert.equal(new Set(records.map(r => r.play_id)).size, 1);
  assert.equal(new Set(ends().map(r => r.segment)).size, 6);
  assert.deepEqual(issues, []);
});

test("Bilibili ties delayed request bodies to their original source and rejects the last heartbeat of an equally long part", () => {
  const { main, records, hook, location, tick, ends } = setup();
  hook.detail(view, true);
  main.play();
  const old = hook.token();
  hook.request(stream, part1);
  for (const name of ["emptied", "loadstart", "loadedmetadata"]) main.fire(name);
  assert.equal(hook.token(), old + 1);
  main.play();
  hook.request(click, part1, old);
  hook.request(beat, part1);
  main.fire("ratechange", { playbackRate: 1.5 });
  main.pause();
  tick(1000);
  assert.equal(records.length, 2);
  location.search = "?p=2";
  hook.request(player, { aid: "11", cid: "82" });
  assert.deepEqual(records.map(r => [r.phase, r.end, r.cid, r.page]), [
    ["start", undefined, "81", 1], ["end", "source", "81", 1],
    ["start", undefined, "82", 2], ["end", "rate", "82", 2],
    ["start", undefined, "82", 2], ["end", "pause", "82", 2],
  ]);
  assert.notEqual(ends()[0].play_id, ends()[1].play_id);
  assert.equal(ends()[1].play_id, ends()[2].play_id);
  assert.equal(ends()[1].ended_at, 1000);
});

test("Bilibili replacing the node detaches the old player and a confirmed quality change keeps the play ID", () => {
  const { hook, main, replace, ends, records } = setup("/ja/list/ml3?oid=11");
  hook.request(click, part1);
  main.play();
  const next = video();
  replace(next);
  main.play();
  main.pause();
  hook.request(click, part1);
  next.play();
  next.fire("pause", { paused: true, ended: true });
  next.fire("ended");
  assert.equal(records.length, 4);
  assert.deepEqual(ends().map(r => r.end), ["source", "ended"]);
  assert.equal(ends()[0].play_id, ends()[1].play_id);
});

test("Bilibili duration conflicts retain the video and per-play evidence after five seconds", () => {
  const { hook, main, records, tick, issues, ends } = setup();
  hook.detail(view, true);
  main.duration = 403;
  main.play();
  main.pause();
  main.play();
  tick(4999);
  assert.deepEqual(records, []);
  tick(1);
  main.pause();
  assert.deepEqual(ends().map(r => [r.media_key, r.cid, r.page]), [
    ["av:11", undefined, undefined], ["av:11", undefined, undefined],
  ]);
  assert.deepEqual(issues, []);
  assert.equal(records[0].identity_issue, "duration_mismatch");
  assert.deepEqual([records[0].candidates.duration_ms, records[0].candidates.expected_ms], [403000, 400000]);
  const next = setup("/list/ml3");
  next.hook.request(stream, part1);
  next.main.play();
  next.tick(5000);
  assert.equal(next.records[0].media_key, undefined);
  assert.equal(next.records[0].identity_issue, "missing_video");
});

test("Bilibili resets page-specific evidence on account change and uses the episode ID on bangumi", () => {
  const { hook, main, records, tick, ends } = setup();
  hook.detail(view, true);
  main.play();
  hook.reset();
  main.pause();
  assert.equal(ends()[0].end, "leave");
  hook.detail(view, true);
  main.play();
  tick(5000);
  assert.equal(records.at(-1).media_key, undefined);
  const episode = setup("/bangumi/play/ep345");
  episode.hook.request(click, part1);
  episode.main.play();
  assert.equal(episode.records[0].media_key, "ep:345");
});

test("Bilibili does not reuse a still-visible old ?p= route before the new route is committed", () => {
  const { hook, main, records, location } = setup("/video/" + view.bvid + "?p=1");
  hook.detail(view, true);
  main.play();
  main.fire("loadstart");
  hook.request(beat, part1);
  main.play();
  assert.equal(records.length, 2);
  location.search = "?p=2";
  hook.request(click, part2);
  assert.equal(records.at(-1).cid, "82");
});

test("Bilibili does not assign a new route to an unresolved outgoing source on a rapid switch", () => {
  const { hook, main, records, location } = setup("/list/ml3");
  main.play();
  location.search = "?oid=11&p=1";
  main.fire("emptied");
  hook.request(click, part1);
  main.play();
  assert.deepEqual(records.map(r => [r.phase, r.media_key]), [
    ["start", undefined], ["end", undefined], ["release", undefined], ["start", "av:11"]]);
});

test("Bilibili conflicting player and click requests do not supply mismatched part IDs", () => {
  const { hook, main, records, tick } = setup();
  hook.detail(view, true);
  hook.request(player, part1);
  hook.request(click, part2);
  main.play();
  tick(5000);
  assert.deepEqual([records[0].media_key, records[0].cid], ["av:11", undefined]);
  assert.equal(records[0].identity_issue, "part_conflict");
});

test("Bilibili leaves a new source unidentified when only the previous route and its trailing heartbeat remain", () => {
  const { hook, main, records, tick } = setup("/video/" + view.bvid + "?p=1");
  hook.detail(view, true);
  main.play();
  hook.request(stream, part1);
  main.fire("emptied");
  hook.request(beat, part1);
  main.play();
  tick(5000);
  assert.equal(records.at(-1).media_key, undefined);
  assert.equal(records.at(-1).cid, undefined);
  assert.notEqual(records.at(-1).play_id, records[0].play_id);
  assert.equal(records.at(-1).identity_issue, "previous_source");
});

test("Bilibili a prefetch needs corroboration from the new playback before identifying another part", () => {
  const { hook, main, records } = setup();
  hook.detail(view, true);
  main.play();
  hook.request(stream, { aid: "11", cid: "82" });
  main.fire("emptied");
  main.play();
  hook.request(beat, { aid: "11", cid: "81" });
  assert.equal(records.length, 2);
  hook.request(beat, { aid: "11", cid: "82" });
  assert.deepEqual([records.at(-1).cid, records.at(-1).page], ["82", 2]);
});

test("Bilibili validates duration in seconds including fractional parts", () => {
  const { hook, main, records, tick } = setup();
  hook.detail({ ...view, pages: [{ cid: 81, page: 1, duration: 402.25 }] }, true);
  main.play();
  tick(5000);
  assert.deepEqual([records[0].media_key, records[0].cid], ["av:11", undefined]);
});

test("Bilibili continues in a new segment when an updated extension attaches during playback", () => {
  const { hook, main, tick, document, records } = setup();
  document.dispatchEvent(new Event("orisumi:bilibili:v3:attached"));
  assert.deepEqual(records, []);
  hook.request(click, part1);
  main.play();
  tick(5000);
  main.currentTime = 5;
  document.dispatchEvent(new Event("orisumi:bilibili:v3:attached"));
  assert.deepEqual(records.map(r => [r.segment, r.phase, r.from_ms, r.to_ms]),
    [[1, "start", 0, 0], [1, "end", 0, 5000], [2, "start", 5000, 5000]]);
  assert.equal(records[2].play_id, records[0].play_id);
});

const single = { ...view, videos: 1, pages: view.pages.slice(0, 1) };
function switching({ detail = single, path, position = 132.321, replaceNode = false } = {}) {
  const ctx = setup(path);
  ctx.hook.detail(detail, true);
  ctx.main.play();
  ctx.main.fire("timeupdate", { currentTime: position });
  if (replaceNode) {
    ctx.main = video();
    ctx.replace(ctx.main);
  } else ctx.main.fire("emptied", { currentTime: 0 });
  ctx.main.currentTime = 132.4;
  return ctx;
}

test("Bilibili retains a continuous video and play ID only after waiting for fresh evidence", () => {
  for (const options of [{}, { request: beat }, { request: stream }, { replaceNode: true },
    { detail: view, path: "/video/" + view.bvid + "?p=1" }]) {
    const { hook, main, records, tick, issues } = switching(options);
    if (options.request) hook.request(options.request, part1);
    main.play();
    main.fire("timeupdate", { currentTime: 136 });
    tick(4999);
    assert.equal(records.length, 2);
    tick(1);
    assert.deepEqual(records.map(r => [r.phase, r.media_key, r.cid, r.page, r.to_ms]), [
      ["start", "av:11", "81", 1, 0], ["end", "av:11", "81", 1, 132321], ["start", "av:11", "81", 1, 132400],
    ]);
    assert.equal(records[2].play_id, records[0].play_id);
    assert.deepEqual(issues, []);
  }
});

test("Bilibili rejects ambiguous cuts, incomplete parts and conflicting source evidence", () => {
  for (const { from = 132.4, duration = 400, requests = [], ...options } of [
    { from: 0 }, { position: 4.999, from: 5 }, { from: 134.322 }, { duration: 402.01 }, { duration: NaN },
    { detail: view }, { detail: { ...single, videos: 2 } },
    { detail: { ...view, pages: [view.pages[0], { page: 2 }] } },
    { requests: [[click, part2]] }, { requests: [[player, part2]] },
    { requests: [[beat, part2]] }, { requests: [[stream, part2], [stream, part1]] },
    { requests: [[stream, { ...part1, aid: "12" }]] }, { requests: [[beat, { ...part1, part: "2" }]] },
  ]) {
    const { hook, main, records, tick } = switching(options);
    for (const [name, params] of requests) hook.request(name, params);
    main.fire("playing", { currentTime: from, duration });
    tick(5000);
    assert.ok(records.at(-1).identity_issue);
    assert.equal(records.at(-1).cid, undefined);
    assert.notEqual(records.at(-1).play_id, records[0].play_id);
  }
});

test("Bilibili waits for a late route to another equally long video and never infers an outgoing source", () => {
  const { hook, main, records, tick, location, issues } = switching();
  main.fire("playing", { currentTime: 0 });
  tick(4000);
  assert.equal(records.length, 2);
  location.pathname = "/video/av12";
  hook.request(click, { ...part1, aid: "12", cid: "83" });
  assert.equal(records.at(-1).media_key, "av:12");
  assert.notEqual(records.at(-1).play_id, records[0].play_id);
  assert.deepEqual(issues, []);

  const rapid = switching();
  rapid.main.play();
  rapid.main.fire("emptied");
  assert.equal(rapid.records.at(-1).identity_issue, "previous_source");
  assert.equal(rapid.records.at(-1).cid, undefined);
});

test("Bilibili reset and leave break continuity even when the route can identify the same video again", () => {
  for (const reset of [true, false]) {
    const { hook, main, records, tick, window } = switching();
    if (reset) hook.reset();
    else window.dispatchEvent(new Event("pagehide"));
    hook.detail(single);
    main.play();
    tick(5000);
    assert.equal(records.at(-1).cid, "81");
    assert.notEqual(records.at(-1).play_id, records[0].play_id);
  }
});

test("Bilibili does not carry a video across a changed BV route with a stale oid", () => {
  const { location, main, tick, records } = switching();
  location.href = "https://www.bilibili.com/video/BV1xx411c7mE?oid=11";
  main.play();
  tick(5000);
  assert.ok(records.at(-1).identity_issue);
  assert.equal(records.at(-1).cid, undefined);
});

test("Bilibili rejects continuity when a conflicting request arrives before source transition", () => {
  for (const op of [click, stream]) {
    const { hook, main, records, tick } = setup("/video/" + view.bvid + "?p=1");
    hook.detail(view, true);
    main.play();
    main.fire("timeupdate", { currentTime: 132.321 });
    hook.request(op, part2);
    main.fire("emptied", { currentTime: 0 });
    hook.request(beat, part1);
    main.fire("playing", { currentTime: 132.4, duration: 400 });
    tick(5000);
    assert.ok(records.at(-1).identity_issue);
    assert.equal(records.at(-1).cid, undefined);
    assert.notEqual(records.at(-1).play_id, records[0].play_id);
  }
});

test("Bilibili keeps existing part duration checks when a later detail lacks pages", () => {
  for (const partial of [{ aid: 11, bvid: view.bvid }, { aid: 11, bvid: view.bvid, pages: [] }]) {
    const { hook, main, records, tick } = setup();
    hook.detail(single, true);
    hook.detail(partial);
    main.duration = 900;
    hook.request(click, part1);
    main.play();
    tick(5000);
    assert.ok(records.at(-1).identity_issue);
    assert.equal(records.at(-1).cid, undefined);
  }
});

test("Bilibili breaks continuity on SPA navigation away from a video route", () => {
  const { hook, main, location, replace, records, tick } = setup("/video/" + view.bvid);
  hook.detail(single, true);
  main.play();
  main.fire("timeupdate", { currentTime: 132.321 });
  location.pathname = "/";
  replace(null);
  location.pathname = "/video/" + view.bvid;
  const next = video();
  next.currentTime = 132.4;
  replace(next);
  next.play();
  tick(5000);
  assert.equal(records.at(-1).cid, "81");
  assert.notEqual(records.at(-1).play_id, records[0].play_id);
});

test("Bilibili retains continuity across pause before source switch but not after ended", () => {
  for (const replaceNode of [false, true]) {
    const ctx = setup("/video/" + view.bvid);
    ctx.hook.detail(single, true);
    ctx.main.play();
    ctx.main.fire("timeupdate", { currentTime: 132.321 });
    ctx.main.pause();
    if (replaceNode) {
      ctx.main = video();
      ctx.replace(ctx.main);
    } else ctx.main.fire("emptied", { currentTime: 0 });
    ctx.main.currentTime = 132.4;
    ctx.main.play();
    ctx.tick(5000);
    assert.deepEqual(ctx.issues, []);
    assert.equal(ctx.records.at(-1).cid, "81");
    assert.equal(ctx.records.at(-1).play_id, ctx.records[0].play_id);
  }
  const finished = setup("/video/" + view.bvid);
  finished.hook.detail(single, true);
  finished.main.play();
  finished.main.fire("timeupdate", { currentTime: 400 });
  finished.main.fire("ended", { paused: true, ended: true });
  finished.main.fire("emptied", { currentTime: 0 });
  finished.main.fire("playing", { currentTime: 399, paused: false, ended: false });
  finished.tick(5000);
  assert.equal(finished.records.at(-1).identity_issue, "previous_source");
  assert.equal(finished.records.at(-1).cid, undefined);
});

test("Bilibili retains a BV without guessing a part and upgrades the same play after a pause", () => {
  const { hook, main, tick, records, ends } = setup();
  main.play();
  tick(5000);
  main.pause();
  assert.equal(ends()[0].bvid, view.bvid);
  assert.equal(ends()[0].media_key, undefined);
  assert.equal(ends()[0].identity_issue, "bv_unmapped");
  assert.equal(ends()[0].candidates.route.bvid, view.bvid);
  hook.detail(view);
  assert.equal(records.at(-1).media_key, "av:11");
  assert.equal(records.at(-1).cid, undefined);
  hook.request(beat, part2);
  assert.equal(records.at(-1).cid, undefined);
  hook.request(beat, part2);
  assert.deepEqual(records.filter(r => r.phase === "identity").map(r => [r.media_key, r.cid, r.page]),
    [["av:11", undefined, undefined], ["av:11", "82", 2]]);
  main.play();
  main.pause();
  assert.equal(ends()[1].identity_issue, undefined);
  assert.equal(ends()[1].cid, "82");
  assert.equal(new Set(records.map(r => r.play_id)).size, 1);
});

test("Bilibili never relabels a pending BV with the next equally long video's detail", () => {
  for (const delay of [1000, 6000]) {
    const { hook, main, tick, records, location, ends } = setup();
    main.play();
    tick(delay);
    location.pathname = "/video/BV1xx411c7mE";
    hook.detail({ ...single, aid: 12, bvid: "BV1xx411c7mE" });
    hook.request(click, { ...part1, aid: "12" });
    main.fire("emptied");
    assert.equal(ends()[0].bvid, view.bvid);
    assert.equal(ends()[0].media_key, undefined);
    assert.equal(records.some(r => r.media_key === "av:12"), false);
    main.play();
    assert.equal(records.at(-1).media_key, "av:12");
  }
});

test("Bilibili records the conflicting candidates without copying arbitrary parameters", () => {
  const { hook, main, records, tick } = setup();
  hook.detail(view, true);
  hook.request(player, { ...part1, secret: "secret" });
  hook.request(click, part2);
  main.play();
  tick(5000);
  assert.equal(records[0].identity_issue, "part_conflict");
  assert.equal(records[0].candidates.player.cid, "81");
  assert.equal(records[0].candidates.click.cid, "82");
  assert.doesNotMatch(JSON.stringify(records), /secret/);
});

test("Bilibili keeps a late detail for the previous source out of its equally long successor", () => {
  const { hook, main, tick, records } = setup();
  main.play();
  tick(5000);
  main.fire("emptied");
  main.play();
  hook.detail(single);
  tick(5000);
  assert.equal(records.at(-1).media_key, undefined);
  assert.equal(records.at(-1).identity_issue, "previous_source");
});

test("Bilibili does not combine an unmapped BV with an unrelated late player request", () => {
  const { hook, main, records, tick } = setup();
  main.play();
  tick(5000);
  hook.request(player, { aid: "12", cid: "83", part: "1" });
  assert.equal(records.at(-1).media_key, undefined);
  hook.detail(single);
  assert.equal(records.at(-1).media_key, "av:11");
  assert.equal(records.at(-1).cid, "81");
});

test("Bilibili can recover a continuous switch when the matching BV map arrives after the deadline", () => {
  const { main, hook, tick, records } = setup();
  hook.request(click, { ...part1, bvid: view.bvid });
  main.play();
  main.fire("timeupdate", { currentTime: 132.321 });
  main.fire("emptied", { currentTime: 0 });
  main.fire("playing", { currentTime: 132.4 });
  tick(5000);
  assert.equal(records.at(-1).cid, undefined);
  const playId = records.at(-1).play_id;
  hook.detail(single);
  assert.deepEqual([records.at(-1).phase, records.at(-1).play_id, records.at(-1).cid], ["identity", playId, "81"]);
});

test("Bilibili releases a short unresolved clip even when the page stays open after ended", () => {
  const { main, tick, records } = setup();
  main.play();
  tick(1000);
  main.fire("ended", { paused: true, ended: true });
  tick(5000);
  assert.deepEqual(records.map(r => r.phase), ["start", "end", "release"]);
  assert.equal(records[1].end, "ended");
});

test("A stale oid cannot identify an unmapped BV video", () => {
  const { main, tick, records } = setup("/video/" + view.bvid + "?oid=9");
  main.play();
  tick(5000);
  assert.equal(records[0].bvid, view.bvid);
  assert.equal(records[0].media_key, undefined);
});

test("Requests preceding a source change cannot fill the prior list, part or episode after timeout", () => {
  for (const path of ["/list/ml3", "/video/" + view.bvid, "/bangumi/play/ep345"]) {
    for (const op of [player, click]) {
      const { main, hook, tick, records } = setup(path);
      if (path.startsWith("/video/")) hook.detail(view);
      main.play();
      tick(5000);
      hook.request(op, part2);
      main.fire("emptied");
      assert.ok(records.at(-1).identity_issue);
      assert.equal(records.at(-1).cid, undefined);
      assert.doesNotMatch(JSON.stringify(records), /"82"/);
    }
  }
});

test("A part request without a page stays a candidate until View verifies the duration", () => {
  const { main, hook, tick, records } = setup("/video/av11");
  hook.request(player, { aid: "11", cid: "82" });
  main.play();
  tick(5000);
  assert.equal(records[0].cid, undefined);
  assert.equal(records[0].candidates.player.cid, "82");
  hook.detail({ ...view, pages: [view.pages[0], { ...view.pages[1], duration: 500 }] });
  assert.equal(records.at(-1).cid, undefined);
  assert.equal(records.at(-1).identity_issue, "duration_mismatch");
});

test("Normalizing the same first-part route preserves valid details", () => {
  for (const [before, after] of [
    ["/video/" + view.bvid, "/video/" + view.bvid + "?p=1"],
    ["/video/av11", "/video/" + view.bvid],
    ["/list/ml3", "/list/ml3?oid=11&bvid=" + view.bvid],
  ]) {
    const { main, hook, tick, records, location } = setup(before);
    main.play();
    location.href = location.origin + after;
    hook.request(player, part1);
    hook.detail(single);
    tick(5000);
    assert.equal(records.at(-1).cid, "81");
  }
});

test("A late single-part View can complete a video-only request and preserves a rejected detail", () => {
  for (const duration of [400, 415]) {
    const { hook, main, records, tick } = setup();
    hook.request(player, { bvid: view.bvid });
    main.play();
    tick(5000);
    hook.detail({ ...single, pages: [{ cid: 81, page: 1, duration }] });
    const last = records.at(-1);
    assert.equal(last.media_key, "av:11");
    if (duration === 400) assert.equal(last.cid, "81");
    else {
      assert.equal(last.identity_issue, "duration_mismatch");
      assert.equal(last.candidates.detail.cid, "81");
      assert.equal(last.cid, undefined);
    }
  }
});
