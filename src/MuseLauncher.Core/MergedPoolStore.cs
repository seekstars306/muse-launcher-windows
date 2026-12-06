using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MuseLauncher.Core;

/// <summary>合并虚拟账号池中的单成员统计、周额/余额遥测与冷却状态。</summary>
public sealed class PoolMemberStats
{
    public int DispatchCount { get; set; }
    public long CooldownUntilMs { get; set; }
    public string CooldownReason { get; set; } = "";
    public long LastUsedAtMs { get; set; }
    public int WeeklyPercentUsed { get; set; } = -1;
    public string WeeklyQuotaStatus { get; set; } = "";
    public long WeeklyResetAtMs { get; set; }
    public long TopupBalance { get; set; } = -1;
    public long TopupTotal { get; set; } = -1;
    public string UsageLabel { get; set; } = "";
    public string TopupLabel { get; set; } = "";
    public long QuotaCheckedAtMs { get; set; }
}

/// <summary>合并虚拟账号池中的聚合会话索引条目。</summary>
public sealed class MergedPoolThread
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public long AccountId { get; set; }
    public string AccountNameSnapshot { get; set; } = "";
    public string ChatUrl { get; set; } = "";
    public bool HeavyMediaSticky { get; set; }
    public int HandoffCount { get; set; }
    public long StitchedFromAccountId { get; set; }
    public string StitchedSummary { get; set; } = "";
    public string UnavailableReason { get; set; } = "";
    public long UnavailableAtMs { get; set; }
    public long CreatedAtMs { get; set; }
    public long UpdatedAtMs { get; set; }

    [JsonIgnore]
    public bool IsUnavailable => !string.IsNullOrEmpty(UnavailableReason);
}

/// <summary>合并虚拟账号池实体（侧栏折叠为一个统一入口，长按展开子号，支持与普通号一致的配置）。</summary>
public sealed class MergedAccountPool
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Avatar { get; set; } = "";
    public string AvatarImage { get; set; } = "";
    public string Proxy { get; set; } = "";
    public bool ForceProxy { get; set; }
    public List<string> Tags { get; set; } = new();
    public string ShortcutToken { get; set; } = "";
    public List<long> MemberAccountIds { get; set; } = new();
    public long ActiveAccountId { get; set; }
    public bool HeavyMediaSticky { get; set; }
    public bool AutoHandoffOnQuota { get; set; } = true;
    public int QuotaPolicyVersion { get; set; } = MergedPoolStore.CurrentQuotaPolicyVersion;
    public long BalanceApprovedUntilResetMs { get; set; }
    public long CreatedAtMs { get; set; }
    public long UpdatedAtMs { get; set; }
    public Dictionary<string, PoolMemberStats> MemberStats { get; set; } = new();
    public List<MergedPoolThread> Threads { get; set; } = new();
}

public sealed class MergedPoolFileData
{
    public int SchemaVersion { get; set; } = MergedPoolStore.CurrentSchemaVersion;
    public string ActivePoolId { get; set; } = "";
    public List<MergedAccountPool> Pools { get; set; } = new();
}

public sealed record PoolRouteResult(
    long AccountId,
    bool AllInCooldown,
    int HealthyMemberCount,
    int TotalMemberCount,
    string Reason,
    bool AllWeeklyExhausted = false,
    bool WillConsumeBalance = false);

public sealed record QuotaDecision(
    string Action,
    long RecommendedAccountId,
    int WeeklyAvailableCount,
    int BalanceAvailableCount,
    long EarliestResetAtMs,
    string Reason);

public sealed record PoolUpdateResult(
    MergedAccountPool Pool,
    IReadOnlyList<long> RemovedAccountIds,
    int OrphanedThreadCount);

public sealed record HandoffTurn(string Role, string Text);

public sealed record ExtractedMediaPayload(
    string Kind, // "image" | "video" | "video_keyframe"
    string FileName,
    string MimeType,
    string Base64Data);

public sealed record SavedHandoffPackage(
    string DirectoryPath,
    string TranscriptPath,
    IReadOnlyList<string> MediaFilePaths,
    IReadOnlyList<string> PreviewDataUrls,
    bool VideoUsedKeyframesOnly,
    string PromptText,
    string StitchedHtml);

/// <summary>
/// 合并虚拟账号池存储与额度负载均衡调度器（Windows .NET 8 实现）。
/// 与 Android 端 MergedPoolStore.java 共用完全一致的 merged_pools.json v1 协议。
/// </summary>
public sealed class MergedPoolStore
{
    public const int CurrentSchemaVersion = 1;
    public const int MaxThreadsPerPool = 80;
    public const long DefaultCooldownMs = 12L * 60L * 60L * 1000L;
    public static readonly TimeSpan HandoffMediaTtl = TimeSpan.FromHours(2);
    public const int MaxHandoffDirsPerPool = 2;
    public const long MaxHandoffTotalBytes = 32L * 1024L * 1024L;

    public const string ReasonMemberRemoved = "member_removed";
    public const string ReasonAccountDeleted = "account_deleted";
    public const string ReasonAccountLoggedOut = "account_logged_out";
    public const string ReasonAccountChanged = "account_changed";
    public const string ReasonThreadMissing = "thread_missing";

    public const int CurrentQuotaPolicyVersion = 2;
    public const int TierWeeklyAvailable = 0;
    public const int TierWeeklyUnknown = 1;
    public const int TierBalanceOnly = 2;
    public const int TierExhausted = 3;

    public const string QuotaActionOk = "ok";
    public const string QuotaActionSilentSwitchWeekly = "switch_weekly";
    public const string QuotaActionConfirmBalance = "confirm_balance";
    public const string QuotaActionSilentSwitchBalance = "switch_balance";
    public const string QuotaActionAllExhausted = "all_exhausted";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    private readonly object gate = new();
    private readonly string rootDir;
    private readonly string storeFilePath;
    private readonly string mediaRootDir;
    private MergedPoolFileData data;

    public MergedPoolStore(string rootDirectory)
    {
        if (string.IsNullOrWhiteSpace(rootDirectory))
            throw new ArgumentException("rootDirectory cannot be empty", nameof(rootDirectory));
        rootDir = Path.GetFullPath(rootDirectory);
        Directory.CreateDirectory(rootDir);
        storeFilePath = Path.Combine(rootDir, "merged_pools.json");
        mediaRootDir = Path.Combine(rootDir, "handoff_media");
        Directory.CreateDirectory(mediaRootDir);
        data = LoadNoLock();
        CleanupOldMediaDirectoriesNoLock(DateTime.UtcNow, null);
    }

    public void PruneHandoffMedia(DateTime? nowUtc = null)
    {
        CleanupOldMediaDirectoriesNoLock(nowUtc ?? DateTime.UtcNow, null);
    }

    public string CreateHandoffWorkDir(string poolId)
    {
        CleanupOldMediaDirectoriesNoLock(DateTime.UtcNow, null);
        var stamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var dir = Path.Combine(mediaRootDir, SanitizeId(poolId), $"ho_{stamp}_{RandomHex(3)}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    public static string GuessExtensionForMedia(string? mime, string? fileName, string kind)
        => GuessExtension(mime, fileName, kind);

    public static string SanitizeMediaBase(string? fileName, string fallback)
        => SanitizeFileBase(fileName, fallback);

    public static int DeleteTempMediaFiles(IEnumerable<string>? paths)
    {
        if (paths == null) return 0;
        var deleted = 0;
        var parents = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) continue;
            try
            {
                var p = Path.GetDirectoryName(path);
                File.Delete(path);
                deleted++;
                if (!string.IsNullOrEmpty(p)) parents.Add(p);
            }
            catch { }
        }
        foreach (var p in parents)
        {
            try
            {
                if (Directory.Exists(p) && !Directory.EnumerateFileSystemEntries(p).Any())
                    Directory.Delete(p, recursive: false);
            }
            catch { }
        }
        return deleted;
    }

    public string RootDirectory => rootDir;

    public IReadOnlyList<MergedAccountPool> ListPools()
    {
        lock (gate)
        {
            return data.Pools.Select(ClonePool).ToList();
        }
    }

    public MergedAccountPool? GetPool(string? poolId)
    {
        if (string.IsNullOrWhiteSpace(poolId)) return null;
        lock (gate)
        {
            var found = data.Pools.FirstOrDefault(p => p.Id == poolId);
            return found != null ? ClonePool(found) : null;
        }
    }

    public MergedAccountPool? FindPoolForAccount(long accountId)
    {
        if (accountId <= 0) return null;
        lock (gate)
        {
            var found = data.Pools.FirstOrDefault(p => p.MemberAccountIds.Contains(accountId));
            return found != null ? ClonePool(found) : null;
        }
    }

