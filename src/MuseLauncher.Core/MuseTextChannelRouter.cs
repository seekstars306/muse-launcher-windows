namespace MuseLauncher.Core;

/// <summary>
/// Muse 内部纯文字快速通道路由器（纯 C#，零 WPF 依赖，镜像 Android MuseTextChannelRouter）。
///
/// 设计原则：
/// 1. 跨账号真并发：不同 accountId 的纯文字请求互不阻塞；
/// 2. 同账号严格串行（FIFO 队列）：同一 accountId 同一时刻只执行一条请求；
/// 3. 默认仅走独立旁聊（/thread/new -> /thread/&lt;id&gt;），绝不污染账号主对话（/）；
/// 4. 归属隔离（ownerTag）：支持按插件维度 pin 保活、批量取消与释放；
/// 5. 保护集输出：提供 GetProtectedAccountIds() 供会话淘汰与释放保活。
/// </summary>
public sealed class MuseTextChannelRouter
{
    public const string SideChatNewUrl = "https://muse.ai/thread/new";

    /// <summary>判定 URL 是否位于 muse.ai 旁聊页（/thread/new 或 /thread/&lt;id&gt;），绝不匹配主对话 /。</summary>
    public static bool IsSideChatUrl(string? url)
    {
        if (!MuseUrlHelper.IsMusePage(url)) return false;
        if (!Uri.TryCreate(url!.Trim(), UriKind.Absolute, out var uri)) return false;
        var path = uri.AbsolutePath.ToLowerInvariant();
        return path.StartsWith("/thread/", StringComparison.Ordinal) && path.Length > "/thread/".Length;
    }

    /// <summary>判定 URL 是否位于空白新旁聊草稿页（/thread/new）。</summary>
    public static bool IsNewSideChatDraftUrl(string? url)
    {
        if (!MuseUrlHelper.IsMusePage(url)) return false;
        if (!Uri.TryCreate(url!.Trim(), UriKind.Absolute, out var uri)) return false;
        var norm = uri.AbsolutePath.TrimEnd('/').ToLowerInvariant();
        return norm == "/thread/new";
    }

    public sealed class Request
    {
        public string RequestId { get; }
        public long AccountId { get; }
        public string Prompt { get; }
        public bool NewChat { get; }
        public bool SideChatOnly { get; }
        public string StopMarker { get; }
        public string OwnerTag { get; }
        public long CreatedAtMs { get; }

        public Request(
            string requestId,
            long accountId,
            string prompt,
            bool newChat,
            string stopMarker = "",
            string ownerTag = "default",
            bool sideChatOnly = true,
            long createdAtMs = 0)
        {
            RequestId = (requestId ?? "").Trim();
            AccountId = accountId;
            Prompt = prompt ?? "";
            NewChat = newChat;
            SideChatOnly = sideChatOnly;
            StopMarker = stopMarker ?? "";
            var trimmedOwner = (ownerTag ?? "").Trim();
            OwnerTag = string.IsNullOrEmpty(trimmedOwner) ? "default" : trimmedOwner;
            CreatedAtMs = createdAtMs > 0 ? createdAtMs : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        }
    }

    public readonly record struct EnqueueResult(bool Accepted, bool StartNow, int QueueDepth);
    public readonly record struct CompleteResult(Request? Finished, Request? NextToStart);
    public readonly record struct CancelResult(Request? Cancelled, bool WasActive, Request? NextToStart);
    public sealed record BulkCancelResult(
        IReadOnlyList<Request> CancelledRequests,
        IReadOnlySet<long> StoppedActiveAccounts,
        IReadOnlyList<Request> NextToStart);

    private readonly Dictionary<long, Request> activeByAccount = new();
    private readonly Dictionary<long, Queue<Request>> queueByAccount = new();
    private readonly Dictionary<string, Request> byRequestId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<long>> pinnedByOwner = new(StringComparer.Ordinal);

    public EnqueueResult Enqueue(Request? req)
    {
        if (req == null || string.IsNullOrEmpty(req.RequestId) || req.AccountId <= 0)
            return new EnqueueResult(false, false, 0);
        if (byRequestId.ContainsKey(req.RequestId))
            return new EnqueueResult(false, false, GetQueueDepth(req.AccountId));

        byRequestId[req.RequestId] = req;
        if (!activeByAccount.ContainsKey(req.AccountId))
        {
            activeByAccount[req.AccountId] = req;
            return new EnqueueResult(true, true, 0);
        }
        if (!queueByAccount.TryGetValue(req.AccountId, out var q))
        {
            q = new Queue<Request>();
            queueByAccount[req.AccountId] = q;
        }
        q.Enqueue(req);
        return new EnqueueResult(true, false, q.Count);
    }

    public bool IsActiveRequest(long accountId, string? requestId)
    {
        if (accountId <= 0 || string.IsNullOrEmpty(requestId)) return false;
        return activeByAccount.TryGetValue(accountId, out var active)
            && string.Equals(active.RequestId, requestId, StringComparison.Ordinal);
    }

    public Request? GetActiveRequest(long accountId)
        => activeByAccount.GetValueOrDefault(accountId);

    public Request? FindRequest(string? requestId)
        => string.IsNullOrEmpty(requestId) ? null : byRequestId.GetValueOrDefault(requestId);

