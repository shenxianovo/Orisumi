import { report } from "./browser-connection.js";
import type { ListSummary, Send, SitePolicy, SyncQueue } from "./sync.js";

type Folder = { folder_id: string; name: string; media_count?: number; default?: boolean };
type Data = {
  account?: string;
  operation?: string;
  list?: string;
  keys?: string[];
  firstPage?: boolean;
  invisible?: boolean;
  history?: { viewed_at: number }[];
  historyEnd?: boolean;
  folders?: Folder[];
  folderId?: string;
  issues?: { evidence: string }[];
};
type Progress = { through?: number; counts: Record<string, number>; rotated?: string };

const operations = {
  history: "x.web-interface.history.cursor",
  likes: "x.space.like.video",
  coins: "x.space.coin.video",
  seasons: "x.space.bangumi.follow.list",
  followings: "x.relation.followings",
  folders: "x.v3.fav.folder.created.list-all",
  folder: "x.v3.fav.resource.list",
};
type List = keyof typeof operations;

const policy: SitePolicy = {
  stopOn(_, signal) {
    if (signal.evidence === "risk_blocked") return { error: "risk_blocked", result: "risk_blocked" };
  },
  scrollTimeoutMs: 5_000,
  scroll: () => {
    // Let the page render the previous response before requesting another page.
    setTimeout(() => window.scrollTo(0, document.documentElement.scrollHeight), 500);
  },
};

// Reserve one slot for a different unchanged folder each time. Newly seen folders
// have no successful count yet and stay in the changed set until actually read.
function selectFolders(folders: Folder[], progress: Progress) {
  const first = folders.find(f => f.default) ?? folders[0];
  const rest = folders.filter(f => f !== first);
  const changed = (f: Folder) => f.media_count === undefined || progress.counts[f.folder_id] !== f.media_count;
  const unchanged = rest.filter(f => !changed(f));
  const previous = unchanged.findIndex(f => f.folder_id === progress.rotated);
  const check = unchanged[(previous + 1) % unchanged.length];
  const selected = first ? [first, ...rest.filter(changed)].slice(0, check ? 9 : 10) : [];
  if (check) selected.push(check);
  return { selected, check };
}

export function bilibiliCapture(send: Send, queue: SyncQueue) {
  let account: string | undefined;
  let saving: Promise<void> | undefined;
  function loadAccount() {
    return saving ??= chrome.storage.local.get<{ bilibiliAccount?: string }>("bilibiliAccount")
      .then(saved => { account = saved.bilibiliAccount; });
  }

  function observe(tabId: number, kind: string, data: Data, observedAt?: number) {
    site.observe(tabId, kind, data, observedAt);
    if (kind === "logout" || kind === "observation" && data.account) {
      const id = kind === "logout" ? undefined : data.account;
      saving = loadAccount().then(async () => {
        if (id === account) return;
        account = id;
        if (id) await chrome.storage.local.set({ bilibiliAccount: id });
        else await chrome.storage.local.remove("bilibiliAccount");
      }).catch(report);
    }
  }

  const site = queue.site<Data>("bilibili", send, policy, async run => {
    await loadAccount();
    const id = account;
    if (!await run.start(id)) return;
    const key = "bilibiliProgress:" + id;
    const progress = (await chrome.storage.local.get<Record<string, Progress>>(key))[key] ?? { counts: {} };
    const save = () => chrome.storage.local.set({ [key]: progress });
    const home = "https://space.bilibili.com/" + id;
    const delay = () => run.wait(() => false, 2000 + Math.floor(Math.random() * 2001));

    function complete(summary: ListSummary, list: List, response?: Data) {
      if (!response) {
        summary.error ??= "timeout";
        run.fail(operations[list]);
        return false;
      }
      if (response.invisible) {
        summary.error = "invisible";
        return false;
      }
      if (response.issues?.some(i => i.evidence === "schema_broken")) {
        summary.error = "schema_broken";
        run.fail(operations[list], "schema_broken");
        return false;
      }
      summary.ok = true;
      delete summary.error;
      summary.pages++;
      summary.posts += response.keys?.length ?? 0;
      if (summary.posts && run.result === "empty") run.result = "anchor_reached";
      return true;
    }

    async function history() {
      const summary = run.summary("history");
      const pages: Data[] = [];
      await run.open("https://www.bilibili.com/history", (_, data) => {
        if (data.list === "history" && data.firstPage === !pages.length && pages.length < 5) pages.push(data);
      });
      await run.wait(() => !!pages.length);
      const through = progress.through;
      let latest = through;
      const advance = () => { progress.through = latest; return save(); };
      for (let index = 0; index < 5; index++) {
        if (index && !pages[index]) await run.scroll(() => !!pages[index]);
        const page = pages[index];
        if (index && !page) break;
        if (!complete(summary, "history", page)) return;
        const times = page.history!.map(row => row.viewed_at);
        if (times.length) latest = Math.max(latest ?? 0, ...times);
        // Include the entire boundary second, even when it spans consecutive pages.
        if (page.historyEnd || through !== undefined && times.some(t => t < through)) return advance();
      }
      // A background tab may load only the first page, and every run starts from the newest
      // entry, so a later one can't get further back either. Record the gap once and go on from here.
      if (through !== undefined) run.result = "anchor_missing";
      await advance();
    }
    await history();

    const received = new Map<List, Data>();
    function collect(_: string, data: Data) {
      if (data.list && data.firstPage !== false && !received.has(data.list as List))
        received.set(data.list as List, data);
    }
    async function read(url: string, ...lists: List[]) {
      await delay();
      const rows = lists.map(list => run.summary(list));
      await run.open(url, collect);
      await run.wait(() => lists.every(list => received.has(list)));
      lists.forEach((list, i) => complete(rows[i], list, received.get(list)));
    }
    await read(home, "likes", "coins");
    if (!received.has("seasons")) await read(home + "/bangumi", "seasons");
    else complete(run.summary("seasons"), "seasons", received.get("seasons"));
    await read(home + "/relation/follow", "followings");

    // A visit to the favorites tab can load the catalog and the default folder
    // together. Match by actual folder ID regardless of response order.
    const base = home + "/favlist";
    if (!received.has("folders")) {
      await delay();
      const row = run.summary("folders");
      await run.open(base + "?ftype=create", collect);
      await run.wait(() => received.has("folders") &&
        (!received.get("folders")!.folders?.length || received.has("folder")));
      if (!complete(row, "folders", received.get("folders"))) return;
    } else if (!complete(run.summary("folders"), "folders", received.get("folders"))) return;

    const { selected, check } = selectFolders(received.get("folders")!.folders!, progress);
    for (const folder of selected) {
      const fid = folder.folder_id;
      const row = run.summary("folder", folder.name);
      let page = received.get("folder")?.folderId === fid ? received.get("folder") : undefined;
      if (!page) {
        await delay();
        await run.open(base + "?fid=" + fid + "&ftype=create", (_, data) => {
          if (data.list === "folder" && data.folderId === fid && data.firstPage && !page) page = data;
        });
        await run.wait(() => !!page);
      }
      if (!complete(row, "folder", page)) continue;
      if (folder.media_count !== undefined) progress.counts[fid] = folder.media_count;
      if (folder === check) progress.rotated = fid;
      await save();
    }
  });

  async function status() {
    await loadAccount();
    return { account, ...await site.status() };
  }
  return { ...site, observe, status };
}