    public string? GetActivePoolId()
    {
        lock (gate)
        {
            if (string.IsNullOrWhiteSpace(data.ActivePoolId)) return null;
            return data.Pools.Any(p => p.Id == data.ActivePoolId) ? data.ActivePoolId : null;
        }
    }

    public void SetActivePoolId(string? poolId)
    {
        lock (gate)
        {
            if (string.IsNullOrWhiteSpace(poolId))
            {
                if (data.ActivePoolId.Length == 0) return;
                data.ActivePoolId = "";
                SaveNoLock();
                return;
            }
            if (!data.Pools.Any(p => p.Id == poolId)) return;
            if (data.ActivePoolId == poolId) return;
            data.ActivePoolId = poolId;
            SaveNoLock();
        }
    }

    public MergedAccountPool CreatePool(string name, IReadOnlyCollection<long> memberAccountIds, long? nowMs = null)
    {
        var ids = NormalizeMemberIds(memberAccountIds);
        if (ids.Count < 2)
            throw new ArgumentException("合并账号池至少需要选择 2 个账号");

        var cleanName = string.IsNullOrWhiteSpace(name) ? "合并工作组" : name.Trim();
        if (cleanName.Length > 24) cleanName = cleanName[..24];
        var now = nowMs ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        lock (gate)
        {
            foreach (var id in ids)
            {
                var conflict = data.Pools.FirstOrDefault(p => p.MemberAccountIds.Contains(id));
                if (conflict != null)
                    throw new InvalidOperationException($"账号 #{id} 已在合并组「{conflict.Name}」中，请先移出再合并");
            }

            var pool = new MergedAccountPool
            {
                Id = $"pool_{now}_{RandomHex(4)}",
                Name = cleanName,
                MemberAccountIds = ids,
                ActiveAccountId = ids[0],
                HeavyMediaSticky = false,
                AutoHandoffOnQuota = true,
                QuotaPolicyVersion = CurrentQuotaPolicyVersion,
                BalanceApprovedUntilResetMs = 0,
                CreatedAtMs = now,
                UpdatedAtMs = now,
            };
            foreach (var id in ids)
                pool.MemberStats[id.ToString()] = new PoolMemberStats();

            data.Pools.Add(pool);
            data.ActivePoolId = pool.Id;
            SaveNoLock();
            return ClonePool(pool);
        }
    }

    public PoolUpdateResult UpdatePoolMembers(
        string poolId,
        string? newName,
        IReadOnlyCollection<long> newMemberAccountIds,
        long? nowMs = null,
        IReadOnlyDictionary<long, string>? accountNameSnapshots = null)
    {
        var ids = NormalizeMemberIds(newMemberAccountIds);
        if (ids.Count < 1)
            throw new ArgumentException("至少需保留 1 个账号（如需清空请直接解散合并组）");

        var now = nowMs ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        lock (gate)
        {
            var pool = data.Pools.FirstOrDefault(p => p.Id == poolId)
                ?? throw new InvalidOperationException("合并组不存在");

            foreach (var id in ids)
            {
                var conflict = data.Pools.FirstOrDefault(p => p.Id != poolId && p.MemberAccountIds.Contains(id));
                if (conflict != null)
                    throw new InvalidOperationException($"账号 #{id} 已属于合并组「{conflict.Name}」");
            }

            var removed = pool.MemberAccountIds.Where(old => !ids.Contains(old)).ToList();
            var orphanedThreads = 0;
            foreach (var t in pool.Threads)
            {
                if (removed.Contains(t.AccountId))
                {
                    orphanedThreads++;
                    t.UnavailableReason = ReasonMemberRemoved;
                    t.UnavailableAtMs = now;
                    if (accountNameSnapshots != null && accountNameSnapshots.TryGetValue(t.AccountId, out var snap)
                        && !string.IsNullOrWhiteSpace(snap))
                    {
                        t.AccountNameSnapshot = snap.Trim();
                    }
                }
                else if (ids.Contains(t.AccountId) && t.UnavailableReason == ReasonMemberRemoved)
                {
                    t.UnavailableReason = "";
                    t.UnavailableAtMs = 0;
                }
            }

            if (!string.IsNullOrWhiteSpace(newName))
            {
                var trimmed = newName.Trim();
                pool.Name = trimmed.Length > 24 ? trimmed[..24] : trimmed;
            }
            pool.MemberAccountIds = ids;
            foreach (var id in ids)
            {
                var key = id.ToString();
                if (!pool.MemberStats.ContainsKey(key))
                    pool.MemberStats[key] = new PoolMemberStats();
            }
            foreach (var rem in removed)
                pool.MemberStats.Remove(rem.ToString());

            if (!ids.Contains(pool.ActiveAccountId))
                pool.ActiveAccountId = ids[0];

            pool.UpdatedAtMs = now;
            SaveNoLock();
            return new PoolUpdateResult(ClonePool(pool), removed, orphanedThreads);
        }
    }

    public bool RenamePool(string poolId, string newName)
    {
        if (string.IsNullOrWhiteSpace(poolId) || string.IsNullOrWhiteSpace(newName)) return false;
        var trimmed = newName.Trim();
        if (trimmed.Length > 24) trimmed = trimmed[..24];
        lock (gate)
        {
            var pool = data.Pools.FirstOrDefault(p => p.Id == poolId);
            if (pool == null) return false;
            if (pool.Name == trimmed) return true;
            pool.Name = trimmed;
            pool.UpdatedAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            SaveNoLock();
            return true;
        }
    }

    public bool UpdatePoolConfig(
        string poolId,
        string? name,
        string? avatar,
        string? avatarImage,
        string? proxy,
        bool forceProxy,
        IReadOnlyList<string>? tags,
        string? shortcutToken = null)
    {
        if (string.IsNullOrWhiteSpace(poolId)) return false;
        lock (gate)
        {
            var pool = data.Pools.FirstOrDefault(p => p.Id == poolId);
            if (pool == null) return false;
            if (!string.IsNullOrWhiteSpace(name))
            {
                var trimmed = name.Trim();
                pool.Name = trimmed.Length > 24 ? trimmed[..24] : trimmed;
            }
            pool.Avatar = (avatar ?? "").Trim();
            pool.AvatarImage = (avatarImage ?? "").Trim();
            pool.Proxy = (proxy ?? "").Trim();
            pool.ForceProxy = forceProxy;
            pool.Tags = (tags ?? Array.Empty<string>())
                .Select(t => (t ?? "").Trim())
                .Where(t => t.Length > 0)
                .Select(t => t.Length > 8 ? t[..8] : t)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (shortcutToken != null) pool.ShortcutToken = shortcutToken;
            pool.UpdatedAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            SaveNoLock();
            return true;
        }
    }

    public bool DeletePool(string poolId)
    {
        lock (gate)
        {
            var idx = data.Pools.FindIndex(p => p.Id == poolId);
            if (idx < 0) return false;
            data.Pools.RemoveAt(idx);
            if (data.ActivePoolId == poolId) data.ActivePoolId = "";
            SaveNoLock();
            return true;
        }
    }

    public void RemoveDeletedAccount(long accountId, string? accountNameSnapshot = null)
    {
        if (accountId <= 0) return;
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        lock (gate)
        {
            var changed = false;
            for (var i = data.Pools.Count - 1; i >= 0; i--)
            {
                var p = data.Pools[i];
                var wasMember = p.MemberAccountIds.Remove(accountId);
                var markedThread = false;
                foreach (var t in p.Threads)
                {
                    if (t.AccountId == accountId)
                    {
                        t.UnavailableReason = ReasonAccountDeleted;
                        t.UnavailableAtMs = now;
                        if (!string.IsNullOrWhiteSpace(accountNameSnapshot))
                            t.AccountNameSnapshot = accountNameSnapshot.Trim();
                        markedThread = true;
                    }
                }
                if (!wasMember && !markedThread) continue;
                changed = true;
                p.MemberStats.Remove(accountId.ToString());
                if (p.MemberAccountIds.Count == 0)
                {
                    if (data.ActivePoolId == p.Id) data.ActivePoolId = "";
                    data.Pools.RemoveAt(i);
                }
                else
                {
                    if (p.ActiveAccountId == accountId) p.ActiveAccountId = p.MemberAccountIds[0];
                    p.UpdatedAtMs = now;
                }
            }
            if (changed) SaveNoLock();
        }
    }

    public int MarkAccountThreadsUnavailable(string? poolId, long accountId, string reason, string? accountNameSnapshot = null, long? nowMs = null)
    {
        if (accountId <= 0 || string.IsNullOrWhiteSpace(reason)) return 0;
        var now = nowMs ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        lock (gate)
        {
            var count = 0;
            foreach (var p in data.Pools)
            {
                if (!string.IsNullOrEmpty(poolId) && p.Id != poolId) continue;
                var touched = false;
                foreach (var t in p.Threads)
                {
                    if (t.AccountId != accountId) continue;
                    if (t.UnavailableReason == ReasonAccountDeleted) continue;
                    if (t.UnavailableReason == ReasonMemberRemoved && reason != ReasonAccountDeleted) continue;
                    if (t.UnavailableReason != reason)
                    {
                        t.UnavailableReason = reason;
                        t.UnavailableAtMs = now;
                        touched = true;
                        count++;
                    }
                    if (!string.IsNullOrWhiteSpace(accountNameSnapshot))
                        t.AccountNameSnapshot = accountNameSnapshot.Trim();
                }
                if (touched) p.UpdatedAtMs = now;
            }
            if (count > 0) SaveNoLock();
            return count;
        }
    }