    public CompleteResult Complete(long accountId, string? requestId)
    {
        if (!IsActiveRequest(accountId, requestId))
            return new CompleteResult(null, null);
        var finished = activeByAccount[accountId];
        activeByAccount.Remove(accountId);
        byRequestId.Remove(requestId!);
        return new CompleteResult(finished, PromoteNext(accountId));
    }

    public CancelResult CancelRequest(string? requestId)
    {
        if (string.IsNullOrEmpty(requestId) || !byRequestId.Remove(requestId, out var target))
            return new CancelResult(null, false, null);

        if (activeByAccount.TryGetValue(target.AccountId, out var active)
            && string.Equals(active.RequestId, requestId, StringComparison.Ordinal))
        {
            activeByAccount.Remove(target.AccountId);
            return new CancelResult(target, true, PromoteNext(target.AccountId));
        }
        if (queueByAccount.TryGetValue(target.AccountId, out var q))
        {
            var kept = new Queue<Request>(q.Count);
            while (q.Count > 0)
            {
                var item = q.Dequeue();
                if (!string.Equals(item.RequestId, requestId, StringComparison.Ordinal))
                    kept.Enqueue(item);
            }
            if (kept.Count == 0) queueByAccount.Remove(target.AccountId);
            else queueByAccount[target.AccountId] = kept;
        }
        return new CancelResult(target, false, null);
    }

    public BulkCancelResult CancelAccount(long accountId)
    {
        var cancelled = new List<Request>();
        var stopped = new HashSet<long>();
        if (activeByAccount.Remove(accountId, out var active))
        {
            byRequestId.Remove(active.RequestId);
            cancelled.Add(active);
            stopped.Add(accountId);
        }
        if (queueByAccount.Remove(accountId, out var q))
        {
            while (q.Count > 0)
            {
                var item = q.Dequeue();
                byRequestId.Remove(item.RequestId);
                cancelled.Add(item);
            }
        }
        return new BulkCancelResult(cancelled, stopped, Array.Empty<Request>());
    }

    public BulkCancelResult CancelOwner(string? ownerTag)
    {
        var tag = NormalizeOwner(ownerTag);
        pinnedByOwner.Remove(tag);

        var cancelled = new List<Request>();
        var stoppedAccounts = new HashSet<long>();
        var promoted = new List<Request>();

        foreach (var accId in queueByAccount.Keys.ToArray())
        {
            var q = queueByAccount[accId];
            var kept = new Queue<Request>(q.Count);
            while (q.Count > 0)
            {
                var item = q.Dequeue();
                if (string.Equals(item.OwnerTag, tag, StringComparison.Ordinal))
                {
                    byRequestId.Remove(item.RequestId);
                    cancelled.Add(item);
                }
                else
                {
                    kept.Enqueue(item);
                }
            }
            if (kept.Count == 0) queueByAccount.Remove(accId);
            else queueByAccount[accId] = kept;
        }

        var affectedActive = activeByAccount
            .Where(kv => string.Equals(kv.Value.OwnerTag, tag, StringComparison.Ordinal))
            .Select(kv => kv.Key)
            .ToArray();

        foreach (var accId in affectedActive)
        {
            if (activeByAccount.Remove(accId, out var active))
            {
                byRequestId.Remove(active.RequestId);
                cancelled.Add(active);
                stoppedAccounts.Add(accId);
                var next = PromoteNext(accId);
                if (next != null) promoted.Add(next);
            }
        }
        return new BulkCancelResult(cancelled, stoppedAccounts, promoted);
    }

    public void PinAccounts(string? ownerTag, IEnumerable<long>? accountIds)
    {
        var tag = NormalizeOwner(ownerTag);
        if (accountIds == null)
        {
            pinnedByOwner.Remove(tag);
            return;
        }
        var clean = accountIds.Where(id => id > 0).ToHashSet();
        if (clean.Count == 0) pinnedByOwner.Remove(tag);
        else pinnedByOwner[tag] = clean;
    }

    public void ReleasePins(string? ownerTag)
        => pinnedByOwner.Remove(NormalizeOwner(ownerTag));

    public HashSet<long> GetProtectedAccountIds()
    {
        var result = new HashSet<long>(activeByAccount.Keys);
        result.UnionWith(queueByAccount.Keys);
        foreach (var set in pinnedByOwner.Values)
            result.UnionWith(set);
        return result;
    }

    public bool IsProtected(long accountId)
    {
        if (accountId <= 0) return false;
        if (activeByAccount.ContainsKey(accountId) || queueByAccount.ContainsKey(accountId))
            return true;
        return pinnedByOwner.Values.Any(set => set.Contains(accountId));
    }

    public bool HasActiveOrQueued(long accountId)
        => activeByAccount.ContainsKey(accountId)
           || (queueByAccount.TryGetValue(accountId, out var q) && q.Count > 0);

    public int GetQueueDepth(long accountId)
        => queueByAccount.TryGetValue(accountId, out var q) ? q.Count : 0;

    public int TotalInFlightCount => byRequestId.Count;

    private Request? PromoteNext(long accountId)
    {
        if (!queueByAccount.TryGetValue(accountId, out var q) || q.Count == 0)
        {
            queueByAccount.Remove(accountId);
            return null;
        }
        var next = q.Dequeue();
        if (q.Count == 0) queueByAccount.Remove(accountId);
        activeByAccount[accountId] = next;
        return next;
    }

    private static string NormalizeOwner(string? ownerTag)
    {
        var trimmed = (ownerTag ?? "").Trim();
        return string.IsNullOrEmpty(trimmed) ? "default" : trimmed;
    }
}
