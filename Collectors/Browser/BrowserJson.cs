using System.Text.Json;
using System.Text.Json.Serialization;

namespace Orisumi.Collectors.Browser;

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(BrowserDatabase.Hello))]
[JsonSerializable(typeof(BrowserDatabase.Delivery))]
[JsonSerializable(typeof(BrowserDatabase.Reply))]
[JsonSerializable(typeof(BrowserDatabase.Config))]
[JsonSerializable(typeof(BrowserDatabase.DeliveryProgress))]
[JsonSerializable(typeof(BrowserDatabase.SnapshotProgress))]
[JsonSerializable(typeof(HistoryDatabase.Progress))]
internal sealed partial class BrowserJson : JsonSerializerContext;