    public int ClearAccountThreadsUnavailable(string? poolId, long accountId, string? onlyReason = null)
    {
        if (accountId <= 0) return 0;
        lock (gate)
        {
            var count = 0;
            foreach (var p in data.Pools)
            {
                if (!string.IsNullOrEmpty(poolId) && p.Id != poolId) continue;
                if (!p.MemberAccountIds.Contains(accountId)) continue;
                foreach (var t in p.Threads)
                {
                    if (t.AccountId != accountId || string.IsNullOrEmpty(t.UnavailableReason)) continue;
                    if (!string.IsNullOrEmpty(onlyReason) && t.UnavailableReason != onlyReason) continue;
                    t.UnavailableReason = "";
                    t.UnavailableAtMs = 0;
                    count++;
                }
            }
            if (count > 0) SaveNoLock();
            return count;
        }
    }

    public bool MarkThreadUnavailable(string poolId, long accountId, string chatUrl, string reason, string? accountNameSnapshot = null, long? nowMs = null)
    {
        var normUrl = NormalizeChatUrl(chatUrl);
        if (string.IsNullOrEmpty(normUrl) || string.IsNullOrWhiteSpace(reason)) return false;
        var now = nowMs ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        lock (gate)
        {
            var pool = data.Pools.FirstOrDefault(p => p.Id == poolId);
            if (pool == null) return false;
            var hit = pool.Threads.FirstOrDefault(t =>
                t.AccountId == accountId && string.Equals(t.ChatUrl, normUrl, StringComparison.OrdinalIgnoreCase));
            if (hit == null) return false;
            hit.UnavailableReason = reason;
            hit.UnavailableAtMs = now;
            if (!string.IsNullOrWhiteSpace(accountNameSnapshot))
                hit.AccountNameSnapshot = accountNameSnapshot.Trim();
            pool.UpdatedAtMs = now;
            SaveNoLock();
            return true;
        }
    }

    public bool RemoveThread(string poolId, string threadId)
    {
        if (string.IsNullOrWhiteSpace(poolId) || string.IsNullOrWhiteSpace(threadId)) return false;
        lock (gate)
        {
            var pool = data.Pools.FirstOrDefault(p => p.Id == poolId);
            if (pool == null) return false;
            var idx = pool.Threads.FindIndex(t => t.Id == threadId);
            if (idx < 0) return false;
            pool.Threads.RemoveAt(idx);
            pool.UpdatedAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            SaveNoLock();
            return true;
        }
    }

    public int RemoveUnavailableThreads(string poolId)
    {
        if (string.IsNullOrWhiteSpace(poolId)) return 0;
        lock (gate)
        {
            var pool = data.Pools.FirstOrDefault(p => p.Id == poolId);
            if (pool == null) return 0;
            var removed = pool.Threads.RemoveAll(t => t.IsUnavailable || !pool.MemberAccountIds.Contains(t.AccountId));
            if (removed > 0)
            {
                pool.UpdatedAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                SaveNoLock();
            }
            return removed;
        }
    }

    public void SetPoolActiveMember(string poolId, long accountId)
    {
        lock (gate)
        {
            var pool = data.Pools.FirstOrDefault(p => p.Id == poolId);
            if (pool == null || !pool.MemberAccountIds.Contains(accountId)) return;
            pool.ActiveAccountId = accountId;
            pool.UpdatedAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            SaveNoLock();
        }
    }

    public void SetHeavyMediaSticky(string poolId, bool sticky)
    {
        lock (gate)
        {
            var pool = data.Pools.FirstOrDefault(p => p.Id == poolId);
            if (pool == null || pool.HeavyMediaSticky == sticky) return;
            pool.HeavyMediaSticky = sticky;
            pool.UpdatedAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            SaveNoLock();
        }
    }

    public void SetAutoHandoffOnQuota(string poolId, bool enabled)
    {
        lock (gate)
        {
            var pool = data.Pools.FirstOrDefault(p => p.Id == poolId);
            if (pool == null || pool.AutoHandoffOnQuota == enabled) return;
            pool.AutoHandoffOnQuota = enabled;
            pool.QuotaPolicyVersion = CurrentQuotaPolicyVersion;
            pool.UpdatedAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            SaveNoLock();
        }
    }

    public void ClearMemberCooldown(string poolId, long accountId)
    {
        lock (gate)
        {
            var pool = data.Pools.FirstOrDefault(p => p.Id == poolId);
            if (pool == null) return;
            var stats = EnsureStatsNoLock(pool, accountId);
            stats.CooldownUntilMs = 0;
            stats.CooldownReason = "";
            pool.UpdatedAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            SaveNoLock();
        }
    }

    public bool UpdateMemberQuota(
        string poolId,
        long accountId,
        int weeklyPercentUsed,
        string? weeklyQuotaStatus,
        long weeklyResetAtMs,
        long topupBalance,
        long topupTotal,
        string? usageLabel,
        string? topupLabel,
        long? nowMs = null)
    {
        if (string.IsNullOrWhiteSpace(poolId) || accountId <= 0) return false;
        var now = nowMs ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        lock (gate)
        {
            var pool = data.Pools.FirstOrDefault(p => p.Id == poolId);
            if (pool == null || !pool.MemberAccountIds.Contains(accountId)) return false;
            var st = EnsureStatsNoLock(pool, accountId);
            if (weeklyPercentUsed >= 0) st.WeeklyPercentUsed = Math.Min(100, weeklyPercentUsed);
            if (weeklyQuotaStatus != null) st.WeeklyQuotaStatus = weeklyQuotaStatus.Trim();
            if (weeklyResetAtMs > 0) st.WeeklyResetAtMs = weeklyResetAtMs;
            if (topupBalance >= 0) st.TopupBalance = topupBalance;
            if (topupTotal >= 0) st.TopupTotal = topupTotal;
            if (usageLabel != null) st.UsageLabel = usageLabel.Trim();
            if (topupLabel != null) st.TopupLabel = topupLabel.Trim();
            st.QuotaCheckedAtMs = now;

            var weeklyExhaustedNow = IsWeeklyExhausted(st, now);
            if (!weeklyExhaustedNow && st.WeeklyPercentUsed >= 0 && st.WeeklyPercentUsed < 100)
            {
                if (st.CooldownReason is "weekly_exhausted" or "auto_weekly" or "quota")
                {
                    st.CooldownUntilMs = 0;
                    st.CooldownReason = "";
                }
                if (pool.BalanceApprovedUntilResetMs > 0)
                    pool.BalanceApprovedUntilResetMs = 0;
            }
            else if (weeklyExhaustedNow && st.TopupBalance <= 0)
            {
                var until = st.WeeklyResetAtMs > now ? st.WeeklyResetAtMs : (now + DefaultCooldownMs);
                if (st.CooldownUntilMs < until)
                {
                    st.CooldownUntilMs = until;
                    st.CooldownReason = "weekly_exhausted";
                }
            }

            pool.UpdatedAtMs = now;
            SaveNoLock();
            return true;
        }
    }

    public bool ApproveBalanceConsumption(string poolId, long? nowMs = null)
    {
        if (string.IsNullOrWhiteSpace(poolId)) return false;
        var now = nowMs ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        lock (gate)
        {
            var pool = data.Pools.FirstOrDefault(p => p.Id == poolId);
            if (pool == null) return false;
            var earliestReset = GetEarliestWeeklyResetAtMs(pool, now);
            pool.BalanceApprovedUntilResetMs = earliestReset > now
                ? earliestReset
                : (now + 24L * 60L * 60L * 1000L);
            foreach (var id in pool.MemberAccountIds)
            {
                if (pool.MemberStats.TryGetValue(id.ToString(), out var st)
                    && st.TopupBalance > 0
                    && st.CooldownReason == "weekly_exhausted")
                {
                    st.CooldownUntilMs = 0;
                    st.CooldownReason = "";
                }
            }
            pool.UpdatedAtMs = now;
            SaveNoLock();
            return true;
        }
    }

    public static bool IsExhaustedQuotaStatus(string? status)
    {
        if (string.IsNullOrWhiteSpace(status)) return false;
        var up = status.Trim().ToUpperInvariant();
        return up.Contains("EXHAUST") || up.Contains("DEPLET") || up.Contains("REACH")
            || up.Contains("LIMIT") || up.Contains("OUT_OF") || up.Contains("INSUFFICIENT")
            || up is "OUT" or "EMPTY" or "ZERO" or "BLOCKED";
    }

