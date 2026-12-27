using System.CommandLine;
using Orisumi.Capture.Hosting;
using Orisumi.Collectors.Sync;
using Orisumi.Core;

var store = CollectorCommand.StoreOption();
var capture = new Command("capture", "持续监听并按计划同步观测库。");
capture.SetAction((result, token) => CaptureLifetime.Run(stop =>
    SyncService.Watch(Instance.Open(result.GetValue(store) ?? Instance.DefaultRoot()), stop), token));
var peer = new Option<string?>("--peer");
var wait = new Option<bool>("--wait") { Description = "每个对端同步会话忙时，最多等待 90 秒再试。" };
var now = new Command("now", "立即与对端同步。") { peer, wait };
now.SetAction((result, token) => SyncService.Now(Instance.Open(result.GetValue(store) ?? Instance.DefaultRoot()),
    result.GetValue(peer), Console.Out, token, result.GetValue(wait)));
var root = CollectorCommand.Create(SyncEngine.Collector, "Orisumi · 设备间同步", store, ["capture"]);
root.Add(capture);
root.Add(now);
return await CollectorCommand.Run(root, args);
