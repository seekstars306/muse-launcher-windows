using MuseLauncher.Core;
using Xunit;

namespace MuseLauncher.Core.Tests;

public sealed class MergedPoolStoreTests : IDisposable
{
    private readonly string tempDir;

    public MergedPoolStoreTests()
    {
        tempDir = Path.Combine(Path.GetTempPath(), "muse_pool_test_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(tempDir, recursive: true); } catch { }
    }

    [Fact]
    public void CreatePool_EnforcesMinMembersAndNoDuplicatesAcrossPools()
    {
        var store = new MergedPoolStore(tempDir);
        Assert.Throws<ArgumentException>(() => store.CreatePool("TooSmall", new long[] { 1 }));

        var p1 = store.CreatePool("金融组", new long[] { 1, 2, 3 });
        Assert.Equal("金融组", p1.Name);
        Assert.Equal(new long[] { 1, 2, 3 }, p1.MemberAccountIds);
        Assert.Equal(1, p1.ActiveAccountId);
        Assert.Equal(p1.Id, store.GetActivePoolId());

        // 同一账号不能同时加入两个合并池
        Assert.Throws<InvalidOperationException>(() => store.CreatePool("冲突组", new long[] { 3, 4 }));

        // 重载持久化验证
        var reloaded = new MergedPoolStore(tempDir);
        var found = reloaded.FindPoolForAccount(2);
        Assert.NotNull(found);
        Assert.Equal(p1.Id, found!.Id);
    }

    [Fact]
    public void PickAccountForNewChat_RoundRobinsAndRespectsCooldown()
    {
        var store = new MergedPoolStore(tempDir);
        var pool = store.CreatePool("日常池", new long[] { 10, 20, 30 }, nowMs: 1_000_000L);

        // 连续 3 次新对话均匀摊到 3 个账号（首次避开默认 activeAccountId=10，轮转到 20 -> 30 -> 10）
        var r1 = store.PickAccountForNewChat(pool.Id, heavyMediaStickyOverride: false, nowMs: 1_001_000L);
        var r2 = store.PickAccountForNewChat(pool.Id, heavyMediaStickyOverride: false, nowMs: 1_002_000L);
        var r3 = store.PickAccountForNewChat(pool.Id, heavyMediaStickyOverride: false, nowMs: 1_003_000L);
        Assert.Equal(new long[] { 10, 20, 30 }, new[] { r1.AccountId, r2.AccountId, r3.AccountId }.OrderBy(x => x).ToArray());

        // 将 r3 触发额度冷却换号 -> 选出剩余最健康号，且不再派给冷却号
        var ho = store.TriggerQuotaHandoff(pool.Id, r3.AccountId, markFromCooldown: true, reason: "quota", cooldownMs: 600_000L, nowMs: 1_004_000L);
        Assert.False(ho.AllInCooldown);
        Assert.NotEqual(r3.AccountId, ho.AccountId);
        Assert.Equal(2, ho.HealthyMemberCount);

        // 解除冷却后恢复全部健康
        store.ClearMemberCooldown(pool.Id, r3.AccountId);
        var updated = store.GetPool(pool.Id)!;
        Assert.Equal(3, store.CountHealthyMembers(updated, nowMs: 1_005_000L));
    }

    [Fact]
    public void UpdatePoolMembers_WarnsOrphanedThreadsAndReassignsActive()
    {
        var store = new MergedPoolStore(tempDir);
        var pool = store.CreatePool("视频组", new long[] { 1, 2, 3 });
        store.UpsertThread(pool.Id, 1, "https://muse.ai/chat/aaa", "金融早报");
        store.UpsertThread(pool.Id, 2, "https://muse.ai/chat/bbb", "配图优化");

        // 移出当前活跃账号 1，加入账号 4
        var res = store.UpdatePoolMembers(pool.Id, "视频组Pro", new long[] { 2, 3, 4 });
        Assert.Equal("视频组Pro", res.Pool.Name);
        Assert.Equal(new long[] { 1 }, res.RemovedAccountIds);
        Assert.Equal(1, res.OrphanedThreadCount);
        Assert.NotEqual(1, res.Pool.ActiveAccountId);
    }

    [Fact]
    public void SaveHandoffPackage_AndBridgeEventParser_HandleMediaAndStitching()
    {
        var store = new MergedPoolStore(tempDir);
        var pool = store.CreatePool("图视频组", new long[] { 1, 2 });

        var tinyPng = Convert.ToBase64String(new byte[] { 0x89, 0x50, 0x4E, 0x47, 1, 2, 3, 4 });
        var pkg = store.SaveHandoffPackage(
            pool.Id,
            pool.Name,
            "Muse 1",
            new[]
            {
                new HandoffTurn("user", "生成一个金融科技开场视频"),
                new HandoffTurn("assistant", "已生成 10 秒竖屏开场视频"),
            },
            new[] { new ExtractedMediaPayload("video_keyframe", "frame.png", "image/png", "data:image/png;base64," + tinyPng) },
            videoUsedKeyframesOnly: true,
            userDraftInstruction: "把色调改成深蓝赛博风格",
            chinese: true);

        Assert.True(File.Exists(pkg.TranscriptPath));
        Assert.Single(pkg.MediaFilePaths);
        Assert.True(File.Exists(pkg.MediaFilePaths[0]));
        Assert.Contains("关键帧", pkg.PromptText);
        Assert.Contains("深蓝赛博风格", pkg.PromptText);
        Assert.True(pkg.PromptText.Length < 200);
        Assert.Contains("muse-stitch-divider", pkg.StitchedHtml);
        Assert.DoesNotContain("muse-stitch-header", pkg.StitchedHtml);
        Assert.DoesNotContain("muse-stitch-role", pkg.StitchedHtml);

        Assert.True(store.GetPool(pool.Id)!.AutoHandoffOnQuota);
        store.SetAutoHandoffOnQuota(pool.Id, false);
        var reloaded = new MergedPoolStore(tempDir);
        Assert.False(reloaded.GetPool(pool.Id)!.AutoHandoffOnQuota);
        reloaded.SetAutoHandoffOnQuota(pool.Id, true);
        Assert.True(new MergedPoolStore(tempDir).GetPool(pool.Id)!.AutoHandoffOnQuota);

        var parsed = MergedPoolBridgeHelper.ParsePoolEvent("""
            {"__musePool":true,"type":"HANDOFF_SNAPSHOT","token":"tok1","accountId":1,"userDraft":"改背景","videoUsedKeyframesOnly":true,"turns":[{"role":"user","text":"画一只猫"}],"media":[{"kind":"image","fileName":"cat.png","mimeType":"image/png","base64Data":"AAAA"}]}
            """);
        Assert.NotNull(parsed);
        Assert.Equal("HANDOFF_SNAPSHOT", parsed!.Type);
        Assert.Equal("tok1", parsed.Token);
        Assert.Single(parsed.Turns);
        Assert.Single(parsed.Media);
        Assert.True(parsed.VideoUsedKeyframesOnly);
    }

    [Fact]
    public void ThreadUpgrade_AndHandoffMediaPruning_EnforceBudget()
    {
        var dir = Path.Combine(Path.GetTempPath(), "muse_pool_prune_" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new MergedPoolStore(dir);
            var pool = store.CreatePool("视频组", new long[] { 1, 2 }, nowMs: 1000);

            store.UpsertThread(pool.Id, 1, "https://muse.ai/thread/new", null, nowMs: 2000);
            Assert.Null(store.UpsertThread(pool.Id, 1, "https://muse.ai/feed", null, nowMs: 2100));
            Assert.Null(store.UpsertThread(pool.Id, 1, "https://muse.ai/ideas", null, nowMs: 2200));
            Assert.Null(store.UpsertThread(pool.Id, 1, "https://muse.ai/library/artifacts", null, nowMs: 2300));
            store.UpsertThread(pool.Id, 1, "https://muse.ai/thread/abc12345-6789", "蓝色小球动画", nowMs: 3000);
            var after = store.GetPool(pool.Id)!;
            Assert.Single(after.Threads);
            Assert.Equal("蓝色小球动画", after.Threads[0].Title);

            for (var i = 0; i < 6; i++)
            {
                var pkg = store.SaveHandoffPackage(
                    pool.Id, pool.Name, "Muse 1",
                    new[] { new HandoffTurn("user", $"轮次 {i}") },
                    Array.Empty<ExtractedMediaPayload>(),
                    videoUsedKeyframesOnly: false,
                    userDraftInstruction: "",
                    chinese: true,
                    extraPreviewDataUrls: new[] { "data:image/jpeg;base64,AAAA" });
                Directory.SetLastWriteTimeUtc(Path.GetDirectoryName(pkg.TranscriptPath)!, DateTime.UtcNow.AddMinutes(-(6 - i)));
            }
            store.PruneHandoffMedia();
            var poolMediaDir = Path.Combine(dir, "handoff_media", pool.Id);
            var dirs = Directory.GetDirectories(poolMediaDir);
            Assert.True(dirs.Length <= MergedPoolStore.MaxHandoffDirsPerPool, $"Expected <= 2 dirs, got {dirs.Length}");

            // 验证 Windows 分片流式事件解析与阅后即焚清理
            var beginEv = MergedPoolBridgeHelper.ParsePoolEvent("""
                {"__musePool":true,"type":"MEDIA_BEGIN","token":"t9","kind":"video","fileName":"prior_video.mp4","mimeType":"video/mp4"}
                """);
            Assert.NotNull(beginEv);
            Assert.Equal("MEDIA_BEGIN", beginEv!.Type);
            Assert.Equal("video/mp4", beginEv.MimeType);

            var chunkEv = MergedPoolBridgeHelper.ParsePoolEvent("""
                {"__musePool":true,"type":"MEDIA_CHUNK","token":"t9","data":"AQIDBA=="}
                """);
            Assert.NotNull(chunkEv);
            Assert.Equal("AQIDBA==", chunkEv!.ChunkData);

            var burnDir = Path.Combine(dir, "burn_test");
            Directory.CreateDirectory(burnDir);
            var fakeVid = Path.Combine(burnDir, "01_prior_video.mp4");
            File.WriteAllBytes(fakeVid, new byte[] { 1, 2, 3, 4 });
            Assert.Equal(1, MergedPoolStore.DeleteTempMediaFiles(new[] { fakeVid }));
            Assert.False(File.Exists(fakeVid));
            Assert.False(Directory.Exists(burnDir));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void PoolConfig_AndUnavailableThreads_TrackRemovalsDeletesRestoresAndLaunchCommand()
    {
        var store = new MergedPoolStore(tempDir);
        var pool = store.CreatePool("联合工作组", new long[] { 1, 2, 3 }, nowMs: 1000);

        Assert.True(store.UpdatePoolConfig(
            pool.Id, "主工作组", "联", "C:\\avatars\\pool.png",
            "http://127.0.0.1:7890", forceProxy: true, new[] { "工作", "主力" }, "tok-1"));
        var reloaded = new MergedPoolStore(tempDir);
        var p = reloaded.GetPool(pool.Id)!;
        Assert.Equal("主工作组", p.Name);
        Assert.Equal("联", p.Avatar);
        Assert.Equal("C:\\avatars\\pool.png", p.AvatarImage);
        Assert.Equal("http://127.0.0.1:7890", p.Proxy);
        Assert.True(p.ForceProxy);
        Assert.Equal(new[] { "工作", "主力" }, p.Tags);

        reloaded.UpsertThread(pool.Id, 1, "https://muse.ai/thread/11111111-1111", "对话A", nowMs: 2000, accountNameSnapshot: "测试1");
        reloaded.UpsertThread(pool.Id, 2, "https://muse.ai/thread/22222222-2222", "对话B", nowMs: 3000, accountNameSnapshot: "测试2");
        reloaded.UpsertThread(pool.Id, 3, "https://muse.ai/thread/33333333-3333", "对话C", nowMs: 4000, accountNameSnapshot: "测试3");

        var snaps = new Dictionary<long, string> { [1] = "测试1", [2] = "测试2", [3] = "测试3" };
        reloaded.UpdatePoolMembers(pool.Id, "主工作组", new long[] { 2, 3 }, nowMs: 5000, accountNameSnapshots: snaps);
        var thA = reloaded.GetPool(pool.Id)!.Threads.Single(t => t.Title == "对话A");
        Assert.Equal(MergedPoolStore.ReasonMemberRemoved, thA.UnavailableReason);
        Assert.Equal("测试1", thA.AccountNameSnapshot);

        // 成员重新加回后自动恢复可用
        reloaded.UpdatePoolMembers(pool.Id, "主工作组", new long[] { 1, 2, 3 }, nowMs: 6000, accountNameSnapshots: snaps);
        Assert.False(reloaded.GetPool(pool.Id)!.Threads.Single(t => t.Title == "对话A").IsUnavailable);

        // 删除账号 2 后对话B 标记为已删除不可用
        reloaded.RemoveDeletedAccount(2, "测试2");
        var afterDel = reloaded.GetPool(pool.Id)!;
        var thB = afterDel.Threads.Single(t => t.Title == "对话B");
        var thC = afterDel.Threads.Single(t => t.Title == "对话C");
        Assert.Equal(MergedPoolStore.ReasonAccountDeleted, thB.UnavailableReason);
        Assert.Equal("测试2", thB.AccountNameSnapshot);

        var loggedMap = new Dictionary<long, bool> { [1] = true, [3] = false };
        var memberSet = new HashSet<long>(afterDel.MemberAccountIds);
        Assert.Equal(MergedPoolStore.ReasonAccountLoggedOut,
            MergedPoolBridgeHelper.ResolveEffectiveUnavailableReason(thC, memberSet, loggedMap));

        var js = MergedPoolBridgeHelper.BuildInjectMergedHistoryScript(
            afterDel.Name, afterDel.Threads, null, chinese: true, snaps, memberSet, loggedMap);
        Assert.Equal("已删除·不可用", MergedPoolBridgeHelper.UnavailableBadgeLabel(MergedPoolStore.ReasonAccountDeleted, true));
        Assert.Equal("未登录·不可用", MergedPoolBridgeHelper.UnavailableBadgeLabel(MergedPoolStore.ReasonAccountLoggedOut, true));
        Assert.Contains(MergedPoolStore.ReasonAccountDeleted, js);
        Assert.Contains(MergedPoolStore.ReasonAccountLoggedOut, js);
        Assert.Contains(System.Text.Json.JsonSerializer.Serialize("已删除·不可用"), js);
        Assert.Contains(System.Text.Json.JsonSerializer.Serialize("未登录·不可用"), js);

        Assert.Equal(1, reloaded.RemoveUnavailableThreads(pool.Id));
        Assert.Equal(2, reloaded.GetPool(pool.Id)!.Threads.Count);

        // 验证桌面快捷方式安全导航参数 --start_pool
        var nav = LaunchCommands.ParseSafeNavigation(new[] { $"--start_pool={pool.Id}", "--fullscreen=true" });
        Assert.Equal(pool.Id, nav.StartPool);
        Assert.True(nav.HasFullscreen && nav.Fullscreen);
    }

    [Fact]
    public void WeeklyFirstQuota_SilentSwitch_AndAllExhaustedBalanceConfirm()
    {
        var store = new MergedPoolStore(tempDir);
        const long t0 = 1_700_000_000_000L;
        const long resetAt = t0 + 7L * 24 * 3600 * 1000L;
        var pool = store.CreatePool("周额优先组", new long[] { 1, 2 }, t0);
        Assert.True(pool.AutoHandoffOnQuota);

        // 账号1 周额用完 (100%) 但有 40M 余额；账号2 仍有 80% 周额 (已用 20%)
        store.UpdateMemberQuota(pool.Id, 1, 100, "EXHAUSTED", resetAt, 40_000_000L, 40_000_000L, "已使用 100%", "剩余 10 亿词元", t0 + 1000);
        store.UpdateMemberQuota(pool.Id, 2, 20, "SUFFICIENT", resetAt, 0, 0, "已使用 20%", "", t0 + 1000);

        var dec1 = store.EvaluateQuotaAction(pool.Id, 1, t0 + 2000);
        Assert.Equal(MergedPoolStore.QuotaActionSilentSwitchWeekly, dec1.Action);
        Assert.Equal(2L, dec1.RecommendedAccountId);

        var route1 = store.PickAccountForNewChat(pool.Id, false, t0 + 3000);
        Assert.Equal(2L, route1.AccountId);
        Assert.False(route1.AllWeeklyExhausted);
        Assert.False(route1.WillConsumeBalance);

        // 账号2 周额也耗尽 → 全部周额用完，仅账号1有余额 → 提醒用户将开始消耗余额
        store.UpdateMemberQuota(pool.Id, 2, 100, "EXHAUSTED", resetAt, 0, 0, "已使用 100%", "", t0 + 4000);
        var dec2 = store.EvaluateQuotaAction(pool.Id, 2, t0 + 5000);
        Assert.Equal(MergedPoolStore.QuotaActionConfirmBalance, dec2.Action);
        Assert.Equal(1L, dec2.RecommendedAccountId);

        // 用户确认消耗余额
        Assert.True(store.ApproveBalanceConsumption(pool.Id, t0 + 6000));
        var dec3 = store.EvaluateQuotaAction(pool.Id, 1, t0 + 7000);
        Assert.Equal(MergedPoolStore.QuotaActionOk, dec3.Action);

        // 账号2 也有余额且账号1 余额受限冷却 → 静默切到账号2 的余额
        store.UpdateMemberQuota(pool.Id, 2, 100, "EXHAUSTED", resetAt, 10_000_000L, 10_000_000L, "已使用 100%", "剩余 2 亿词元", t0 + 8000);
        store.ClearMemberCooldown(pool.Id, 2);
        store.TriggerQuotaHandoff(pool.Id, 1, markFromCooldown: true, reason: "out_of_credits", nowMs: t0 + 9000);
        var dec4 = store.EvaluateQuotaAction(pool.Id, 1, t0 + 10_000);
        Assert.Equal(MergedPoolStore.QuotaActionSilentSwitchBalance, dec4.Action);
        Assert.Equal(2L, dec4.RecommendedAccountId);

        // 到达周额重置时间 → 自动复原为周额优先
        store.ClearMemberCooldown(pool.Id, 1);
        var afterReset = store.GetPool(pool.Id)!;
        Assert.False(MergedPoolStore.AreAllWeeklyQuotasExhausted(afterReset, resetAt + 1000));
        Assert.False(MergedPoolStore.IsBalanceApproved(afterReset, resetAt + 1000));

        // 旧版手动切号残留的 "quota" 冷却，在实时探针返回 SUFFICIENT (<100%) 时自动自愈解除
        store.TriggerQuotaHandoff(pool.Id, 1, markFromCooldown: true, reason: "quota", nowMs: t0 + 11_000);
        Assert.Equal(MergedPoolStore.TierExhausted, MergedPoolStore.ClassifyMemberTier(store.GetPool(pool.Id), 1, t0 + 11_500));
        store.UpdateMemberQuota(pool.Id, 1, 0, "SUFFICIENT", resetAt, 40_000_000L, 40_000_000L, "已使用 0%", "剩余 10 亿词元", t0 + 12_000);
        Assert.Equal(MergedPoolStore.TierWeeklyAvailable, MergedPoolStore.ClassifyMemberTier(store.GetPool(pool.Id), 1, t0 + 12_500));

        // 校验 1.7-quota 桥接事件解析
        var evQ = MergedPoolBridgeHelper.ParsePoolEvent(
            $$"""{"__musePool":true,"type":"QUOTA_STATUS","accountId":1,"weeklyPercentUsed":95,"weeklyQuotaStatus":"LOW","weeklyResetAtMs":{{resetAt}},"topupBalance":40000000,"topupTotal":40000000,"usageLabel":"已使用 95%","topupLabel":"剩余 10 亿"}""");
        Assert.NotNull(evQ);
        Assert.Equal(95, evQ!.WeeklyPercentUsed);
        Assert.Equal(40_000_000L, evQ.TopupBalance);
        Assert.Equal("已使用 95%", evQ.UsageLabel);

        var evG = MergedPoolBridgeHelper.ParsePoolEvent(
            """{"__musePool":true,"type":"PRE_SEND_GUARD","detail":"switch_weekly","userDraft":"继续写完"}""");
        Assert.NotNull(evG);
        Assert.Equal("switch_weekly", evG!.Detail);
        Assert.Equal("继续写完", evG.UserDraft);
    }
}