    public static bool IsWeeklyExhausted(PoolMemberStats? st, long nowMs)
    {
        if (st == null) return false;
        if (st.WeeklyResetAtMs > 0 && nowMs >= st.WeeklyResetAtMs) return false;
        if (st.WeeklyPercentUsed >= 100) return true;
        if (IsExhaustedQuotaStatus(st.WeeklyQuotaStatus)) return true;
        return st.CooldownUntilMs > nowMs && st.CooldownReason is "weekly_exhausted" or "auto_weekly";
    }

    public static bool HasHardCooldown(PoolMemberStats? st, long nowMs)
        => st != null && st.CooldownUntilMs > nowMs && st.CooldownReason is not ("weekly_exhausted" or "auto_weekly");

    public static bool HasRemainingBalance(PoolMemberStats? st, long nowMs)
        => st != null && !HasHardCooldown(st, nowMs) && st.TopupBalance > 0;

    public static int ClassifyMemberTier(MergedAccountPool? pool, long accountId, long nowMs)
    {
        if (pool == null) return TierExhausted;
        pool.MemberStats.TryGetValue(accountId.ToString(), out var st);
        if (HasHardCooldown(st, nowMs)) return TierExhausted;
        if (st == null) return TierWeeklyUnknown;
        if (st.WeeklyResetAtMs > 0 && nowMs >= st.WeeklyResetAtMs) return TierWeeklyAvailable;
        if (IsWeeklyExhausted(st, nowMs))
            return st.TopupBalance > 0 ? TierBalanceOnly : TierExhausted;
        return st.WeeklyPercentUsed >= 0 ? TierWeeklyAvailable : TierWeeklyUnknown;
    }

    public static int EffectiveWeeklyPercent(PoolMemberStats? st, long nowMs)
    {
        if (st == null) return 50;
        if (st.WeeklyResetAtMs > 0 && nowMs >= st.WeeklyResetAtMs) return 0;
        return st.WeeklyPercentUsed >= 0 ? st.WeeklyPercentUsed : 50;
    }

    public static bool IsBalanceApproved(MergedAccountPool? pool, long nowMs)
        => pool != null && pool.BalanceApprovedUntilResetMs > nowMs;

    public static long GetEarliestWeeklyResetAtMs(MergedAccountPool? pool, long nowMs)
    {
        if (pool == null) return 0;
        long earliest = 0;
        foreach (var id in pool.MemberAccountIds)
        {
            if (pool.MemberStats.TryGetValue(id.ToString(), out var st) && st.WeeklyResetAtMs > nowMs)
            {
                if (earliest == 0 || st.WeeklyResetAtMs < earliest) earliest = st.WeeklyResetAtMs;
            }
        }
        return earliest;
    }

    public static int CountWeeklyAvailableMembers(MergedAccountPool? pool, long nowMs)
        => pool == null ? 0 : pool.MemberAccountIds.Count(id => ClassifyMemberTier(pool, id, nowMs) <= TierWeeklyUnknown);

    public static int CountBalanceAvailableMembers(MergedAccountPool? pool, long nowMs)
        => pool == null ? 0 : pool.MemberAccountIds.Count(id => ClassifyMemberTier(pool, id, nowMs) == TierBalanceOnly);

    public static bool AreAllWeeklyQuotasExhausted(MergedAccountPool? pool, long nowMs)
        => pool != null && pool.MemberAccountIds.Count > 0 && CountWeeklyAvailableMembers(pool, nowMs) == 0;

    public QuotaDecision EvaluateQuotaAction(string poolId, long currentAccountId, long? nowMs = null)
    {
        var now = nowMs ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        lock (gate)
        {
            var pool = data.Pools.FirstOrDefault(p => p.Id == poolId);
            if (pool == null || pool.MemberAccountIds.Count == 0)
                return new QuotaDecision(QuotaActionOk, currentAccountId, 0, 0, 0, "");

            var weeklyCount = CountWeeklyAvailableMembers(pool, now);
            var balanceCount = CountBalanceAvailableMembers(pool, now);
            var earliestReset = GetEarliestWeeklyResetAtMs(pool, now);
            var curTier = ClassifyMemberTier(pool, currentAccountId, now);

            if (curTier <= TierWeeklyUnknown)
                return new QuotaDecision(QuotaActionOk, currentAccountId, weeklyCount, balanceCount, earliestReset, "当前账号周额可用");

            var weeklyOthers = pool.MemberAccountIds
                .Where(id => id != currentAccountId && ClassifyMemberTier(pool, id, now) <= TierWeeklyUnknown)
                .ToList();
            if (weeklyOthers.Count > 0)
            {
                var best = OrderWeeklyCandidatesNoLock(pool, weeklyOthers, currentAccountId, now).First();
                return new QuotaDecision(QuotaActionSilentSwitchWeekly, best, weeklyCount, balanceCount, earliestReset, "当前账号周额受限，自动切换至有周额成员");
            }

            var balanceOthers = pool.MemberAccountIds
                .Where(id => id != currentAccountId && ClassifyMemberTier(pool, id, now) == TierBalanceOnly)
                .ToList();
            if (curTier == TierBalanceOnly || balanceOthers.Count > 0)
            {
                var bestBalance = curTier == TierBalanceOnly
                    ? currentAccountId
                    : OrderBalanceCandidatesNoLock(pool, balanceOthers).First();
                if (!IsBalanceApproved(pool, now))
                    return new QuotaDecision(QuotaActionConfirmBalance, bestBalance, 0, balanceCount, earliestReset, "组内所有账号周额已用完，继续使用将开始消耗余额");
                if (curTier == TierBalanceOnly)
                    return new QuotaDecision(QuotaActionOk, currentAccountId, 0, balanceCount, earliestReset, "已确认使用余额模式");
                return new QuotaDecision(QuotaActionSilentSwitchBalance, bestBalance, 0, balanceCount, earliestReset, "当前账号余额受限，自动切换至下一余额成员");
            }

            return new QuotaDecision(QuotaActionAllExhausted, 0, 0, 0, earliestReset, "组内所有账号周额与余额均已用完");
        }
    }

    private IEnumerable<long> OrderWeeklyCandidatesNoLock(MergedAccountPool pool, IEnumerable<long> candidates, long curActive, long nowMs)
        => candidates
            .OrderBy(id => ClassifyMemberTier(pool, id, nowMs))
            .ThenBy(id => EffectiveWeeklyPercent(EnsureStatsNoLock(pool, id), nowMs))
            .ThenBy(id => EnsureStatsNoLock(pool, id).DispatchCount)
            .ThenBy(id => id == curActive ? 1 : 0)
            .ThenBy(id => EnsureStatsNoLock(pool, id).LastUsedAtMs)
            .ThenBy(id => id);

    private IEnumerable<long> OrderBalanceCandidatesNoLock(MergedAccountPool pool, IEnumerable<long> candidates)
        => candidates
            .OrderByDescending(id => EnsureStatsNoLock(pool, id).TopupBalance)
            .ThenBy(id => EnsureStatsNoLock(pool, id).DispatchCount)
            .ThenBy(id => EnsureStatsNoLock(pool, id).LastUsedAtMs)
            .ThenBy(id => id);

    public int CountHealthyMembers(MergedAccountPool pool, long? nowMs = null)
    {
        var now = nowMs ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        return pool.MemberAccountIds.Count(id => ClassifyMemberTier(pool, id, now) <= TierBalanceOnly);
    }

    public static bool IsInCooldown(MergedAccountPool pool, long accountId, long nowMs)
        => ClassifyMemberTier(pool, accountId, nowMs) == TierExhausted;

