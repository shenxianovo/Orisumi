// MAIN-world projection. Keep response objects, including reply authors' profiles, inside the page.
type BiliRow = Record<string, any>;
type BiliParams = Record<string, string>;
class BiliMismatch {
  constructor(readonly field: string) {}
}
function biliId(value: unknown) {
  if (typeof value === "number" && Number.isSafeInteger(value)) value = String(value);
  return typeof value === "string" && /^[1-9]\d{0,19}$/.test(value) ? value : undefined;
}
function biliRequired<T>(value: T | undefined | null, field: string): T {
  if (value == null) throw new BiliMismatch(field);
  return value;
}
function bilibiliFacts(player: ReturnType<typeof bilibiliPlayer>) {
  const text = (v: unknown) => typeof v === "string" ? v : undefined;
  const number = (v: unknown) => typeof v === "number" && Number.isSafeInteger(v) && v >= 0 ? v : undefined;
  const positive = (v: unknown) => number(v) || undefined;
  const ms = (v: unknown) => typeof v === "number" ? number(Math.round(v * 1000)) : undefined;
  const time = (v: unknown) => ms(v) || undefined;
  const bool = (v: unknown) => v === true || v === 1 ? true : v === false || v === 0 ? false : undefined;
  const id = (v: unknown, field: string) => biliRequired(biliId(v), field);
  const bvid = (v: unknown) => typeof v === "string" && /^BV[0-9a-z]+$/i.test(v) ? v : undefined;
  const rows = (v: unknown, field: string): BiliRow[] => {
    if (!Array.isArray(v) || v.some(r => !r || typeof r !== "object")) throw new BiliMismatch(field);
    return v;
  };
  const commentId = (v: unknown, field: string) => v === "0" || v === "" ? "" : id(text(v), field);
  const commentKey = (type: number | undefined, oid: string | undefined) =>
    oid && (type === 1 || type === 12) ? (type === 1 ? "av:" : "cv:") + oid : undefined;
  const favKey = (type: string, rid: string) => (type === "2" ? "av" : "fav" + type) + ":" + rid;
  const details = new Map<string, BiliRow>();
  const replies = new Map<string, BiliRow>();
  const related = new Set<string>();
  function remember(map: Map<string, BiliRow>, key: string, value: BiliRow, limit: number) {
    map.delete(key);
    map.set(key, value);
    if (map.size > limit) map.delete(map.keys().next().value!);
  }
  function user(mid: string, name: unknown) { return { mid, name: text(name) || undefined }; }
  function video(key: string, row: BiliRow) {
    return { media_key: key, title: text(row.title) || undefined, description: text(row.desc ?? row.intro),
      author_id: biliId(row.owner?.mid ?? row.upper?.mid ?? row.author_mid), category: text(row.tname ?? row.tag_name) || undefined,
      bvid: bvid(row.bvid ?? row.bv_id ?? row.history?.bvid), duration_ms: ms(row.duration), published_at: time(row.pubdate ?? row.pubtime),
      part_count: positive(row.videos) };
  }
  function detail(view: BiliRow, tags?: unknown, initial = false) {
    const key = "av:" + id(view.aid, "aid");
    const media = { ...video(key, view), tags: Array.isArray(tags) ?
      tags.map(t => text(t?.tag_name)).filter(Boolean) : undefined };
    const parts = rows(view.pages ?? [], "pages").map(p => ({ media_key: key, cid: id(p.cid, "cid"),
      page: biliRequired(positive(p.page), "page"), title: text(p.part) || undefined, duration_ms: ms(p.duration) }));
    const users = media.author_id ? [user(media.author_id, view.owner?.name)] : [];
    remember(details, key, { media: [media], parts, users }, 32);
    player.detail(view, initial);
    return key;
  }
  function attach(data: BiliRow, key?: string) {
    if (!key) return;
    related.add(key);
    const known = details.get(key);
    if (known) {
      for (const field of ["media", "parts", "users"]) (data[field] ??= []).push(...known[field]);
    } else (data.media ??= []).push({ media_key: key });
  }
  function cacheReply(row: BiliRow, params: BiliParams) {
    const rpid = biliId(text(row.rpid_str));
    const mid = biliId(row.mid ?? row.member?.mid);
    const oid = biliId(row.oid ?? params.oid);
    const oid_type = positive(row.type) ?? positive(Number(params.type));
    if (rpid && mid && oid && oid_type && text(row.content?.message) !== undefined) {
      const parent = (v: unknown) => v === "0" || v === "" ? "" : biliId(text(v));
      remember(replies, rpid, { user: user(mid, row.member?.uname), comment: {
        rpid, oid, oid_type, media_key: commentKey(oid_type, oid), root_id: parent(row.root_str),
        parent_id: parent(row.parent_str), author_id: mid, text: row.content.message, created_at: time(row.ctime),
      } }, 500);
    }
  }
  function owned(operation: string, params: BiliParams, data: BiliRow, account: string) {
    // The favorites page first asks for a placeholder folder, which answers with null data.
    if (operation === "x.v3.fav.resource.list") return data !== null && id(data?.info?.mid, "mid") === account;
    const folders = operation === "x.v3.fav.folder.created.list-all";
    if (!folders && !operation.startsWith("x.space.") && operation !== "x.relation.followings") return true;
    const keys = folders ? ["up_mid"] : ["vmid", "mid", "up_mid"];
    const found = keys.filter(k => params[k] !== undefined);
    if (!found.length) throw new BiliMismatch(keys[0]);
    return found.every(k => id(params[k], k) === account);
  }
  function project(operation: string, p: BiliParams, data: BiliRow, account: string): BiliRow | undefined {
    const out: BiliRow = {};
    const param = (key: string) => id(p[key], key);
    if (!owned(operation, p, data, account)) return;
    const add = (field: string, row: BiliRow) => (out[field] ??= []).push(row);
    const addMedia = (key: string, row: BiliRow) => {
      const media = video(key, row);
      add("media", media);
      if (media.author_id) add("users", user(media.author_id, row.owner?.name ?? row.upper?.name ?? row.author_name));
    };
    const list = (name: string, firstPage = !p.pn || p.pn === "1") => {
      const keys: string[] = [];
      Object.assign(out, { list: name, firstPage, keys });
      return keys;
    };
    const action = (name: string, fields: BiliRow) => add("actions", { action: name, ...fields });
    const av = () => "av:" + param("aid");
    switch (operation) {
      case "x.web-interface.wbi.view.detail": {
        const key = detail(biliRequired(data?.View, "View"), data.Tags);
        if (related.has(key)) attach(out, key);
        break;
      }
      case "x.web-interface.archive.relation": {
        const aid = biliId(p.aid) ?? (p.bvid && [...details].find(([, v]) => v.media[0].bvid === p.bvid)?.[0].slice(3));
        const media_key = "av:" + id(aid, "aid");
        const liked = biliRequired(bool(data?.like), "like");
        const coins = biliRequired(number(data.coin), "coin");
        const favorited = biliRequired(bool(data.favorite), "favorite");
        if (liked || coins || favorited || related.has(media_key)) attach(out, media_key);
        const attention = bool(data.attention);
        const author = details.get(media_key)?.media[0].author_id;
        if (attention !== undefined && author) add("follows", { target: "mid:" + author, present: attention });
        add("engagements", { media_key, liked, coins, favorited, attention: author ? undefined : attention });
        break;
      }
      case "x.web-interface.archive.like": {
        const media_key = av();
        if (p.like !== "1" && p.like !== "2") throw new BiliMismatch("like");
        action(p.like === "1" ? "like" : "unlike", { media_key });
        add("engagements", { media_key, liked: p.like === "1" });
        attach(out, media_key);
        break;
      }
      case "x.web-interface.coin.add":
      case "x.web-interface.archive.like.triple": {
        const media_key = av();
        const triple = operation.endsWith(".triple");
        const succeeded = (field: string) => {
          if (typeof data?.[field] !== "boolean") throw new BiliMismatch(field);
          return data[field] === true;
        };
        const like = triple ? succeeded("like") : biliRequired(bool(data?.like), "like");
        const coin = !triple || succeeded("coin");
        const fav = triple && succeeded("fav");
        if (!like && !coin && !fav) break;
        const coins = coin ? positive(triple ? data.multiply : Number(p.multiply)) : undefined;
        if (coin && (!coins || coins > 2)) throw new BiliMismatch("multiply");
        if (triple && like) action("like", { media_key });
        if (coin) action("coin", { media_key, coins });
        if (fav) action("favorite", { media_key });
        add("engagements", { media_key, coin_delta: coins, liked: like || undefined, favorited: fav || undefined });
        attach(out, media_key);
        break;
      }
      case "x.v3.fav.resource.deal": {
        const media_key = favKey(param("type"), param("rid"));
        for (const [field, present] of [["add_media_ids", true], ["del_media_ids", false]] as const) {
          if (!p[field]) continue;
          for (const folder of new Set(p[field].split(","))) {
            const folder_id = id(folder, field);
            action(present ? "favorite" : "unfavorite", { media_key, folder_id });
            add("items", { folder_id, media_key, present });
          }
        }
        if (!out.items) throw new BiliMismatch("add_media_ids");
        if (p.add_media_ids) add("engagements", { media_key, favorited: true });
        attach(out, media_key);
        break;
      }
      case "x.relation.modify":
      case "pgc.web.follow.add":
      case "pgc.web.follow.del": {
        const season = operation.startsWith("pgc.");
        if (!season && !p.act) throw new BiliMismatch("act");
        if (!season && p.act !== "1" && p.act !== "2") return;
        const target = season ? "pgc:" + param("season_id") : "mid:" + param("fid");
        const following = season ? operation.endsWith(".add") : p.act === "1";
        action((following ? "follow" : "unfollow") + (season ? "_season" : ""), { target });
        add("follows", { target, present: following });
        break;
      }
      case "x.v2.reply.wbi.main":
      case "x.v2.reply.reply": {
        if (!data || !("replies" in data || "root" in data || "top_replies" in data)) throw new BiliMismatch("replies");
        const top = [data.root, data.top?.upper, data.top?.admin, data.top?.vote].filter(Boolean);
        for (const r of [...top, ...rows(data.top_replies ?? [], "top_replies"), ...rows(data.replies ?? [], "replies")]) {
          cacheReply(r, p);
          for (const child of rows(r.replies ?? [], "replies")) cacheReply(child, p);
        }
        break;
      }
      case "x.v2.reply.add":
      case "x.v2.reply.del": {
        const oid = param("oid");
        const oid_type = Number(param("type"));
        const media_key = commentKey(oid_type, oid);
        if (operation.endsWith(".del")) {
          const comment_id = param("rpid");
          replies.delete(comment_id);
          action("comment_delete", { media_key, comment_id });
          break;
        }
        const r = data?.reply;
        const rpid = id(text(data?.rpid_str ?? r?.rpid_str), "rpid_str");
        const root_id = commentId(data.root_str ?? r?.root_str, "root_str");
        const parent_id = commentId(data.parent_str ?? r?.parent_str, "parent_str");
        const parent = replies.get(parent_id);
        if (parent && parent.comment.oid === oid && parent.comment.oid_type === oid_type) {
          add("comments", parent.comment);
          add("users", parent.user);
        }
        add("comments", { rpid, oid, oid_type, media_key, root_id, parent_id, author_id: account,
          text: biliRequired(text(r?.content?.message) ?? p.message, "message"), created_at: time(r?.ctime) });
        action(parent_id || root_id ? "reply" : "comment", { media_key, comment_id: rpid });
        attach(out, media_key);
        break;
      }
      case "x.web-interface.history.cursor": {
        const keys = list("history", !Number(p.max) && !Number(p.view_at));
        const all = rows(data?.list, "list");
        out.history = [];
        out.historyEnd = !all.length || data.has_more === false;
        for (const row of all) {
          const h = biliRequired(row.history, "history");
          const business = biliRequired(text(h.business), "business");
          if (business === "live") continue;
          const oid = id(h.oid, "oid");
          const epid = biliId(h.epid);
          const media_key = business === "archive" ? "av:" + oid : business === "article" || business === "article-list" ?
            "cv:" + (biliId(h.cid) && business === "article-list" ? h.cid : oid) :
            business === "pgc" && epid ? "ep:" + epid : undefined;
          keys.push(business + ":" + oid);
          const cid = biliId(h.cid);
          const page = positive(h.page);
          add("history", { oid, business, media_key, cid, page, viewed_at: biliRequired(time(row.view_at), "view_at"),
            progress_ms: ms(row.progress), finished: row.progress === -1 ? true : number(row.progress) !== undefined ? false : undefined,
            device_type: number(h.dt) });
          if (media_key) {
            addMedia(media_key, row);
            if (cid && !media_key.startsWith("cv:")) add("parts", { cid, media_key, page, title: text(h.part) || undefined });
          }
        }
        break;
      }
      case "x.v3.fav.folder.created.list-all": {
        const keys = list("folders");
        out.folders = [];
        for (const f of rows(data?.list === null && data.count === 0 ? [] : data?.list, "list")) {
          if (f.mid != null && id(f.mid, "mid") !== account) return;
          const folder_id = id(f.id, "id");
          keys.push(folder_id);
          add("folders", { folder_id, name: biliRequired(text(f.title), "title"),
            private: number(f.attr) === undefined ? undefined : !!(f.attr & 1), media_count: number(f.media_count),
            default: bool(f.is_default) ?? (number(f.attr) === undefined ? undefined : !(f.attr & 2)) });
        }
        break;
      }
      case "x.v3.fav.resource.list": {
        const folder_id = id(data.info.id ?? p.media_id, "media_id");
        if (p.media_id && p.media_id !== folder_id) throw new BiliMismatch("media_id");
        const keys = list("folder");
        out.folderId = folder_id;
        const f = data.info;
        if (text(f.title)) add("folders", { folder_id, name: f.title, media_count: number(f.media_count),
          private: number(f.attr) === undefined ? undefined : !!(f.attr & 1) });
        for (const r of rows(data.medias === null && (f.media_count === 0 || data.has_more === false) ? [] : data.medias, "medias")) {
          const media_key = favKey(id(r.type, "type"), id(r.id, "id"));
          keys.push(media_key);
          addMedia(media_key, r);
          add("items", { folder_id, media_key, present: true, favorited_at: time(r.fav_time) });
          add("engagements", { media_key, favorited: true });
        }
        break;
      }
      case "x.space.like.video":
      case "x.space.coin.video": {
        const likes = operation === "x.space.like.video";
        const keys = list(likes ? "likes" : "coins");
        if (data === null) { out.invisible = true; break; }
        for (const r of rows(Array.isArray(data) ? data : data?.list, "list")) {
          const media_key = "av:" + id(r.aid, "aid");
          keys.push(media_key);
          addMedia(media_key, r);
          add("engagements", likes ? { media_key, liked: true } :
            { media_key, coins: r.coins === 1 || r.coins === 2 ? r.coins : undefined, coined_at: time(r.time) });
        }
        break;
      }
      case "x.space.bangumi.follow.list":
      case "x.relation.followings": {
        const seasons = operation.startsWith("x.space.");
        const keys = list(seasons ? "seasons" : "followings");
        for (const r of rows(data?.list === null && data.total === 0 ? [] : data?.list, "list")) {
          const n = seasons ? id(r.season_id, "season_id") : id(r.mid, "mid");
          const target = (seasons ? "pgc:" : "mid:") + n;
          keys.push(target);
          add("follows", { target, present: true, followed_at: seasons ? undefined : time(r.mtime) });
          if (seasons) add("media", { media_key: target, season_id: n, title: text(r.title) || undefined, description: text(r.evaluate) });
          else add("users", user(n, r.uname));
        }
        break;
      }
      case "x.msgfeed.reply":
      case "x.msgfeed.at": {
        const kind = operation.endsWith(".at") ? "at" : "reply";
        const keys = list(kind, !Number(p.id) && !Number(p.reply_time ?? p.at_time));
        const entries = data?.items ?? data?.total?.items;
        const all = rows(entries, "items");
        for (const r of [...rows(data.latest?.items ?? [], "items"), ...all]) {
          const message_id = id(r.id, "id");
          if (keys.includes(message_id)) continue;
          const item = biliRequired(r.item, "item");
          const sender_id = biliId(r.user?.mid);
          const oid = biliId(item.subject_id ?? item.oid);
          const oid_type = number(item.business_id ?? item.oid_type);
          const media_key = commentKey(oid_type, oid);
          keys.push(message_id);
          if (sender_id) add("users", user(sender_id, r.user.nickname ?? r.user.uname));
          const title = text(item.title);
          if (media_key) add("media", { media_key, title: title || undefined });
          add("messages", { kind, message_id, sender_id, happened_at: time(r.reply_time ?? r.at_time),
            oid, oid_type, media_key, source_id: biliId(item.source_id), target_id: biliId(item.target_id),
            root_id: item.root_id === 0 ? "" : biliId(item.root_id), source_text: text(item.source_content),
            // The comment replied to is the thread root unless the reply went to a nested one.
            target_text: text(item.target_reply_content) ||
              (item.root_id && item.root_id === item.target_id ? text(item.root_reply_content) : undefined) || undefined, title });
        }
        break;
      }
    }
    return out;
  }
  return { project, detail, attach, owned, clear() { details.clear(); replies.clear(); related.clear(); } };
}
