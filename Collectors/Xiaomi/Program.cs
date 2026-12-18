using System.CommandLine;
using Orisumi.Capture.Hosting;
using Orisumi.Collectors.Xiaomi;
using Orisumi.Core;

var store = CollectorCommand.StoreOption();
var root = CollectorCommand.Create(XiaomiCollector.Collector, "Orisumi · 小米运动健康（中国大陆）", store, ["capture"]);
var login = new Command("login", "扫码登录小米账号，在本机钥匙串保存运动健康会话并启用采集。");
login.SetAction((result, token) => Login.Run(Instance.Open(result.GetValue(store) ?? Instance.DefaultRoot()), token));
var capture = new Command("capture", "从小米运动健康云补读并持续采集。");
capture.SetAction((result, token) => CaptureLifetime.Run(stop =>
    XiaomiCollector.Watch(new Store(result.GetValue(store) ?? Instance.DefaultRoot()), stop), token));
root.Add(login);
root.Add(capture);
return await CollectorCommand.Run(root, args);
