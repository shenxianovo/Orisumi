#:project ../../../Shared/Capture/Orisumi.Capture.csproj
#:property PublishAot=false

using System.Diagnostics;
using System.Text.Json.Nodes;
using Orisumi.Capture.Schemas;

// Keep the MAIN-world hook self-contained. Each extension injects it at document_start.
var output = args switch
{
    [] => "bin/extension",
    ["--outDir", var directory] => directory,
    _ => throw new ArgumentException("Expected [--outDir directory]")
};
using var tsc = Process.Start(new ProcessStartInfo("node")
{
    ArgumentList = { "node_modules/typescript/bin/tsc", "--outDir", output }
})!;
tsc.WaitForExit();
if (tsc.ExitCode != 0) return tsc.ExitCode;
// Content scripts are classic scripts. Keep the shared checks local to each bridge.
var checks = Path.Combine(output, "bridge-checks.js");
var shared = File.ReadAllText(checks);
foreach (var site in new[] { "x", "bilibili" })
{
    var bridge = Path.Combine(output, $"{site}-bridge.js");
    File.WriteAllText(bridge, $"(() => {{\n{shared}\n{File.ReadAllText(bridge)}\n}})();\n");
}
File.Delete(checks);

var operations = new JsonArray(DriftSchemas.X.Variants.Where(v => v.Path == "operation" && !v.IsIgnored)
    .Select(v => (JsonNode)v.Value).ToArray());
var actions = new JsonArray(DriftSchemas.XActions.Select(a => new JsonArray(a.Operation, new JsonArray(a.Action, a.Result))).ToArray());
var page = Path.Combine(output, "x-page.js");
File.WriteAllText(page, $"((xOperations, xActions) => {{\n{File.ReadAllText(page)}\n}})({operations.ToJsonString()}, {actions.ToJsonString()});\n");
var endpoints = new JsonArray(DriftSchemas.Bilibili.Variants.Where(v => v.Path == "endpoint")
    .Select(v => new JsonArray(v.Value, v.IsIgnored)).ToArray());
var bilibili = Path.Combine(output, "bilibili-page.js");
var player = File.ReadAllText(Path.Combine(output, "bilibili-player.js"));
var facts = File.ReadAllText(Path.Combine(output, "bilibili-facts.js"));
File.WriteAllText(bilibili, $"((bilibiliEndpoints) => {{\n{player}\n{facts}\n{File.ReadAllText(bilibili)}\n}})({endpoints.ToJsonString()});\n");
return 0;