    /// <summary>
    /// 为「新建对话」按周额最优先策略选出最合适的成员账号：
    /// 有周额（已用%最低） > 未探测周额 > 有余额（仅当全部周额耗尽） > 最早解冷。
    /// </summary>
    public PoolRouteResult PickAccountForNewChat(string poolId, bool? heavyMediaStickyOverride = null, long? nowMs = null)
    {
        var now = nowMs ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        lock (gate)
        {
            var pool = data.Pools.FirstOrDefault(p => p.Id == poolId)
                ?? throw new InvalidOperationException("合并组不存在");
            if (pool.MemberAccountIds.Count == 0)
                throw new InvalidOperationException("合并组内无可用账号");

            var sticky = heavyMediaStickyOverride ?? pool.HeavyMediaSticky;
            var weeklyPool = pool.MemberAccountIds.Where(id => ClassifyMemberTier(pool, id, now) <= TierWeeklyUnknown).ToList();
            var balancePool = pool.MemberAccountIds.Where(id => ClassifyMemberTier(pool, id, now) == TierBalanceOnly).ToList();

            long chosen;
            bool allCooled;
            bool allWeeklyExhausted;
            bool willConsumeBalance;
            string reason;

            if (weeklyPool.Count > 0)
            {
                allCooled = false;
                allWeeklyExhausted = false;
                willConsumeBalance = false;
                chosen = OrderWeeklyCandidatesNoLock(pool, weeklyPool, sticky ? -1 : pool.ActiveAccountId, now).First();
                reason = sticky
                    ? "周额优先 · 重度媒体模式：选周额余量最足的子号并粘性驻留"
                    : "周额优先 · 均衡轮转：优先分配给周额余量最足子号";
            }
            else if (balancePool.Count > 0)
            {
                allCooled = false;
                allWeeklyExhausted = true;
                willConsumeBalance = true;
                chosen = OrderBalanceCandidatesNoLock(pool, balancePool).First();
                reason = "组内所有账号周额已用完，已选余额最足子号";
            }
            else
            {
                allCooled = true;
                allWeeklyExhausted = true;
                willConsumeBalance = false;
                chosen = pool.MemberAccountIds
                    .OrderBy(id =>
                    {
                        var st = EnsureStatsNoLock(pool, id);
                        return st.WeeklyResetAtMs > now && (st.CooldownUntilMs <= now || st.WeeklyResetAtMs < st.CooldownUntilMs)
                            ? st.WeeklyResetAtMs : st.CooldownUntilMs;
                    })
                    .ThenBy(id => EnsureStatsNoLock(pool, id).DispatchCount)
                    .First();
                reason = "组内所有子号周额与余额均在冷却中，回退最早解冷子号";
            }

            var stChosen = EnsureStatsNoLock(pool, chosen);
            stChosen.DispatchCount++;
            stChosen.LastUsedAtMs = now;
            pool.ActiveAccountId = chosen;
            pool.UpdatedAtMs = now;
            SaveNoLock();
            return new PoolRouteResult(chosen, allCooled, weeklyPool.Count + balancePool.Count,
                pool.MemberAccountIds.Count, reason, allWeeklyExhausted, willConsumeBalance);
        }
    }

    /// <summary>当前子号额度不足或需要换号续聊时，按周额最优先原则挑出替补子号。</summary>
    public PoolRouteResult TriggerQuotaHandoff(
        string poolId,
        long fromAccountId,
        bool markFromCooldown = true,
        string reason = "quota",
        long cooldownMs = DefaultCooldownMs,
        long? nowMs = null)
    {
        var now = nowMs ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        lock (gate)
        {
            var pool = data.Pools.FirstOrDefault(p => p.Id == poolId)
                ?? throw new InvalidOperationException("合并组不存在");

            if (markFromCooldown && fromAccountId > 0 && pool.MemberAccountIds.Contains(fromAccountId))
            {
                var fromSt = EnsureStatsNoLock(pool, fromAccountId);
                var cleanReason = string.IsNullOrWhiteSpace(reason) ? "quota" : reason.Trim();
                var weeklyOnly = cleanReason is "weekly_exhausted" or "auto_weekly";
                if (weeklyOnly)
                {
                    if (fromSt.WeeklyPercentUsed < 100) fromSt.WeeklyPercentUsed = 100;
                    if (fromSt.TopupBalance <= 0)
                    {
                        fromSt.CooldownUntilMs = fromSt.WeeklyResetAtMs > now
                            ? fromSt.WeeklyResetAtMs
                            : (now + Math.Max(60_000L, cooldownMs));
                        fromSt.CooldownReason = "weekly_exhausted";
                    }
                }
                else
                {
                    fromSt.CooldownUntilMs = fromSt.WeeklyResetAtMs > now && fromSt.TopupBalance <= 0
                        ? Math.Min(fromSt.WeeklyResetAtMs, now + Math.Max(60_000L, cooldownMs))
                        : (now + Math.Max(60_000L, cooldownMs));
                    fromSt.CooldownReason = cleanReason;
                }
            }

            var others = pool.MemberAccountIds.Where(id => id != fromAccountId).ToList();
            if (others.Count == 0)
            {
                SaveNoLock();
                return new PoolRouteResult(0, true, 0, pool.MemberAccountIds.Count,
                    "合并组内仅剩 1 个子号，无替补可切换", AreAllWeeklyQuotasExhausted(pool, now), false);
            }

            var weeklyOthers = others.Where(id => ClassifyMemberTier(pool, id, now) <= TierWeeklyUnknown).ToList();
            var balanceOthers = others.Where(id => ClassifyMemberTier(pool, id, now) == TierBalanceOnly).ToList();

            long target;
            bool allCooled;
            var allWeeklyExhausted = AreAllWeeklyQuotasExhausted(pool, now);
            bool willConsumeBalance;
            string routeReason;

            if (weeklyOthers.Count > 0)
            {
                allCooled = false;
                willConsumeBalance = false;
                target = OrderWeeklyCandidatesNoLock(pool, weeklyOthers, fromAccountId, now).First();
                routeReason = markFromCooldown
                    ? "周额优先：已自动切换至周额余量最足的替补子号续聊"
                    : "已切换至周额余量最足的替补子号续聊";
            }
            else if (balanceOthers.Count > 0)
            {
                allCooled = false;
                willConsumeBalance = true;
                target = OrderBalanceCandidatesNoLock(pool, balanceOthers).First();
                routeReason = "全部账号周额已用完，已切换至有余额的替补子号";
            }
            else
            {
                allCooled = true;
                willConsumeBalance = false;
                target = others
                    .OrderBy(id => EnsureStatsNoLock(pool, id).CooldownUntilMs)
                    .ThenBy(id => EnsureStatsNoLock(pool, id).DispatchCount)
                    .First();
                routeReason = "其他子号均在冷却中，已回退最早解冷替补号";
            }

            var targetSt = EnsureStatsNoLock(pool, target);
            targetSt.DispatchCount++;
            targetSt.LastUsedAtMs = now;
            pool.ActiveAccountId = target;
            pool.UpdatedAtMs = now;
            SaveNoLock();

            var totalHealthy = CountHealthyMembers(pool, now);
            return new PoolRouteResult(target, allCooled, totalHealthy, pool.MemberAccountIds.Count,
                routeReason, allWeeklyExhausted, willConsumeBalance);
        }
    }

    public MergedPoolThread? UpsertThread(
        string poolId,
        long accountId,
        string chatUrl,
        string? rawTitle,
        long stitchedFromAccountId = 0,
        string? stitchedSummary = null,
        bool? heavyMediaSticky = null,
        long? nowMs = null,
        string? accountNameSnapshot = null)
    {
        if (string.IsNullOrWhiteSpace(chatUrl)) return null;
        var normUrl = NormalizeChatUrl(chatUrl);
        if (string.IsNullOrEmpty(normUrl)) return null;
        var now = nowMs ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var snap = (accountNameSnapshot ?? "").Trim();

        lock (gate)
        {
            var pool = data.Pools.FirstOrDefault(p => p.Id == poolId);
            if (pool == null) return null;

            var isNewStub = normUrl.EndsWith("/thread/new", StringComparison.OrdinalIgnoreCase);
            var existing = pool.Threads.FirstOrDefault(t =>
                t.AccountId == accountId && string.Equals(t.ChatUrl, normUrl, StringComparison.OrdinalIgnoreCase));
            var stubToUpgrade = !isNewStub
                ? pool.Threads.FirstOrDefault(t =>
                    t.AccountId == accountId && t.ChatUrl.EndsWith("/thread/new", StringComparison.OrdinalIgnoreCase))
                : null;

            var cleanTitle = CleanThreadTitle(rawTitle, pool.Name);
            if (existing != null)
            {
                if (stubToUpgrade != null) pool.Threads.Remove(stubToUpgrade);
                if (!string.IsNullOrWhiteSpace(rawTitle)) existing.Title = cleanTitle;
                if (snap.Length > 0) existing.AccountNameSnapshot = snap;
                if (stitchedFromAccountId > 0)
                {
                    existing.StitchedFromAccountId = stitchedFromAccountId;
                    existing.HandoffCount++;
                }
                if (!string.IsNullOrWhiteSpace(stitchedSummary)) existing.StitchedSummary = stitchedSummary.Trim();
                if (heavyMediaSticky.HasValue) existing.HeavyMediaSticky = heavyMediaSticky.Value;
                if (pool.MemberAccountIds.Contains(accountId) && existing.IsUnavailable)
                {
                    existing.UnavailableReason = "";
                    existing.UnavailableAtMs = 0;
                }
                existing.UpdatedAtMs = now;
            }
            else if (stubToUpgrade != null)
            {
                existing = stubToUpgrade;
                existing.ChatUrl = normUrl;
                if (!string.IsNullOrWhiteSpace(rawTitle)) existing.Title = cleanTitle;
                if (snap.Length > 0) existing.AccountNameSnapshot = snap;
                if (stitchedFromAccountId > 0)
                {
                    existing.StitchedFromAccountId = stitchedFromAccountId;
                    existing.HandoffCount++;
                }
                if (!string.IsNullOrWhiteSpace(stitchedSummary)) existing.StitchedSummary = stitchedSummary.Trim();
                if (heavyMediaSticky.HasValue) existing.HeavyMediaSticky = heavyMediaSticky.Value;
                if (pool.MemberAccountIds.Contains(accountId) && existing.IsUnavailable)
                {
                    existing.UnavailableReason = "";
                    existing.UnavailableAtMs = 0;
                }
                existing.UpdatedAtMs = now;
            }
            else
            {
                existing = new MergedPoolThread
                {
                    Id = "th_" + RandomHex(4),
                    Title = cleanTitle,
                    AccountId = accountId,
                    AccountNameSnapshot = snap,
                    ChatUrl = normUrl,
                    HeavyMediaSticky = heavyMediaSticky ?? pool.HeavyMediaSticky,
                    HandoffCount = stitchedFromAccountId > 0 ? 1 : 0,
                    StitchedFromAccountId = stitchedFromAccountId,
                    StitchedSummary = stitchedSummary?.Trim() ?? "",
                    CreatedAtMs = now,
                    UpdatedAtMs = now,
                };
                pool.Threads.Insert(0, existing);
            }

            TrimAndSortThreadsNoLock(pool);
            pool.UpdatedAtMs = now;
            SaveNoLock();
            return CloneThread(existing);
        }
    }

