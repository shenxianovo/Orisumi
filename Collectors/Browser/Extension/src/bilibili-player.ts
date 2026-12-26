/// <reference lib="dom" />

// In the MAIN world, bundled with bilibili-page. Network observations identify a
// source, but only events on the main player can start playback or change source.
function bilibiliPlayer(emit: (data: Record<string, unknown>) => void, issue: (reason: string) => void) {
  type Candidate = { aid?: string; bvid?: string; ep?: string; cid?: string; page?: number };
  type Identity = { media_key?: string; bvid?: string; cid?: string; page?: number;
    identity_issue?: string; candidates?: Record<string, Candidate | number | undefined> };
  type Part = { page: number; duration?: number };
  type Segment = { started_at: number; from_ms: number; rate: number; muted: boolean; visible: boolean;
    ended_at: number; to_ms: number; end?: string; segment: number };
  const id = (v: unknown) => (typeof v === "string" || Number.isSafeInteger(v)) &&
    /^[1-9]\d{0,19}$/.test(String(v)) ? String(v) : undefined;
  const bv = (v: unknown) => typeof v === "string" && /^BV[a-zA-Z0-9]{10}$/.test(v) ? v : undefined;
  const page = (v: unknown) => id(v) && Number.isSafeInteger(Number(v)) ? Number(v) : undefined;
  const path = () => location.pathname.replace(/^\/(?:[a-z]{2})(?:-[A-Za-z]+)?(?=\/)/, "");
  const supported = () => /^\/(?:video|bangumi\/play|list)\//.test(path());
  const parts = new Map<string, { entries: Map<string, Part>; complete: boolean }>();
  const aids = new Map<string, string>();
  const aidOf = (c: Candidate) => c.aid ?? (c.bvid ? aids.get(c.bvid) : undefined);

  function route(): Candidate {
    const url = new URL(location.href);
    const video = path().match(/^\/video\/([^/]+)/)?.[1];
    return {
      aid: id(video ? video.match(/^av(\d+)$/i)?.[1] : url.searchParams.get("oid")),
      bvid: bv(video ?? url.searchParams.get("bvid")),
      ep: id(path().match(/^\/bangumi\/play\/ep(\d+)/)?.[1]),
      page: page(url.searchParams.get("p")),
    };
  }

  let video: HTMLVideoElement | null = null;
  let generation = 0;
  let first: Candidate | undefined;
  let click: Candidate | undefined, heartbeat: Candidate | undefined;
  let player: Candidate | undefined, stream: Candidate | undefined, prefetch: Candidate | undefined;
  let repeatedBeat = false;
  let previous: Identity | undefined;
  let identity: Identity | undefined;
  let continuity: { route: Candidate; position: number } | undefined;
  let lastPosition: number | undefined;
  let switched = false;
  let estimate: Identity = {};
  let anchor: Candidate | undefined;
  let priorRoute: Candidate | undefined;
  let routeChanged = false;
  let firstPosition = 0;
  let playId = "";
  let serial = 0;
  let current: Segment | undefined;
  let pending: Segment[] = [];
  let deadline: number | undefined, progress: number | undefined, missing: number | undefined;

  function detail(view: Record<string, any>, initial = false) {
    if (initial && generation !== 0) return;
    const aid = id(view.aid);
    if (!aid) return;
    const bvid = bv(view.bvid);
    if (bvid) aids.set(bvid, aid);
    if (Array.isArray(view.pages)) {
      const entries = new Map<string, Part>(), numbers = new Set<number>();
      const count = view.pages.length;
      for (const p of view.pages) {
        const cid = id(p?.cid), n = page(p?.page);
        if (!cid || !n) continue;
        if (n <= count) numbers.add(n);
        entries.set(cid, { page: n,
          duration: Number.isFinite(p.duration) && p.duration > 0 ? p.duration : undefined });
      }
      const complete = count > 0 && entries.size === count && numbers.size === count &&
        (view.videos === undefined || view.videos === count);
      if (entries.size) parts.set(aid, { entries, complete });
      else if (parts.has(aid)) parts.set(aid, { entries: parts.get(aid)!.entries, complete: false });
    }
    if (initial) first = { aid, bvid, cid: id(view.cid), page: page(view.p) };
    resolve();
  }

  function request(operation: string, params: Record<string, string>, token = generation) {
    if (token !== generation || !supported()) return;
    const candidate: Candidate = {
      aid: id(params.aid ?? params.avid), bvid: bv(params.bvid), ep: id(params.ep_id ?? params.epid),
      cid: id(params.cid), page: page(params.part),
    };
    // A new source may send its player and click requests before the old one
    // ends. After publication, trust only details for our existing evidence
    // and repeated heartbeats. A conflicting request still breaks continuity.
    if (identity && conflicts(candidate, identity)) switched = true;
    if (continuity && previous && conflicts(candidate, previous)) continuity = undefined;
    if (identity?.identity_issue && operation !== "x.click-interface.web.heartbeat") return;
    switch (operation) {
      case "x.click-interface.click.web.h5":
        discover();
        click = candidate;
        if (!video && missing === undefined) missing = window.setTimeout(() => {
          missing = undefined;
          discover();
          if (!video && supported()) issue("player_not_found");
        }, 10_000);
        break;
      case "x.click-interface.web.heartbeat":
        repeatedBeat = !!heartbeat && !!candidate.cid && heartbeat.cid === candidate.cid &&
          heartbeat.ep === candidate.ep && (aidOf(candidate) ? aidOf(heartbeat) === aidOf(candidate) :
            !!candidate.bvid && candidate.bvid === heartbeat.bvid);
        heartbeat = candidate;
        break;
      case "x.player.wbi.v2": player = candidate; break;
      case "x.player.wbi.playurl": stream = candidate; break;
      default: return;
    }
    if (!identity || repeatedBeat) resolve();
  }

  function matchesDuration(seconds: number) {
    return video && Number.isFinite(video.duration) && video.duration > 0 && Math.abs(video.duration - seconds) <= 2;
  }

  function sameRoute(a: Candidate, b: Candidate) {
    if (a.ep !== b.ep || (a.page ?? 1) !== (b.page ?? 1)) return false;
    if (a.bvid && b.bvid && a.bvid !== b.bvid) return false;
    return a.aid === b.aid && a.bvid === b.bvid || !!aidOf(a) && aidOf(a) === aidOf(b);
  }

  // Keep each candidate intact. Only the View for this aid may supply a page
  // number that's absent from the request. A trailing heartbeat from the old
  // source and speculative playurl requests aren't sufficient on their own.
  function identify(): Identity {
    const r = route(), routeAid = aidOf(r);
    const bangumi = path().startsWith("/bangumi/play/");
    const ms = (seconds?: number) => seconds && Number.isSafeInteger(Math.round(seconds * 1000)) && seconds > 0
      ? Math.round(seconds * 1000) : undefined;
    let detail: Candidate | undefined;
    const incomplete = (identity_issue: string, known: Identity = {}, expected?: number): Identity => ({
      ...known, identity_issue, candidates: { route: anchor, click, player, heartbeat, stream, prefetch, initial: first, detail,
        duration_ms: ms(video?.duration), expected_ms: ms(expected) }
    });
    // The URL can change before emptied. Only a just-switched source still
    // showing its predecessor's URL can adopt a new route before publication.
    if (!anchor) anchor = r;
    if (routeChanged) return estimate;
    if (!sameRoute(anchor, r)) {
      const request = click ?? player ?? (repeatedBeat ? heartbeat : undefined);
      const listFilled = path().startsWith("/list/") && !anchor.aid && !anchor.bvid && request &&
        (r.bvid && request.bvid === r.bvid || routeAid && aidOf(request) === routeAid);
      if (listFilled || !identity && priorRoute && sameRoute(anchor, priorRoute)) anchor = r;
      else {
        // Wait for an av ↔ BV mapping or a list request before deciding.
        // On a real transition keep the outgoing source's evidence intact.
        if (anchor.bvid && r.bvid && anchor.bvid !== r.bvid || anchor.ep !== r.ep ||
            aidOf(anchor) && routeAid && aidOf(anchor) !== routeAid || (anchor.page ?? 1) !== (r.page ?? 1))
          routeChanged = true;
        return estimate;
      }
    }
    const compatible = (c: Candidate) =>
      !(r.bvid && c.bvid && r.bvid !== c.bvid || r.ep && c.ep && r.ep !== c.ep ||
        routeAid && aidOf(c) && routeAid !== aidOf(c) ||
        c.bvid && c.aid && aids.has(c.bvid) && aids.get(c.bvid) !== c.aid);
    const agrees = (a: Candidate, b: Candidate) =>
      !!a.cid && a.cid === b.cid && !!aidOf(a) && aidOf(a) === aidOf(b);
    const routed = bangumi ? r.ep && "ep:" + r.ep : routeAid && "av:" + routeAid;
    const selected = routeAid ? parts.get(routeAid) : undefined;
    // A still-visible ?p=N may refer to the source we just left. Wait for
    // fresh evidence even when the new part has exactly the same duration.
    const part = selected && (r.page || selected.complete && selected.entries.size === 1)
      ? [...selected.entries].find(([, p]) => p.page === (r.page ?? 1)) : undefined;
    const stale = priorRoute && sameRoute(priorRoute, r);
    const routePart: Candidate | undefined = part && !stale && part[0] !== previous?.cid
      ? { aid: routeAid, cid: part[0], page: part[1].page } : undefined;
    const corroborates = stream ?? prefetch;
    const confirmedBeat = heartbeat && (repeatedBeat || !identity && corroborates && heartbeat.cid !== previous?.cid &&
      agrees(heartbeat, corroborates)) ? heartbeat : undefined;
    detail = routePart;
    const primary = click ?? player ?? confirmedBeat;
    const candidate = primary?.cid ? primary :
      player?.cid ? player : confirmedBeat ?? (first?.cid ? first : undefined) ?? routePart ?? primary;
    if (!candidate) {
      if (stale || routed && previous?.media_key === routed) return incomplete("previous_source");
      const known = { bvid: r.bvid, media_key: routed };
      return incomplete(routed ? "missing_part" : r.bvid ? "bv_unmapped" : "missing_video", known);
    }
    if (!compatible(candidate) || !compatible(r)) return incomplete("video_conflict");
    const aid = aidOf(candidate), ep = candidate.ep ?? r.ep;
    // A request can precede the next source or come from another frame.
    // Don't combine its aid with an already published, unmapped BV.
    if (identity?.bvid && !aids.has(identity.bvid) && candidate.bvid !== identity.bvid)
      return incomplete("bv_unmapped", identity);
    const media_key = bangumi ? ep && "ep:" + ep : aid && "av:" + aid;
    const bvid = candidate.bvid ?? r.bvid;
    const { cid } = candidate;
    const known = { bvid, media_key: media_key ?? routed };
    for (const other of [click, player, confirmedBeat]) {
      if (!other || candidate === other) continue;
      if (!compatible(other) || aid && aidOf(other) && aidOf(other) !== aid || ep && other.ep && ep !== other.ep ||
          bvid && other.bvid && bvid !== other.bvid) return incomplete("video_conflict");
      if (cid && other.cid && other.cid !== cid || candidate.page && other.page && candidate.page !== other.page)
        return incomplete("part_conflict", known);
    }
    if (!media_key || !cid)
      return incomplete(known.media_key ? "missing_part" : bvid ? "bv_unmapped" : "missing_video", known);
    const info = aid && parts.get(aid)?.entries;
    const entry = info ? info.get(cid) : undefined;
    if (entry) detail = { aid, cid, page: entry.page };
    const n = entry?.page ?? candidate.page;
    if (info && !entry || candidate.page && entry && entry.page !== candidate.page ||
        r.page && n !== r.page) return incomplete("part_conflict", known);
    if (entry?.duration && !matchesDuration(entry.duration))
      return incomplete("duration_mismatch", known, entry.duration);
    if (!n) return incomplete("missing_part", known);
    return { media_key, bvid, cid, page: n };
  }

  // Check both IDs independently: a stale oid must not mask a different BV route.
  function conflicts(c: Candidate, prior: Identity) {
    const mapped = c.bvid && aids.get(c.bvid);
    return c.aid && prior.media_key && "av:" + c.aid !== prior.media_key ||
      c.bvid && prior.bvid && c.bvid !== prior.bvid || mapped && prior.media_key && "av:" + mapped !== prior.media_key ||
      c.cid && prior.cid && c.cid !== prior.cid || c.page && prior.page && c.page !== prior.page;
  }

  function continuousPlayback(prior: Identity) {
    if (!continuity || !prior.media_key || !prior.cid || !prior.page ||
        prefetch && conflicts(prefetch, prior) ||
        !path().startsWith("/video/") || continuity.position < 5000 || Math.abs(firstPosition - continuity.position) > 2000) return false;
    const r = route(), aid = aidOf(r);
    if (!aid || aidOf(continuity.route) !== aid || conflicts(continuity.route, prior) || conflicts(r, prior)) return false;
    const info = parts.get(aid), part = info?.entries.get(prior.cid);
    return info?.complete && part?.page === prior.page && part.duration !== undefined &&
      matchesDuration(part.duration) && (r.page === prior.page || info.entries.size === 1);
  }

  function publish(s: Segment, phase: string) {
    const { started_at, from_ms, rate, muted, visible, segment } = s;
    emit({ ...identity, play_id: playId, segment, started_at, from_ms, rate, muted, visible, phase,
      ended_at: phase === "start" ? started_at : s.ended_at, to_ms: phase === "start" ? from_ms : s.to_ms,
      ...(phase === "end" ? { end: s.end } : {}) });
  }

  function update(phase: "identity" | "release") {
    emit({ ...identity, phase, play_id: playId, ended_at: Date.now() });
  }

  function resolve(force = false, outgoing?: Identity) {
    if (!identity && !pending.length || identity && (!identity.identity_issue || outgoing)) return;
    let match = outgoing ?? identify();
    if (!outgoing) estimate = match;
    if (match.identity_issue && (force || identity) && !outgoing && previous &&
        !routeChanged && continuousPlayback(previous)) match = previous;
    if (identity) {
      if (match === identity) return;
      // Retain the last verified fields even if later evidence disagrees.
      if (identity.media_key && match.media_key !== identity.media_key ||
          identity.bvid && match.bvid !== identity.bvid || identity.cid && match.cid !== identity.cid) {
        if (!match.identity_issue) return;
        match = { ...identity, identity_issue: match.identity_issue, candidates: match.candidates };
      }
      if (JSON.stringify(match) === JSON.stringify(identity)) return;
      identity = estimate = match;
      update("identity");
      return;
    }
    if (match.identity_issue && !force) return;
    window.clearTimeout(deadline);
    identity = match;
    // A quality switch can replace the source, but not the video or part.
    if (!match.media_key || !match.cid || match.media_key !== previous?.media_key || match.cid !== previous.cid)
      playId = crypto.randomUUID();
    for (const s of pending) {
      publish(s, "start");
      if (s.end) publish(s, "end");
    }
    if (!outgoing && match.identity_issue && pending.at(-1)?.end === "ended") update("release");
    pending = [];
  }

  const position = () => Math.round((video?.currentTime ?? NaN) * 1000);
  function sample() {
    const ms = position();
    if (!current || video?.seeking || !Number.isSafeInteger(ms) || ms < 0) return;
    current.to_ms = ms;
    current.ended_at = Date.now();
  }
  function save() {
    if (!current) return;
    sample();
    if (identity) publish(current, "progress");
    progress = window.setTimeout(save, 15_000);
  }
  function start() {
    const ms = position();
    if (current || !video || video.paused || video.ended || video.seeking || !supported() ||
        !Number.isSafeInteger(ms) || ms < 0 || !Number.isFinite(video.playbackRate) || video.playbackRate <= 0) return;
    const now = Date.now();
    lastPosition = undefined;
    current = { started_at: now, ended_at: now, from_ms: ms, to_ms: ms, segment: ++serial,
      rate: video.playbackRate, muted: video.muted, visible: document.visibilityState === "visible" };
    if (identity) { resolve(); publish(current, "start"); }
    else {
      if (!pending.length) {
        firstPosition = ms;
        deadline = window.setTimeout(() => resolve(true), 5_000);
      }
      pending.push(current);
      resolve();
    }
    progress = window.setTimeout(save, 15_000);
  }
  function stop(end: string) {
    if (!current) return;
    // At seeking/emptied currentTime may already be the destination or zero.
    if (end !== "seek" && end !== "source") sample();
    window.clearTimeout(progress);
    lastPosition = end === "ended" || end === "leave" ? undefined : current.to_ms;
    current.end = end;
    current.ended_at = Date.now();
    if (identity) {
      publish(current, "end");
      if (end === "ended" && identity.identity_issue) update("release");
    }
    current = undefined;
  }
  function change(end: string) {
    if (!current) return;
    stop(end);
    start();
  }
  function source(end = "source") {
    // emptied/loadstart/loadedmetadata belong to one transition. Don't
    // discard requests sent while the next source was still loading.
    if (end === "source" && !identity && !pending.length) return;
    const pos = current?.to_ms ?? lastPosition;
    continuity = end === "source" && !switched && !routeChanged && pos !== undefined && anchor && path().startsWith("/video/")
      ? { route: anchor, position: pos } : undefined;
    lastPosition = undefined;
    switched = false;
    stop(end);
    // During a transition location and video.duration may already refer to
    // the next video. Flush the old segments with their own last observation.
    resolve(true, estimate);
    if (identity?.identity_issue) update("release"); // Includes segments that ended while paused.
    priorRoute = end === "source" ? anchor : undefined;
    anchor = undefined;
    routeChanged = false;
    estimate = {};
    previous = end === "source" ? identity : undefined;
    prefetch = end === "source" ? stream : undefined;
    identity = first = click = heartbeat = player = stream = undefined;
    repeatedBeat = false;
    generation++;
  }
  function onMedia(event: Event) {
    if (!video || video !== event.target) return;
    switch (event.type) {
      case "playing": case "seeked": start(); break;
      case "pause": stop(video.ended ? "ended" : "pause"); break;
      case "ended": stop("ended"); break;
      case "seeking": stop("seek"); break;
      case "ratechange": if (current?.rate !== video.playbackRate) change("rate"); break;
      case "volumechange": if (current?.muted !== video.muted) change("muted"); break;
      case "timeupdate":
        sample();
        if (!identity || identity.identity_issue && anchor && !sameRoute(anchor, route())) resolve();
        break;
      case "durationchange": resolve(); break;
      case "emptied": case "loadstart": case "loadedmetadata": source(); break;
    }
  }
  const events = ["playing", "pause", "ended", "seeking", "seeked", "ratechange", "volumechange",
    "timeupdate", "durationchange", "emptied", "loadstart", "loadedmetadata"];
  function discover() {
    const allowed = supported();
    if (allowed && video?.isConnected && video.closest("#bilibili-player, .bpx-player-container")) return;
    const found = allowed ? document.querySelector<HTMLVideoElement>("#bilibili-player video, .bpx-player-container video") : null;
    if (found === video) {
      if (!allowed) continuity = previous = priorRoute = lastPosition = undefined;
      return;
    }
    if (video) {
      for (const name of events) video.removeEventListener(name, onMedia);
      source(allowed ? "source" : "leave");
    } else if (!allowed) continuity = previous = priorRoute = lastPosition = undefined;
    video = found;
    if (video) {
      window.clearTimeout(missing);
      missing = undefined;
      for (const name of events) video.addEventListener(name, onMedia);
      if (video.readyState >= 3) start();
    }
  }
  document.addEventListener("visibilitychange", () => {
    if (current && current.visible !== (document.visibilityState === "visible")) change("visibility");
  });
  window.addEventListener("pagehide", () => source("leave"));
  window.addEventListener("pageshow", event => {
    if (event.persisted) { discover(); start(); }
  });
  new MutationObserver(discover).observe(document, { childList: true, subtree: true });
  discover();

  function reset() {
    source("leave");
    window.clearTimeout(missing);
    missing = undefined;
    parts.clear();
    aids.clear();
  }
  // The update closed the saved segment at its last checkpoint. Go on in a new one;
  // the ending sent here has no checkpoint left and is ignored.
  document.addEventListener(BiliProtocol.Channel + ":attached", () => change("pause"));
  return { request, detail, reset, supported, token: () => generation };
}
