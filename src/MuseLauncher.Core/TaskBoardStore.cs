using System.Globalization;
using System.Text;
using System.Text.Json;

namespace MuseLauncher.Core;

public enum TaskBriefState
{
    Running = 0,
    NeedsReview = 1,
    Completed = 2,
}

public sealed record TaskBrief(
    string Key,
    long AccountId,
    string ChatUrl,
    string Title,
    string Summary,
    TaskBriefState State,
    long StartedAtMs,
    long UpdatedAtMs,
    long CompletedAtMs,
    bool Evicted = false);

public sealed record TaskBoardSnapshot(
    IReadOnlyList<TaskBrief> Tasks,
    int RunningCount,
    int NeedsReviewCount,
    int CompletedCount)
{
    public int ActiveCount => RunningCount + NeedsReviewCount;
    public int TotalCount => Tasks.Count;
}

public sealed record ParsedTaskEvent(
    string Type,
    string Url,
    string Title,
    string Summary);

/// <summary>
/// 跨账号主任务面板状态存储：汇总各账号发起的聊天任务（进行中 / 待审核 / 已完成）。
/// 支持首页 "/" 到具体对话 "/chat/..." 的无缝 key 迁移、去重及上限裁剪。
/// </summary>
public sealed class TaskBoardStore
{
    public const int MaxTasks = 50;
    private const long HomeToChatMigrationWindowMs = 15_000;

    private readonly object gate = new();
    private readonly Dictionary<string, TaskBrief> tasks = new(StringComparer.Ordinal);