    public int SyncScrapedThreads(string poolId, long accountId, IReadOnlyList<(string Url, string Title)> scraped, long? nowMs = null, string? accountNameSnapshot = null)
    {
        if (scraped == null || scraped.Count == 0) return 0;
        var now = nowMs ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var snap = (accountNameSnapshot ?? "").Trim();
        lock (gate)
        {
            var pool = data.Pools.FirstOrDefault(p => p.Id == poolId);
            if (pool == null || !pool.MemberAccountIds.Contains(accountId)) return 0;

            var changed = 0;
            for (var i = 0; i < scraped.Count; i++)
            {
                var normUrl = NormalizeChatUrl(scraped[i].Url);
                if (string.IsNullOrEmpty(normUrl)) continue;
                var title = (scraped[i].Title ?? "").Trim();
                if (title.Length == 0) continue;
                if (title.Length > 64) title = title[..64] + "…";

                var existing = pool.Threads.FirstOrDefault(t =>
                    t.AccountId == accountId && string.Equals(t.ChatUrl, normUrl, StringComparison.OrdinalIgnoreCase));
                if (existing != null)
                {
                    if (snap.Length > 0 && !string.Equals(existing.AccountNameSnapshot, snap, StringComparison.Ordinal))
                    {
                        existing.AccountNameSnapshot = snap;
                        changed++;
                    }
                    if (!string.Equals(existing.Title, title, StringComparison.Ordinal)
                        && !existing.Title.StartsWith($"【{pool.Name}】", StringComparison.Ordinal))
                    {
                        existing.Title = title;
                        changed++;
                    }
                    if (existing.IsUnavailable)
                    {
                        existing.UnavailableReason = "";
                        existing.UnavailableAtMs = 0;
                        changed++;
                    }
                }
                else
                {
                    pool.Threads.Add(new MergedPoolThread
                    {
                        Id = "th_" + RandomHex(4),
                        Title = title,
                        AccountId = accountId,
                        AccountNameSnapshot = snap,
                        ChatUrl = normUrl,
                        CreatedAtMs = now - (i * 1000L),
                        UpdatedAtMs = now - (i * 1000L),
                    });
                    changed++;
                }
            }
            if (changed > 0)
            {
                TrimAndSortThreadsNoLock(pool);
                SaveNoLock();
            }
            return changed;
        }
    }

    /// <summary>
    /// 把从原账号 WebView 提取的上下文与图/视频媒体落盘，并生成续聊提示词与 Level 3A DOM 缝合只读 HTML。
    /// </summary>
    public SavedHandoffPackage SaveHandoffPackage(
        string poolId,
        string poolName,
        string fromAccountName,
        IReadOnlyList<HandoffTurn> turns,
        IReadOnlyList<ExtractedMediaPayload> mediaPayloads,
        bool videoUsedKeyframesOnly,
        string? userDraftInstruction,
        bool chinese,
        IReadOnlyList<string>? extraPreviewDataUrls = null)
        => SaveHandoffPackageWithPreSavedMedia(
            null, poolId, poolName, fromAccountName, turns,
            null, mediaPayloads, extraPreviewDataUrls, videoUsedKeyframesOnly, userDraftInstruction, chinese);

    public SavedHandoffPackage SaveHandoffPackageWithPreSavedMedia(
        string? preCreatedWorkDir,
        string poolId,
        string poolName,
        string fromAccountName,
        IReadOnlyList<HandoffTurn> turns,
        IReadOnlyList<string>? preSavedMediaPaths,
        IReadOnlyList<ExtractedMediaPayload> mediaPayloads,
        IReadOnlyList<string>? extraPreviewDataUrls,
        bool videoUsedKeyframesOnly,
        string? userDraftInstruction,
        bool chinese)
    {
        var nowUtc = DateTime.UtcNow;
        var dir = string.IsNullOrWhiteSpace(preCreatedWorkDir)
            ? CreateHandoffWorkDir(poolId)
            : preCreatedWorkDir;
        Directory.CreateDirectory(dir);

        var transcript = BuildTranscriptMarkdown(poolName, fromAccountName, turns, userDraftInstruction, chinese);
        var transcriptPath = Path.Combine(dir, "handoff_context.md");
        File.WriteAllText(transcriptPath, transcript, Utf8NoBom);

        var savedMediaPaths = new List<string>();
        if (preSavedMediaPaths != null)
        {
            foreach (var p in preSavedMediaPaths)
            {
                if (!string.IsNullOrWhiteSpace(p) && File.Exists(p) && new FileInfo(p).Length > 0)
                    savedMediaPaths.Add(p);
            }
        }
        var previewDataUrls = new List<string>();
        if (extraPreviewDataUrls != null)
        {
            foreach (var p in extraPreviewDataUrls)
            {
                if (!string.IsNullOrWhiteSpace(p)
                    && p.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase)
                    && p.Length <= 350_000
                    && previewDataUrls.Count < 3)
                {
                    previewDataUrls.Add(p);
                }
            }
        }
        var index = savedMediaPaths.Count;
        foreach (var m in mediaPayloads)
        {
            if (string.IsNullOrWhiteSpace(m.Base64Data)) continue;
            index++;
            try
            {
                var pureB64 = StripDataUrlPrefix(m.Base64Data);
                var bytes = Convert.FromBase64String(pureB64);
                if (bytes.Length == 0) continue;
                var ext = GuessExtension(m.MimeType, m.FileName, m.Kind);
                var safeName = $"{index:D2}_{SanitizeFileBase(m.FileName, m.Kind)}{ext}";
                var fullPath = Path.Combine(dir, safeName);
                File.WriteAllBytes(fullPath, bytes);
                savedMediaPaths.Add(fullPath);

                if (m.Kind is "image" or "video_keyframe" && previewDataUrls.Count < 3 && bytes.Length <= 250 * 1024)
                {
                    var mime = string.IsNullOrWhiteSpace(m.MimeType) ? "image/png" : m.MimeType;
                    previewDataUrls.Add($"data:{mime};base64,{pureB64}");
                }
            }
            catch
            {
                // 单个媒体解码失败不影响整体上下文续聊
            }
        }

        CleanupOldMediaDirectoriesNoLock(nowUtc, dir);

