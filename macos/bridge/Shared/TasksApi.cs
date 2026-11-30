using System.Text.Json;
using AgentIsland.Core;
using AgentIsland.Model;

namespace AgentIsland.Bridge;

/// 悬浮卡的任务树，给 Electron 小样用：{"method":"tasks","id":"claude"}。
/// 和 Windows 卡一样经 StatusTaskRows.Build 走折叠和状态规则；`card` 的返回形状不动（Swift 的 --self-test 在解码它）。
/// 行里只有任务名和状态词，和 Windows 卡显示的一样，不带路径。
public static class TasksApi
{
    public static string Tasks(JsonElement request)
    {
        var provider = request.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String
            ? DisplayProviders.Parse(id.GetString()) : null;
        if (provider is not { } character) return Json.Write(json => json.WriteString("error", "missing id"));
        var pixel = DrawerStore.Shared.Theme == CharacterTheme.Pixel;
        var monitor = ActivityMonitor.Shared;
        var sessions = monitor.Sessions.Where(s => s.Tool.ToDisplayProvider().Character() == character).ToList();
        SessionMetricsStore.Shared.Refresh(sessions);
        var phases = new Dictionary<string, PhaseReading>(monitor.Phases, StringComparer.Ordinal);
        var rows = StatusTaskRows.Build(sessions, phases, DateTimeOffset.UtcNow, pixel, SessionMetricsStore.Shared.Snapshot());
        var quota = StatusTaskRows.Quota(character);
        return Json.Write(json =>
        {
            json.WriteString("id", character.RawValue());
            json.WriteString("summary", StatusTaskRows.Summary(rows));
            json.WriteBoolean("loading", !monitor.HasScanned);
            if (quota is not null)
            {
                json.WriteStartObject("quota");
                json.WriteBoolean("stale", quota.Stale);
                json.WriteStartArray("windows");
                foreach (var window in quota.Windows)
                {
                    json.WriteStartObject();
                    json.WriteString("label", window.Label);
                    json.WriteString("value", window.Value);
                    if (window.Used is { } used) json.WriteNumber("used", used);
                    json.WriteBoolean("warn", window.Warn);
                    json.WriteEndObject();
                }
                json.WriteEndArray();
                json.WriteEndObject();
            }
            json.WriteStartArray("rows");
            foreach (var row in rows)
            {
                json.WriteStartObject();
                json.WriteString("id", row.Id);
                json.WriteString("kind", row.Kind switch
                {
                    StatusRowKind.MoreSubtasks => "moreSubtasks",
                    StatusRowKind.MoreConversations => "moreConversations",
                    _ => "task",
                });
                json.WriteNumber("depth", row.Depth);
                json.WriteString("name", row.Name);
                json.WriteString("state", row.State switch
                {
                    StatusTaskState.NeedsYou => "needsYou",
                    StatusTaskState.Error => "error",
                    StatusTaskState.Done => "done",
                    _ => "running",
                });
                json.WriteString("word", row.Word);
                if (row.Activity is { } activity) json.WriteString("activity", activity);
                if (row.Object is { } obj) json.WriteString("object", obj);
                if (row.Metrics is { } metrics)
                {
                    json.WriteStartObject("metrics");
                    if (metrics.CachePercent is { } cache) json.WriteNumber("cache", cache);
                    if (metrics.Speed is { } speed) json.WriteString("speed", speed);
                    json.WriteEndObject();
                }
                json.WriteEndObject();
            }
            json.WriteEndArray();
        });
    }
}