    public static string NormalizeChatUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return "";
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)) return "";
        if (uri.Scheme is not ("http" or "https")) return "";
        var host = uri.Host.TrimEnd('.').ToLowerInvariant();
        if (string.IsNullOrEmpty(host)) return "";
        var path = uri.AbsolutePath;
        if (string.IsNullOrEmpty(path)) path = "/";
        else if (path.Length > 1) path = path.TrimEnd('/');
        var portPart = uri.IsDefaultPort ? "" : ":" + uri.Port;
        return $"{uri.Scheme.ToLowerInvariant()}://{host}{portPart}{path}";
    }

    public static string BuildKey(long accountId, string? chatUrl)
    {
        var normalized = NormalizeChatUrl(chatUrl);
        if (string.IsNullOrEmpty(normalized)) return $"{accountId}:/";
        var uri = new Uri(normalized);
        return $"{accountId}:{uri.Scheme}://{uri.Authority}{uri.AbsolutePath}";
    }

    private static bool IsRootHomeUrl(string? chatUrl)
    {
        var normalized = NormalizeChatUrl(chatUrl);
        if (string.IsNullOrEmpty(normalized)) return true;
        return Uri.TryCreate(normalized, UriKind.Absolute, out var uri) && uri.AbsolutePath == "/";
    }

    public static ParsedTaskEvent? ParseEventJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.String)
            {
                var inner = root.GetString();
                if (string.IsNullOrWhiteSpace(inner)) return null;
                using var innerDoc = JsonDocument.Parse(inner);
                return ParseEventElement(innerDoc.RootElement);
            }
            return ParseEventElement(root);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static ParsedTaskEvent? ParseEventElement(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return null;
        if (!root.TryGetProperty("__museTask", out var marker) || marker.ValueKind != JsonValueKind.True)
            return null;
        if (!root.TryGetProperty("type", out var typeProp) || typeProp.ValueKind != JsonValueKind.String)
            return null;
        var type = (typeProp.GetString() ?? "").Trim().ToLowerInvariant();
        if (type is not ("started" or "progress" or "review" or "completed"))
            return null;

        var url = root.TryGetProperty("url", out var urlProp) && urlProp.ValueKind == JsonValueKind.String
            ? urlProp.GetString() ?? ""
            : "";
        var title = root.TryGetProperty("title", out var titleProp) && titleProp.ValueKind == JsonValueKind.String
            ? titleProp.GetString() ?? ""
            : "";
        var summary = root.TryGetProperty("summary", out var summaryProp) && summaryProp.ValueKind == JsonValueKind.String
            ? summaryProp.GetString() ?? ""
            : "";
        return new ParsedTaskEvent(type, url, title, summary);
    }

    public bool ReportEvent(
        long accountId,
        string eventType,
        string? chatUrl,
        string? title,
        string? summary,
        long nowMs)
    {
        if (accountId <= 0 || string.IsNullOrWhiteSpace(eventType)) return false;
        var type = eventType.Trim().ToLowerInvariant();
        var cleanUrl = NormalizeChatUrl(chatUrl);
        var hasMuseUrl = MuseUrlHelper.IsMusePage(cleanUrl);
        var cleanTitle = TruncateText(title, 48);
        var cleanSummary = TruncateText(summary, 80);

        lock (gate)
        {
            switch (type)
            {
                case "started":
                {
                    if (!hasMuseUrl) return false;
                    var key = BuildKey(accountId, cleanUrl);
                    var migrated = TryFindRecentHomeTask(accountId, cleanUrl, nowMs);
                    if (migrated != null && migrated.Key != key)
                    {
                        tasks.Remove(migrated.Key);
                        var resolvedTitle = !string.IsNullOrEmpty(cleanTitle) ? cleanTitle : migrated.Title;
                        tasks[key] = migrated with
                        {
                            Key = key,
                            ChatUrl = cleanUrl,
                            Title = string.IsNullOrEmpty(resolvedTitle) ? "新对话任务" : resolvedTitle,
                            Summary = string.IsNullOrEmpty(cleanSummary) ? "正在生成回复…" : cleanSummary,
                            State = TaskBriefState.Running,
                            UpdatedAtMs = nowMs,
                            CompletedAtMs = 0,
                            Evicted = false,
                        };
                        return true;
                    }

                    tasks.TryGetValue(key, out var existing);
                    var finalTitle = !string.IsNullOrEmpty(cleanTitle)
                        ? cleanTitle
                        : (existing != null && !string.IsNullOrEmpty(existing.Title) ? existing.Title : "新对话任务");
                    tasks[key] = new TaskBrief(
                        Key: key,
                        AccountId: accountId,
                        ChatUrl: cleanUrl,
                        Title: finalTitle,
                        Summary: string.IsNullOrEmpty(cleanSummary) ? "正在生成回复…" : cleanSummary,
                        State: TaskBriefState.Running,
                        StartedAtMs: existing != null && existing.State != TaskBriefState.Completed ? existing.StartedAtMs : nowMs,
                        UpdatedAtMs: nowMs,
                        CompletedAtMs: 0,
                        Evicted: false);
                    TrimIfNeeded();
                    return true;
                }

                case "progress":
                {
                    if (!hasMuseUrl) return false;
                    var key = BuildKey(accountId, cleanUrl);
                    var target = FindActiveTask(accountId, key) ?? TryFindRecentHomeTask(accountId, cleanUrl, nowMs);
                    if (target == null) return false;
                    if (target.Key != key) tasks.Remove(target.Key);
                    tasks[key] = target with
                    {
                        Key = key,
                        ChatUrl = cleanUrl,
                        Summary = !string.IsNullOrEmpty(cleanSummary) ? cleanSummary : target.Summary,
                        State = TaskBriefState.Running,
                        UpdatedAtMs = nowMs,
                        Evicted = false,
                    };
                    return true;
                }

                case "review":
                {
                    var key = hasMuseUrl ? BuildKey(accountId, cleanUrl) : "";
                    var target = (!string.IsNullOrEmpty(key) ? FindActiveTask(accountId, key) : null)
                        ?? (hasMuseUrl ? TryFindRecentHomeTask(accountId, cleanUrl, nowMs) : null)
                        ?? FindLatestActiveTask(accountId);

                    if (target == null)
                    {
                        if (!hasMuseUrl) return false;
                        tasks[key] = new TaskBrief(
                            Key: key,
                            AccountId: accountId,
                            ChatUrl: cleanUrl,
                            Title: string.IsNullOrEmpty(cleanTitle) ? "等待审批" : cleanTitle,
                            Summary: string.IsNullOrEmpty(cleanSummary) ? "等待审核确认" : cleanSummary,
                            State: TaskBriefState.NeedsReview,
                            StartedAtMs: nowMs,
                            UpdatedAtMs: nowMs,
                            CompletedAtMs: 0,
                            Evicted: false);
                        TrimIfNeeded();
                        return true;
                    }

                    var finalKey = !string.IsNullOrEmpty(key) && target.Key != key && IsRootHomeUrl(target.ChatUrl) && !IsRootHomeUrl(cleanUrl)
                        ? key
                        : target.Key;
                    if (finalKey != target.Key) tasks.Remove(target.Key);
                    tasks[finalKey] = target with
                    {
                        Key = finalKey,
                        ChatUrl = finalKey != target.Key ? cleanUrl : target.ChatUrl,
                        State = TaskBriefState.NeedsReview,
                        Summary = string.IsNullOrEmpty(cleanSummary) ? "等待审核确认" : cleanSummary,
                        UpdatedAtMs = nowMs,
                        Evicted = false,
                    };
                    return true;
                }

                case "completed":
                {
                    var key = hasMuseUrl ? BuildKey(accountId, cleanUrl) : "";
                    var target = (!string.IsNullOrEmpty(key) ? FindActiveTask(accountId, key) : null)
                        ?? (hasMuseUrl ? TryFindRecentHomeTask(accountId, cleanUrl, nowMs) : null)
                        ?? FindLatestActiveTask(accountId);
                    if (target == null) return false;

                    var finalKey = !string.IsNullOrEmpty(key) && target.Key != key && IsRootHomeUrl(target.ChatUrl) && !IsRootHomeUrl(cleanUrl)
                        ? key
                        : target.Key;
                    if (finalKey != target.Key) tasks.Remove(target.Key);
                    tasks[finalKey] = target with
                    {
                        Key = finalKey,
                        ChatUrl = finalKey != target.Key ? cleanUrl : target.ChatUrl,
                        State = TaskBriefState.Completed,
                        Summary = !string.IsNullOrEmpty(cleanSummary) ? cleanSummary : "回复已完成",
                        UpdatedAtMs = nowMs,
                        CompletedAtMs = nowMs,
                        Evicted = false,
                    };
                    TrimIfNeeded();
                    return true;
                }

                default:
                    return false;
            }
        }
    }

    public bool Remove(string key)
    {
        if (string.IsNullOrEmpty(key)) return false;
        lock (gate) return tasks.Remove(key);
    }

    public int ClearAll()
    {
        lock (gate)
        {
            var count = tasks.Count;
            tasks.Clear();
            return count;
        }
    }

    public int RemoveByAccount(long accountId)
    {
        lock (gate)
        {
            var keys = tasks.Values.Where(t => t.AccountId == accountId).Select(t => t.Key).ToList();
            foreach (var k in keys) tasks.Remove(k);
            return keys.Count;
        }
    }

    public void MarkEvicted(long accountId)
    {
        lock (gate)
        {
            foreach (var entry in tasks.Values.Where(t => t.AccountId == accountId && t.State != TaskBriefState.Completed).ToList())
            {
                tasks[entry.Key] = entry with
                {
                    Evicted = true,
                    Summary = "页面已休眠回收，点击查看最新状态",
                };
            }
        }
    }

    public bool HasRunningTask(long accountId)
    {
        lock (gate)
        {
            return tasks.Values.Any(t =>
                t.AccountId == accountId && !t.Evicted && t.State != TaskBriefState.Completed);
        }
    }

    public TaskBoardSnapshot Snapshot()
    {
        lock (gate)
        {
            var ordered = tasks.Values
                .OrderBy(t => SortRank(t.State))
                .ThenByDescending(t => t.UpdatedAtMs)
                .ToArray();
            var running = 0;
            var review = 0;
            var completed = 0;
            foreach (var t in ordered)
            {
                if (t.State == TaskBriefState.NeedsReview) review++;
                else if (t.State == TaskBriefState.Running) running++;
                else completed++;
            }
            return new TaskBoardSnapshot(ordered, running, review, completed);
        }
    }

    private TaskBrief? FindActiveTask(long accountId, string key)
    {
        return tasks.TryGetValue(key, out var found) && found.AccountId == accountId && found.State != TaskBriefState.Completed
            ? found
            : null;
    }

    private TaskBrief? TryFindRecentHomeTask(long accountId, string newUrl, long nowMs)
    {
        if (IsRootHomeUrl(newUrl)) return null;
        return tasks.Values
            .Where(t => t.AccountId == accountId
                && t.State != TaskBriefState.Completed
                && IsRootHomeUrl(t.ChatUrl)
                && nowMs - t.UpdatedAtMs <= HomeToChatMigrationWindowMs)
            .OrderByDescending(t => t.UpdatedAtMs)
            .FirstOrDefault();
    }

    private TaskBrief? FindLatestActiveTask(long accountId)
    {
        return tasks.Values
            .Where(t => t.AccountId == accountId && t.State != TaskBriefState.Completed)
            .OrderByDescending(t => t.UpdatedAtMs)
            .FirstOrDefault();
    }

    private void TrimIfNeeded()
    {
        while (tasks.Count > MaxTasks)
        {
            var oldestCompleted = tasks.Values
                .Where(t => t.State == TaskBriefState.Completed)
                .OrderBy(t => t.CompletedAtMs)
                .FirstOrDefault();
            if (oldestCompleted != null)
            {
                tasks.Remove(oldestCompleted.Key);
                continue;
            }
            var oldestAny = tasks.Values.OrderBy(t => t.UpdatedAtMs).FirstOrDefault();
            if (oldestAny == null) break;
            tasks.Remove(oldestAny.Key);
        }
    }

    private static int SortRank(TaskBriefState state) => state switch
    {
        TaskBriefState.NeedsReview => 0,
        TaskBriefState.Running => 1,
        _ => 2,
    };

    private static string TruncateText(string? raw, int maxElements)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var normalized = CollapseWhitespace(raw);
        if (string.IsNullOrEmpty(normalized)) return "";
        var enumerator = StringInfo.GetTextElementEnumerator(normalized);
        var sb = new StringBuilder();
        var count = 0;
        while (enumerator.MoveNext())
        {
            if (count >= maxElements)
            {
                sb.Append('…');
                break;
            }
            sb.Append(enumerator.GetTextElement());
            count++;
        }
        return sb.ToString();
    }

    private static string CollapseWhitespace(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        var prevSpace = false;
        foreach (var ch in raw)
        {
            if (char.IsWhiteSpace(ch))
            {
                if (!prevSpace && sb.Length > 0) sb.Append(' ');
                prevSpace = true;
            }
            else
            {
                sb.Append(ch);
                prevSpace = false;
            }
        }
        return sb.ToString().Trim();
    }
}