        var prompt = BuildHandoffPrompt(poolName, transcript, savedMediaPaths, videoUsedKeyframesOnly, userDraftInstruction, chinese);
        var stitchedHtml = BuildStitchedHistoryHtml(poolName, fromAccountName, turns, previewDataUrls, chinese);
        return new SavedHandoffPackage(dir, transcriptPath, savedMediaPaths, previewDataUrls, videoUsedKeyframesOnly, prompt, stitchedHtml);
    }

    public static string BuildTranscriptMarkdown(
        string poolName,
        string fromAccountName,
        IReadOnlyList<HandoffTurn> turns,
        string? userDraft,
        bool chinese)
    {
        var sb = new StringBuilder();
        sb.AppendLine(chinese
            ? $"# 【{poolName}】跨账号续接上下文（原节点：{fromAccountName}）"
            : $"# [{poolName}] Cross-Account Continuation Context (From: {fromAccountName})");
        sb.AppendLine();
        if (turns.Count == 0)
        {
            sb.AppendLine(chinese ? "（原对话无提取文本，请直接查看所附媒体文件与最新指令。）" : "(No prior transcript extracted; inspect attached media and instruction.)");
        }
        else
        {
            var start = Math.Max(0, turns.Count - 10);
            for (var i = start; i < turns.Count; i++)
            {
                var t = turns[i];
                var roleLabel = string.Equals(t.Role, "user", StringComparison.OrdinalIgnoreCase)
                    ? (chinese ? "用户" : "User")
                    : (chinese ? "助手" : "Assistant");
                sb.AppendLine($"### {roleLabel}");
                var body = (t.Text ?? "").Trim();
                if (body.Length > 2000) body = body[..2000] + "\n…(truncated)";
                sb.AppendLine(body);
                sb.AppendLine();
            }
        }
        if (!string.IsNullOrWhiteSpace(userDraft))
        {
            sb.AppendLine(chinese ? "### 用户本次待发修改/追问" : "### Pending Follow-up Instruction");
            sb.AppendLine(userDraft.Trim());
        }
        return sb.ToString();
    }

    public static string BuildHandoffPrompt(
        string poolName,
        string transcriptMarkdown,
        IReadOnlyList<string> savedMediaPaths,
        bool videoUsedKeyframesOnly,
        string? userDraftInstruction,
        bool chinese)
    {
        var hasMedia = savedMediaPaths != null && savedMediaPaths.Count > 0;
        var hasDraft = !string.IsNullOrWhiteSpace(userDraftInstruction);
        var sb = new StringBuilder();
        if (chinese)
        {
            if (hasDraft)
            {
                if (videoUsedKeyframesOnly)
                    sb.AppendLine("请参考附件中的前序对话与视频关键帧，按以下要求继续：");
                else if (hasMedia)
                    sb.AppendLine("请结合附件中的前序对话与媒体文件继续：");
                else
                    sb.AppendLine("请参考附件中的前序对话继续：");
                sb.Append(userDraftInstruction!.Trim());
            }
            else
            {
                if (videoUsedKeyframesOnly)
                    sb.Append("已附上刚才的对话记录与原视频关键帧，请确认已承接并等待我的下一步修改指令。");
                else if (hasMedia)
                    sb.Append("已附上刚才的对话记录与生成的媒体，请确认已承接并等待我的下一步指令。");
                else
                    sb.Append("已附上刚才的对话记录，请确认已承接并等待我的下一步指令。");
            }
        }
        else
        {
            if (hasDraft)
            {
                if (videoUsedKeyframesOnly)
                    sb.AppendLine("Using the attached prior context and video keyframes, continue with:");
                else if (hasMedia)
                    sb.AppendLine("Continuing from the attached prior context and media:");
                else
                    sb.AppendLine("Continuing from the attached prior context:");
                sb.Append(userDraftInstruction!.Trim());
            }
            else
            {
                if (videoUsedKeyframesOnly)
                    sb.Append("Attached the prior context and video keyframes—please confirm and wait for my next edit.");
                else if (hasMedia)
                    sb.Append("Attached the prior context and generated media—please confirm and wait for my next instruction.");
                else
                    sb.Append("Attached the prior conversation context—please confirm and wait for my next instruction.");
            }
        }
        return sb.ToString().Trim();
    }

    public static string BuildStitchedHistoryHtml(
        string poolName,
        string fromAccountName,
        IReadOnlyList<HandoffTurn> turns,
        IReadOnlyList<string> previewDataUrls,
        bool chinese)
    {
        var sb = new StringBuilder();
        var clean = new List<HandoffTurn>();
        foreach (var t in turns)
        {
            var b = (t.Text ?? "").Trim();
            if (b.Length == 0 || b == "找不到图片" || b.Equals("Image not found", StringComparison.OrdinalIgnoreCase)) continue;
            clean.Add(new HandoffTurn(t.Role, b));
        }
        var start = Math.Max(0, clean.Count - 5);
        var selected = new List<HandoffTurn>();
        var hasUser = false;
        for (var i = start; i < clean.Count; i++)
        {
            if (string.Equals(clean[i].Role, "user", StringComparison.OrdinalIgnoreCase)) hasUser = true;
            selected.Add(clean[i]);
        }
        if (!hasUser)
        {
            for (var i = start - 1; i >= 0; i--)
            {
                if (string.Equals(clean[i].Role, "user", StringComparison.OrdinalIgnoreCase))
                {
                    selected.Insert(0, clean[i]);
                    break;
                }
            }
        }
        foreach (var t in selected)
        {
            var isUser = string.Equals(t.Role, "user", StringComparison.OrdinalIgnoreCase);
            var cls = isUser ? "muse-stitch-turn muse-stitch-user" : "muse-stitch-turn muse-stitch-assistant";
            var body = t.Text;
            if (body.Length > 600) body = body[..600] + "…";
            sb.Append($"<div class=\"{cls}\"><div class=\"muse-stitch-body\">{HtmlEncode(body).Replace("\n", "<br/>")}</div></div>");
        }

        if (previewDataUrls.Count > 0)
        {
            sb.Append("<div class=\"muse-stitch-media\">");
            foreach (var url in previewDataUrls)
            {
                if (!url.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase)) continue;
                sb.Append($"<img src=\"{HtmlEncode(url)}\" class=\"muse-stitch-thumb\"/>");
            }
            sb.Append("</div>");
        }

        var divider = chinese
            ? $"已接续前序对话（原：{fromAccountName}）"
            : $"Continued from {fromAccountName}";
        sb.Append("<div class=\"muse-stitch-divider\">").Append(HtmlEncode(divider)).Append("</div>");
        return sb.ToString();
    }

    private static string CleanThreadTitle(string? raw, string poolName)
    {
        var t = (raw ?? "").Trim();
        if (t.Length == 0 || t.Equals("Muse", StringComparison.OrdinalIgnoreCase))
            return $"【{poolName}】新对话";
        if (t.Length > 64) t = t[..64] + "…";
        return t;
    }

    private static string NormalizeChatUrl(string url)
    {
        var trimmed = url.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)) return "";
        if (uri.Scheme != "https" && uri.Scheme != "http") return "";
        if (string.IsNullOrEmpty(uri.AbsolutePath) || uri.AbsolutePath == "/") return "";
        var lower = uri.AbsolutePath.ToLowerInvariant();
        if (!(lower.StartsWith("/thread/", StringComparison.Ordinal)
            || lower.StartsWith("/chat/", StringComparison.Ordinal)
            || lower.StartsWith("/space/", StringComparison.Ordinal)))
            return "";
        return $"{uri.Scheme}://{uri.Authority}{uri.AbsolutePath}";
    }

    private static void TrimAndSortThreadsNoLock(MergedAccountPool pool)
    {
        pool.Threads.Sort((a, b) => b.UpdatedAtMs.CompareTo(a.UpdatedAtMs));
        if (pool.Threads.Count > MaxThreadsPerPool)
            pool.Threads.RemoveRange(MaxThreadsPerPool, pool.Threads.Count - MaxThreadsPerPool);
    }

    private static PoolMemberStats EnsureStatsNoLock(MergedAccountPool pool, long accountId)
    {
        var key = accountId.ToString();
        if (!pool.MemberStats.TryGetValue(key, out var s))
        {
            s = new PoolMemberStats();
            pool.MemberStats[key] = s;
        }
        return s;
    }

    private static List<long> NormalizeMemberIds(IReadOnlyCollection<long>? raw)
    {
        var list = new List<long>();
        var seen = new HashSet<long>();
        if (raw == null) return list;
        foreach (var id in raw)
        {
            if (id > 0 && seen.Add(id)) list.Add(id);
        }
        return list;
    }

    private MergedPoolFileData LoadNoLock()
    {
        if (!File.Exists(storeFilePath)) return new MergedPoolFileData();
        try
        {
            var raw = File.ReadAllText(storeFilePath, Encoding.UTF8).TrimStart('\uFEFF');
            var parsed = JsonSerializer.Deserialize<MergedPoolFileData>(raw, JsonOpts);
            if (parsed == null || parsed.SchemaVersion != CurrentSchemaVersion) return new MergedPoolFileData();
            parsed.Pools ??= new();
            foreach (var p in parsed.Pools)
            {
                p.Avatar ??= "";
                p.AvatarImage ??= "";
                p.Proxy ??= "";
                p.ShortcutToken ??= "";
                p.Tags ??= new();
                p.MemberAccountIds ??= new();
                p.MemberStats ??= new();
                p.Threads ??= new();
                if (p.QuotaPolicyVersion < CurrentQuotaPolicyVersion)
                {
                    p.AutoHandoffOnQuota = true;
                    p.QuotaPolicyVersion = CurrentQuotaPolicyVersion;
                }
                foreach (var st in p.MemberStats.Values)
                {
                    st.CooldownReason ??= "";
                    st.WeeklyQuotaStatus ??= "";
                    st.UsageLabel ??= "";
                    st.TopupLabel ??= "";
                }
                p.Threads.RemoveAll(t => string.IsNullOrEmpty(NormalizeChatUrl(t.ChatUrl ?? "")));
                foreach (var t in p.Threads)
                {
                    t.AccountNameSnapshot ??= "";
                    t.UnavailableReason ??= "";
                }
            }
            return parsed;
        }
        catch
        {
            return new MergedPoolFileData();
        }
    }

    private void SaveNoLock()
    {
        var json = JsonSerializer.Serialize(data, JsonOpts);
        var tmp = storeFilePath + ".tmp." + RandomHex(4);
        File.WriteAllText(tmp, json, Utf8NoBom);
        File.Move(tmp, storeFilePath, overwrite: true);
    }

    private void CleanupOldMediaDirectoriesNoLock(DateTime nowUtc, string? protectedDir)
    {
        try
        {
            if (!Directory.Exists(mediaRootDir)) return;
            var cutoff = nowUtc - HandoffMediaTtl;
            var protectedFull = string.IsNullOrEmpty(protectedDir) ? null : Path.GetFullPath(protectedDir);
            var allRemaining = new List<DirectoryInfo>();
            foreach (var poolDir in Directory.GetDirectories(mediaRootDir))
            {
                var poolValid = new List<DirectoryInfo>();
                foreach (var hoPath in Directory.GetDirectories(poolDir))
                {
                    var di = new DirectoryInfo(hoPath);
                    var isProtected = protectedFull != null
                        && string.Equals(Path.GetFullPath(di.FullName), protectedFull, StringComparison.OrdinalIgnoreCase);
                    if (isProtected)
                    {
                        poolValid.Add(di);
                        continue;
                    }
                    if (di.LastWriteTimeUtc < cutoff)
                    {
                        try { Directory.Delete(di.FullName, recursive: true); } catch { }
                    }
                    else
                    {
                        poolValid.Add(di);
                    }
                }
                poolValid.Sort((a, b) => b.LastWriteTimeUtc.CompareTo(a.LastWriteTimeUtc));
                for (var i = MaxHandoffDirsPerPool; i < poolValid.Count; i++)
                {
                    var victim = poolValid[i];
                    if (protectedFull != null
                        && string.Equals(Path.GetFullPath(victim.FullName), protectedFull, StringComparison.OrdinalIgnoreCase))
                        continue;
                    try { Directory.Delete(victim.FullName, recursive: true); } catch { }
                }
                for (var i = 0; i < Math.Min(MaxHandoffDirsPerPool, poolValid.Count); i++)
                {
                    if (Directory.Exists(poolValid[i].FullName)) allRemaining.Add(poolValid[i]);
                }
            }
            var sizes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            long totalBytes = 0;
            foreach (var di in allRemaining)
            {
                var sz = DirSizeBytes(di);
                sizes[di.FullName] = sz;
                totalBytes += sz;
            }
            if (totalBytes > MaxHandoffTotalBytes)
            {
                allRemaining.Sort((a, b) => a.LastWriteTimeUtc.CompareTo(b.LastWriteTimeUtc));
                foreach (var di in allRemaining)
                {
                    if (totalBytes <= MaxHandoffTotalBytes) break;
                    if (protectedFull != null
                        && string.Equals(Path.GetFullPath(di.FullName), protectedFull, StringComparison.OrdinalIgnoreCase))
                        continue;
                    try { Directory.Delete(di.FullName, recursive: true); } catch { }
                    if (sizes.TryGetValue(di.FullName, out var sz)) totalBytes -= sz;
                }
            }
        }
        catch { }
    }

    private static long DirSizeBytes(DirectoryInfo di)
    {
        long sum = 0;
        try
        {
            foreach (var f in di.EnumerateFiles("*", SearchOption.AllDirectories))
                sum += f.Length;
        }
        catch { }
        return sum;
    }

    private static string StripDataUrlPrefix(string b64)
    {
        var idx = b64.IndexOf("base64,", StringComparison.OrdinalIgnoreCase);
        return idx >= 0 ? b64[(idx + 7)..] : b64;
    }

    private static string GuessExtension(string? mime, string? fileName, string kind)
    {
        var m = (mime ?? "").ToLowerInvariant();
        if (m.Contains("webp")) return ".webp";
        if (m.Contains("jpeg") || m.Contains("jpg")) return ".jpg";
        if (m.Contains("gif")) return ".gif";
        if (m.Contains("png")) return ".png";
        if (m.Contains("webm")) return ".webm";
        if (m.Contains("quicktime")) return ".mov";
        if (m.Contains("mp4")) return ".mp4";
        if (!string.IsNullOrWhiteSpace(fileName))
        {
            var ext = Path.GetExtension(fileName).ToLowerInvariant();
            if (ext is ".png" or ".jpg" or ".jpeg" or ".webp" or ".gif" or ".mp4" or ".webm" or ".mov")
                return ext;
        }
        if (kind == "video") return ".mp4";
        return ".png";
    }

    private static string SanitizeFileBase(string? fileName, string fallback)
    {
        var raw = Path.GetFileNameWithoutExtension(fileName ?? "");
        if (string.IsNullOrWhiteSpace(raw)) raw = fallback;
        var sb = new StringBuilder();
        foreach (var ch in raw)
        {
            if (char.IsLetterOrDigit(ch) || ch is '_' or '-') sb.Append(ch);
            else sb.Append('_');
        }
        var res = sb.ToString().Trim('_');
        if (res.Length == 0) res = fallback;
        return res.Length > 32 ? res[..32] : res;
    }

    private static string SanitizeId(string id)
    {
        var sb = new StringBuilder();
        foreach (var ch in id)
        {
            if (char.IsLetterOrDigit(ch) || ch is '_' or '-') sb.Append(ch);
        }
        return sb.Length > 0 ? sb.ToString() : "pool";
    }

    private static string HtmlEncode(string s)
        => s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");

    private static string RandomHex(int byteLen)
    {
        var b = RandomNumberGenerator.GetBytes(byteLen);
        return Convert.ToHexString(b).ToLowerInvariant();
    }

    private static MergedAccountPool ClonePool(MergedAccountPool p) => new()
    {
        Id = p.Id,
        Name = p.Name,
        Avatar = p.Avatar ?? "",
        AvatarImage = p.AvatarImage ?? "",
        Proxy = p.Proxy ?? "",
        ForceProxy = p.ForceProxy,
        Tags = p.Tags != null ? new List<string>(p.Tags) : new(),
        ShortcutToken = p.ShortcutToken ?? "",
        MemberAccountIds = new List<long>(p.MemberAccountIds),
        ActiveAccountId = p.ActiveAccountId,
        HeavyMediaSticky = p.HeavyMediaSticky,
        AutoHandoffOnQuota = p.AutoHandoffOnQuota,
        QuotaPolicyVersion = p.QuotaPolicyVersion,
        BalanceApprovedUntilResetMs = p.BalanceApprovedUntilResetMs,
        CreatedAtMs = p.CreatedAtMs,
        UpdatedAtMs = p.UpdatedAtMs,
        MemberStats = p.MemberStats.ToDictionary(
            kv => kv.Key,
            kv => new PoolMemberStats
            {
                DispatchCount = kv.Value.DispatchCount,
                CooldownUntilMs = kv.Value.CooldownUntilMs,
                CooldownReason = kv.Value.CooldownReason ?? "",
                LastUsedAtMs = kv.Value.LastUsedAtMs,
                WeeklyPercentUsed = kv.Value.WeeklyPercentUsed,
                WeeklyQuotaStatus = kv.Value.WeeklyQuotaStatus ?? "",
                WeeklyResetAtMs = kv.Value.WeeklyResetAtMs,
                TopupBalance = kv.Value.TopupBalance,
                TopupTotal = kv.Value.TopupTotal,
                UsageLabel = kv.Value.UsageLabel ?? "",
                TopupLabel = kv.Value.TopupLabel ?? "",
                QuotaCheckedAtMs = kv.Value.QuotaCheckedAtMs,
            }),
        Threads = p.Threads.Select(CloneThread).ToList(),
    };

    private static MergedPoolThread CloneThread(MergedPoolThread t) => new()
    {
        Id = t.Id,
        Title = t.Title,
        AccountId = t.AccountId,
        AccountNameSnapshot = t.AccountNameSnapshot ?? "",
        ChatUrl = t.ChatUrl,
        HeavyMediaSticky = t.HeavyMediaSticky,
        HandoffCount = t.HandoffCount,
        StitchedFromAccountId = t.StitchedFromAccountId,
        StitchedSummary = t.StitchedSummary,
        UnavailableReason = t.UnavailableReason ?? "",
        UnavailableAtMs = t.UnavailableAtMs,
        CreatedAtMs = t.CreatedAtMs,
        UpdatedAtMs = t.UpdatedAtMs,
    };
}
