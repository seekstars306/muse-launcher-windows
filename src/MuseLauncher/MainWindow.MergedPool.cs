using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using MuseLauncher.Core;

namespace MuseLauncher;

public partial class MainWindow
{
    private MergedPoolStore? mergedPools;
    private readonly HashSet<string> expandedPoolIds = new();
    private string? editPoolId;
    private TextBox? renamePoolInput;
    private readonly Dictionary<string, TaskCompletionSource<ParsedPoolEvent>> pendingHandoffs = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, WindowsStreamedHandoffSession> activeWinMediaStreams = new();
    private readonly Dictionary<long, PendingStitchContext> pendingStitchByAccount = new();
    private readonly Dictionary<long, Func<Task>> pendingPreloadReveals = new();
    private string? activeQuotaPoolId;
    private long activeQuotaAccountId;
    private bool activeQuotaBalanceConfirmMode;
    private bool balanceDialogShowing;
    private long lastAutoHandoffTicks;
    private bool handoffBusy;
    private static readonly SolidColorBrush MuseNativeBlueBrush = CreateFrozenBrush(0x00, 0x74, 0xE8);
    private static readonly SolidColorBrush MuseDarkCanvasBrush = CreateFrozenBrush(0x18, 0x18, 0x19);

    private sealed class WindowsStreamedHandoffSession : IDisposable
    {
        private const long MaxTotalStreamBytes = 260L * 1024L * 1024L;
        private readonly object gate = new();
        public string WorkDir { get; }
        private readonly List<string> savedFiles = new();
        private string? currentPath;
        private FileStream? currentStream;
        private long totalWritten;
        private bool failed;
        private long lastActivityTicks = Environment.TickCount64;

        public long LastActivityTicks => Interlocked.Read(ref lastActivityTicks);

        public WindowsStreamedHandoffSession(string workDir)
        {
            WorkDir = workDir;
        }

        public void BeginFile(string kind, string fileName, string mimeType)
        {
            Interlocked.Exchange(ref lastActivityTicks, Environment.TickCount64);
            lock (gate)
            {
                CloseCurrentNoLock(commit: false);
                failed = false;
                try
                {
                    Directory.CreateDirectory(WorkDir);
                    var idx = savedFiles.Count + 1;
                    var ext = MergedPoolStore.GuessExtensionForMedia(mimeType, fileName, kind);
                    var baseName = MergedPoolStore.SanitizeMediaBase(fileName, string.IsNullOrWhiteSpace(kind) ? "media" : kind);
                    currentPath = Path.Combine(WorkDir, $"{idx:D2}_{baseName}{ext}");
                    currentStream = new FileStream(currentPath, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024);
                }
                catch
                {
                    failed = true;
                    CloseCurrentNoLock(commit: false);
                }
            }
        }

        public void AppendChunk(string base64Chunk)
        {
            Interlocked.Exchange(ref lastActivityTicks, Environment.TickCount64);
            if (string.IsNullOrEmpty(base64Chunk)) return;
            lock (gate)
            {
                if (failed || currentStream == null) return;
                try
                {
                    var bytes = Convert.FromBase64String(base64Chunk);
                    if (bytes.Length == 0) return;
                    if (totalWritten + bytes.Length > MaxTotalStreamBytes)
                    {
                        failed = true;
                        CloseCurrentNoLock(commit: false);
                        return;
                    }
                    currentStream.Write(bytes, 0, bytes.Length);
                    totalWritten += bytes.Length;
                }
                catch
                {
                    failed = true;
                    CloseCurrentNoLock(commit: false);
                }
            }
        }

        public void EndFile(bool ok)
        {
            Interlocked.Exchange(ref lastActivityTicks, Environment.TickCount64);
            lock (gate)
            {
                CloseCurrentNoLock(commit: ok);
            }
        }

        public List<string> SnapshotFiles()
        {
            lock (gate)
            {
                CloseCurrentNoLock(commit: false);
                return new List<string>(savedFiles);
            }
        }

        private void CloseCurrentNoLock(bool commit)
        {
            if (currentStream != null)
            {
                try { currentStream.Flush(); } catch { }
                try { currentStream.Dispose(); } catch { }
                currentStream = null;
            }
            if (currentPath != null)
            {
                try
                {
                    if (commit && !failed && File.Exists(currentPath) && new FileInfo(currentPath).Length > 0)
                        savedFiles.Add(currentPath);
                    else if (File.Exists(currentPath))
                        File.Delete(currentPath);
                }
                catch { }
                currentPath = null;
            }
        }

        public void Dispose()
        {
            lock (gate) CloseCurrentNoLock(commit: false);
        }
    }

    private sealed record PendingStitchContext(
        string PoolId,
        long FromAccountId,
        string StitchedHtml,
        string Summary,
        string PromptText,
        IReadOnlyList<string> MediaFiles,
        bool PendingDeliveryAfterNav,
        bool AutoSend,
        Func<Task>? OnReadyReveal);

    private void InitMergedPools(string dataDir)
    {
        try
        {
            mergedPools = new MergedPoolStore(Path.Combine(dataDir, "MergedPools"));
        }
        catch (Exception ex)
        {
            Log.I("MusePool", "init failed: " + ex.GetType().Name);
            mergedPools = null;
        }
    }

    private void ApplyMergedPoolLanguage()
    {
        if (BtnMergeAccounts != null) BtnMergeAccounts.Content = Strings.BtnMergeAccounts;
        if (BtnPoolMore != null) BtnPoolMore.ToolTip = Strings.PoolMenuMore;
        RefreshMergedPoolBar();
    }

    private void ApplyMergedPoolTheme()
    {
        if (BtnMergeAccounts != null)
        {
            BtnMergeAccounts.Background = palette.CardBg;
            BtnMergeAccounts.Foreground = palette.Accent;
        }
        if (MergedPoolBar != null)
        {
            MergedPoolBar.Background = isDarkTheme ? MuseDarkCanvasBrush : Brushes.White;
            MergedPoolBar.BorderBrush = palette.BorderBrush;
        }
        if (PoolBarTitle != null) PoolBarTitle.Foreground = palette.Foreground;
        if (BtnPoolActiveMember != null)
        {
            BtnPoolActiveMember.Background = palette.ButtonBg;
            BtnPoolActiveMember.Foreground = palette.SecondaryText;
        }
        if (BtnPoolMore != null) BtnPoolMore.Background = palette.ButtonBg;
        if (IconPoolMore != null) IconPoolMore.Foreground = palette.SecondaryText;
        RefreshMergedPoolBar();
    }

    // ---------- 侧栏：合并虚拟账号条目 + 长按展开子号 ----------

    private HashSet<long> RenderMergedPoolsInSidebar(string query, IReadOnlyList<Account> allAccounts, ref int shown)
    {
        var pooledIds = new HashSet<long>();
        if (mergedPools == null) return pooledIds;

        var accountMap = allAccounts.ToDictionary(a => a.Id);
        var pools = mergedPools.ListPools();
        foreach (var pool in pools)
        {
            var members = pool.MemberAccountIds
                .Where(accountMap.ContainsKey)
                .Select(id => accountMap[id])
                .ToList();
            if (members.Count == 0) continue;

            foreach (var m in members) pooledIds.Add(m.Id);

            var poolMatches = query.Length == 0
                || pool.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                || pool.Tags.Any(t => t.Contains(query, StringComparison.OrdinalIgnoreCase))
                || members.Any(m => Matches(m, query));
            if (!poolMatches) continue;

            shown++;
            RailAvatars.Children.Add(MakeRailPoolTile(pool, members));
            AccountList.Children.Add(MakeDrawerPoolCard(pool, members, forceExpanded: query.Length > 0));
        }
        return pooledIds;
    }

    private FrameworkElement MakePoolAvatarTile(double size, MergedAccountPool pool, Account fallbackMember)
    {
        var avatar = !string.IsNullOrWhiteSpace(pool.Avatar) ? pool.Avatar : fallbackMember.Avatar;
        var avatarImg = !string.IsNullOrWhiteSpace(pool.AvatarImage)
            ? pool.AvatarImage
            : (string.IsNullOrWhiteSpace(pool.Avatar) ? fallbackMember.AvatarImage : "");
        return AvatarStore.MakeAvatarTile(size, avatar, avatarImg, palette);
    }

    private async Task OpenPoolConfigAsync(string poolId)
    {
        if (closing || credentialTransferBusy || mergedPools == null) return;
        var pool = mergedPools.GetPool(poolId);
        if (pool == null) return;
        var activeMember = store.FindById(pool.ActiveAccountId)
            ?? pool.MemberAccountIds.Select(store.FindById).FirstOrDefault(a => a != null);
        try
        {
            var changedMemberProxyIds = new List<long>();
            var window = new AccountConfigWindow(
                pool,
                activeMember,
                (draftPool, proxyChanged) =>
                {
                    mergedPools.UpdatePoolConfig(
                        draftPool.Id, draftPool.Name, draftPool.Avatar, draftPool.AvatarImage,
                        draftPool.Proxy, draftPool.ForceProxy, draftPool.Tags, draftPool.ShortcutToken);
                    if (proxyChanged)
                    {
                        foreach (var mid in pool.MemberAccountIds)
                        {
                            var member = store.FindById(mid);
                            if (member == null) continue;
                            if (member.Proxy != draftPool.Proxy || member.ForceProxy != draftPool.ForceProxy)
                            {
                                var clone = member.Clone();
                                clone.Proxy = draftPool.Proxy;
                                clone.ForceProxy = draftPool.ForceProxy;
                                store.Update(clone);
                                changedMemberProxyIds.Add(mid);
                            }
                        }
                    }
                },
                avatarDirectory,
                palette) { Owner = this };
            window.ShowDialog();
            RenderAccounts();
            RefreshMergedPoolBar();
            SyncCurrentHostPoolHistory();
            if (!window.Saved || changedMemberProxyIds.Count == 0) return;
            foreach (var mid in changedMemberProxyIds)
            {
                await ApplySavedConfigurationAsync(mid);
            }
        }
        catch (Exception ex) { ReportOperationFailure(Strings.ToastConfigRebuildFailed, ex); }
    }

    private void CommitPoolRename(string poolId, TextBox input)
    {
        var name = input.Text.Trim();
        editPoolId = null;
        renamePoolInput = null;
        if (mergedPools == null || string.IsNullOrEmpty(name)) { RenderAccounts(); return; }
        mergedPools.RenamePool(poolId, LimitText(name, 24));
        RenderAccounts();
        RefreshMergedPoolBar();
        SyncCurrentHostPoolHistory();
    }

    private FrameworkElement MakeRailPoolTile(MergedAccountPool pool, List<Account> members)
    {
        var curId = store.GetCurrentId();
        var isActive = members.Any(m => m.Id == curId);
        var activeMember = members.FirstOrDefault(m => m.Id == pool.ActiveAccountId) ?? members[0];
        var healthy = mergedPools!.CountHealthyMembers(pool);

        var container = new Grid
        {
            Width = 56,
            Height = 46,
            Margin = new Thickness(0, 2, 0, 2),
            Cursor = Cursors.Hand,
            ToolTip = $"{pool.Name} ({healthy}/{members.Count})\n{Strings.PoolLongPressHint}",
        };

        if (isActive)
        {
            container.Children.Add(new Border
            {
                Width = 3.5,
                Height = 24,
                CornerRadius = new CornerRadius(2),
                Background = palette.Accent,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(1.5, 0, 0, 0),
            });
        }

        var avatarHost = new Grid { Width = 42, Height = 42, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        avatarHost.Children.Add(new Border
        {
            Width = 42,
            Height = 42,
            CornerRadius = new CornerRadius(13),
            BorderBrush = isActive ? palette.Accent : palette.BorderBrush,
            BorderThickness = new Thickness(isActive ? 2 : 1.2),
            Padding = new Thickness(1.5),
            Background = isActive ? palette.RowActiveBg : palette.CardBg,
            Child = MakePoolAvatarTile(36, pool, activeMember),
        });
        avatarHost.Children.Add(new Border
        {
            Background = palette.Accent,
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(4, 0, 4, 0),
            Height = 14,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Child = new TextBlock
            {
                Text = "×" + members.Count,
                FontSize = 8.5,
                FontWeight = FontWeights.Bold,
                Foreground = Brushes.White,
                VerticalAlignment = VerticalAlignment.Center,
            },
        });
        container.Children.Add(avatarHost);

        AttachLongPressHandler(
            container,
            onShortClick: () => _ = ActivateMergedPoolAsync(pool.Id),
            onLongPress: () =>
            {
                expandedPoolIds.Add(pool.Id);
                OpenDrawer();
                RenderAccounts();
            });
        container.ContextMenu = MakePoolContextMenu(pool);
        return container;
    }

    private FrameworkElement MakeDrawerPoolCard(MergedAccountPool pool, List<Account> members, bool forceExpanded)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var curId = store.GetCurrentId();
        var isActive = members.Any(m => m.Id == curId);
        var activeMember = members.FirstOrDefault(m => m.Id == curId)
            ?? members.FirstOrDefault(m => m.Id == pool.ActiveAccountId)
            ?? members[0];
        var healthy = mergedPools!.CountHealthyMembers(pool, now);
        var cooled = members.Count - healthy;
        var unavailCount = CountPoolUnavailableThreads(pool);
        var expanded = forceExpanded || expandedPoolIds.Contains(pool.Id);

        var outer = new StackPanel { Margin = new Thickness(0, 0, 0, 6) };

        var header = new Border
        {
            Background = isActive ? palette.RowActiveBg : palette.RowBg,
            BorderBrush = isActive ? palette.Accent : palette.BorderBrush,
            BorderThickness = new Thickness(isActive ? 1.5 : 1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(10, 9, 8, 9),
            Cursor = Cursors.Hand,
            ToolTip = Strings.PoolLongPressHint,
        };
        header.ContextMenu = MakePoolContextMenu(pool);

        var dock = new DockPanel { LastChildFill = true };

        if (editPoolId == pool.Id)
        {
            dock.Children.Add(MakeIconBtn("\uE711", Strings.BtnCancel, () => { editPoolId = null; renamePoolInput = null; RenderAccounts(); }));
            dock.Children.Add(MakeIconBtn("\uE73E", Strings.CdRename, () =>
            {
                if (renamePoolInput != null) CommitPoolRename(pool.Id, renamePoolInput);
            }));
            var avatarEdit = MakePoolAvatarTile(40, pool, activeMember);
            DockPanel.SetDock(avatarEdit, Dock.Left);
            dock.Children.Add(avatarEdit);
            var input = new TextBox
            {
                Text = pool.Name,
                Foreground = palette.Foreground,
                CaretBrush = palette.Foreground,
                FontSize = 13.5,
                Background = palette.InputBg,
                BorderBrush = palette.Accent,
                Padding = new Thickness(8, 6, 8, 6),
                Margin = new Thickness(8, 0, 0, 0),
                VerticalContentAlignment = VerticalAlignment.Center,
            };
            renamePoolInput = input;
            dock.Children.Add(input);
            input.KeyDown += (_, e) =>
            {
                if (e.Key == Key.Enter) { e.Handled = true; CommitPoolRename(pool.Id, input); }
                else if (e.Key == Key.Escape) { e.Handled = true; editPoolId = null; renamePoolInput = null; RenderAccounts(); }
            };
            input.Loaded += (_, _) => { input.Focus(); input.SelectAll(); };
            header.Child = dock;
            outer.Children.Add(header);
            return outer;
        }

        // 右侧操作区与普通账号对齐：展开箭头 + 重命名 + 配置（头像/名称/代理/标签/快捷方式）
        var btnChevron = new Button
        {
            Content = expanded ? "▾" : "▸",
            Template = (ControlTemplate)FindResource("PillTemplate"),
            Background = palette.ButtonBg,
            Foreground = palette.SecondaryText,
            FontSize = 11,
            Width = 24,
            Height = 26,
            Padding = new Thickness(0),
            Margin = new Thickness(4, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Cursor = Cursors.Hand,
            ToolTip = Strings.PoolLongPressHint,
        };
        btnChevron.Click += (_, _) => TogglePoolExpanded(pool.Id);
        Button? btnMore = null;
        btnMore = MakeIconBtn("\uE712", Strings.CdMoreActions, () => OpenContextMenuAt(btnMore!, MakePoolContextMenu(pool)));
        btnMore.Margin = new Thickness(4, 0, 0, 0);
        dock.Children.Add(btnMore);
        DockPanel.SetDock(btnChevron, Dock.Right);
        dock.Children.Add(btnChevron);

        // 左侧合并头像 + ×N 角标
        var avatarWrap = new Grid { Width = 40, Height = 40, VerticalAlignment = VerticalAlignment.Center };
        avatarWrap.Children.Add(MakePoolAvatarTile(40, pool, activeMember));
        avatarWrap.Children.Add(new Border
        {
            Background = palette.Accent,
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(4, 0, 4, 0),
            Height = 15,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Child = new TextBlock
            {
                Text = "×" + members.Count,
                FontSize = 8.5,
                FontWeight = FontWeights.Bold,
                Foreground = Brushes.White,
                VerticalAlignment = VerticalAlignment.Center,
            },
        });
        DockPanel.SetDock(avatarWrap, Dock.Left);
        dock.Children.Add(avatarWrap);

        var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(9, 0, 4, 0) };
        info.Children.Add(new TextBlock
        {
            Text = pool.Name,
            Foreground = palette.Foreground,
            FontSize = 13.5,
            FontWeight = FontWeights.Bold,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        string subText;
        pool.MemberStats.TryGetValue(activeMember.Id.ToString(), out var activeSt);
        if (unavailCount > 0)
        {
            subText = activeMember.Name + Strings.F(nameof(Strings.PoolSubUnavailFmt), unavailCount);
        }
        else if (MergedPoolStore.AreAllWeeklyQuotasExhausted(pool, now) && MergedPoolStore.IsBalanceApproved(pool, now))
        {
            subText = Strings.F(nameof(Strings.PoolSubBalanceFmt), activeMember.Name);
        }
        else if (activeSt != null && activeSt.WeeklyPercentUsed >= 0)
        {
            subText = MergedPoolStore.IsWeeklyExhausted(activeSt, now)
                ? Strings.F(nameof(Strings.PoolBarEmptyShortFmt), activeMember.Name)
                : Strings.F(nameof(Strings.PoolSubWeeklyFmt), activeMember.Name,
                    Math.Max(0, 100 - MergedPoolStore.EffectiveWeeklyPercent(activeSt, now)));
        }
        else if (cooled > 0)
        {
            subText = Strings.F(nameof(Strings.PoolSubCoolShortFmt), activeMember.Name, cooled);
        }
        else
        {
            subText = Strings.F(nameof(Strings.PoolSubReadyShortFmt), activeMember.Name, healthy);
        }
        info.Children.Add(new TextBlock
        {
            Text = subText,
            Foreground = unavailCount > 0 ? CreateFrozenBrush(0xF8, 0x71, 0x71) : palette.MutedText,
            FontSize = 11.5,
            Margin = new Thickness(0, 3, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        dock.Children.Add(info);
        header.Child = dock;

        AttachLongPressHandler(
            header,
            onShortClick: () => _ = ActivateMergedPoolAsync(pool.Id),
            onLongPress: () => TogglePoolExpanded(pool.Id));

        outer.Children.Add(header);

        // 长按展开：正下方缩进列出全部被合并的真实子账号
        if (expanded)
        {
            var membersWrap = new Border
            {
                Margin = new Thickness(12, 4, 0, 0),
                Padding = new Thickness(8, 5, 4, 5),
                BorderBrush = palette.Accent,
                BorderThickness = new Thickness(2, 0, 0, 0),
                Background = palette.InputBg,
                CornerRadius = new CornerRadius(0, 8, 8, 0),
            };
            var memberStack = new StackPanel();
            foreach (var m in members)
            {
                memberStack.Children.Add(MakeExpandedMemberRow(pool, m, curId, now));
            }

            // 底部管理栏：编辑成员 + 解散合并
            var foot = new Grid { Margin = new Thickness(0, 5, 0, 0) };
            foot.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            foot.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(5) });
            foot.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var btnEdit = new Button
            {
                Content = Strings.PoolBtnEditMembers,
                Template = (ControlTemplate)FindResource("PillTemplate"),
                Background = palette.ButtonBg,
                Foreground = palette.SecondaryText,
                FontSize = 10.5,
                Padding = new Thickness(6, 4, 6, 4),
                Cursor = Cursors.Hand,
            };
            btnEdit.Click += (_, _) => OpenEditMergedPoolDialog(pool);
            Grid.SetColumn(btnEdit, 0);
            foot.Children.Add(btnEdit);

            var btnDissolve = new Button
            {
                Content = Strings.PoolBtnDissolve,
                Template = (ControlTemplate)FindResource("PillTemplate"),
                Background = palette.ErrorBadgeBg,
                Foreground = palette.ErrorBadgeFg,
                FontSize = 10.5,
                Padding = new Thickness(6, 4, 6, 4),
                Cursor = Cursors.Hand,
            };
            btnDissolve.Click += (_, _) => ConfirmDissolvePool(pool);
            Grid.SetColumn(btnDissolve, 2);
            foot.Children.Add(btnDissolve);

            memberStack.Children.Add(foot);
            membersWrap.Child = memberStack;
            outer.Children.Add(membersWrap);
        }

        return outer;
    }

    private FrameworkElement MakeExpandedMemberRow(MergedAccountPool pool, Account member, long curId, long now)
    {
        var isCur = member.Id == curId;
        var cooled = MergedPoolStore.IsInCooldown(pool, member.Id, now);
        var uses = pool.MemberStats.TryGetValue(member.Id.ToString(), out var st) ? st.DispatchCount : 0;

        var row = new Border
        {
            Background = isCur ? palette.RowActiveBg : Brushes.Transparent,
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(6, 5, 4, 5),
            Margin = new Thickness(0, 0, 0, 3),
            Cursor = Cursors.Hand,
        };
        var dock = new DockPanel { LastChildFill = true };

        var btnCfg = MakeIconBtn("\uE713", Strings.CdConfig, () => _ = OpenConfigAsync(member.Id));
        btnCfg.Width = 24;
        btnCfg.Height = 24;
        DockPanel.SetDock(btnCfg, Dock.Right);
        dock.Children.Add(btnCfg);

        if (cooled)
        {
            var btnUncool = new Button
            {
                Content = Strings.PoolBtnClearCool,
                Template = (ControlTemplate)FindResource("PillTemplate"),
                Background = ReviewPillBrush,
                Foreground = Brushes.White,
                FontSize = 9.5,
                Padding = new Thickness(6, 2, 6, 2),
                Margin = new Thickness(4, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Cursor = Cursors.Hand,
            };
            btnUncool.Click += (_, _) =>
            {
                mergedPools!.ClearMemberCooldown(pool.Id, member.Id);
                RenderAccounts();
                RefreshMergedPoolBar();
                var fp = mergedPools.GetPool(pool.Id);
                if (fp != null && sessions.Current is { IsDisposed: false } curHost)
                    SyncHostQuotaGuard(curHost, fp);
                Toast(Strings.F(nameof(Strings.ToastPoolCoolClearedFmt), member.Name));
            };
            DockPanel.SetDock(btnUncool, Dock.Right);
            dock.Children.Add(btnUncool);
        }

        var tile = AvatarStore.MakeAvatarTile(26, member.Avatar, member.AvatarImage, palette);
        DockPanel.SetDock(tile, Dock.Left);
        dock.Children.Add(tile);

        var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(7, 0, 4, 0) };
        info.Children.Add(new TextBlock
        {
            Text = member.Name,
            Foreground = palette.Foreground,
            FontSize = 12,
            FontWeight = isCur ? FontWeights.Bold : FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        var tier = MergedPoolStore.ClassifyMemberTier(pool, member.Id, now);
        var dot = tier == MergedPoolStore.TierExhausted
            ? "🔴 " + Strings.PoolMemberCool
            : (tier == MergedPoolStore.TierBalanceOnly
                ? "🟡 " + (isCur ? Strings.PoolMemberActive : Strings.PoolMemberIdle)
                : (isCur ? "🔵 " + Strings.PoolMemberActive : "🟢 " + Strings.PoolMemberIdle));
        string metaText;
        if (st != null && st.WeeklyPercentUsed >= 0)
        {
            var weeklyPart = MergedPoolStore.IsWeeklyExhausted(st, now)
                ? Strings.PoolMemberWeeklyDone
                : Strings.F(nameof(Strings.PoolMemberWeeklyRemFmt), Math.Max(0, 100 - MergedPoolStore.EffectiveWeeklyPercent(st, now)));
            metaText = st.TopupBalance > 0
                ? $"{dot} · {weeklyPart} · {Strings.PoolMemberHasBalance}"
                : $"{dot} · {weeklyPart}";
        }
        else
        {
            metaText = $"{dot} · {Strings.F(nameof(Strings.PoolMemberUsesFmt), uses)}";
        }
        info.Children.Add(new TextBlock
        {
            Text = metaText,
            Foreground = tier == MergedPoolStore.TierExhausted ? CreateFrozenBrush(0xF8, 0x71, 0x71)
                : (tier == MergedPoolStore.TierBalanceOnly ? ReviewAmberBrush : palette.MutedText),
            FontSize = 10,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        dock.Children.Add(info);
        row.Child = dock;

        row.MouseLeftButtonUp += async (_, e) =>
        {
            if (IsButtonSource(e.OriginalSource as DependencyObject)) return;
            e.Handled = true;
            mergedPools!.SetActivePoolId(pool.Id);
            mergedPools.SetPoolActiveMember(pool.Id, member.Id);
            await SwitchTo(member.Id, animate: false);
        };
        return row;
    }

    private ContextMenu MakePoolContextMenu(MergedAccountPool pool)
    {
        var menu = new ContextMenu();
        var cfg = new MenuItem { Header = Strings.PoolMenuConfig };
        cfg.Click += (_, _) => _ = OpenPoolConfigAsync(pool.Id);
        menu.Items.Add(cfg);

        var rename = new MenuItem { Header = Strings.CdRename };
        rename.Click += (_, _) =>
        {
            OpenDrawer();
            editPoolId = pool.Id;
            editId = -1;
            confirmDelId = -1;
            RenderAccounts();
        };
        menu.Items.Add(rename);

        var edit = new MenuItem { Header = Strings.PoolBtnEditMembers };
        edit.Click += (_, _) => OpenEditMergedPoolDialog(pool);
        menu.Items.Add(edit);

        var history = new MenuItem { Header = Strings.PoolMenuHistory };
        history.Click += (_, _) => OpenPoolHistoryWindow(pool);
        menu.Items.Add(history);

        menu.Items.Add(new Separator());

        var dissolve = new MenuItem { Header = Strings.PoolBtnDissolve };
        dissolve.Click += (_, _) => ConfirmDissolvePool(pool);
        menu.Items.Add(dissolve);
        return menu;
    }

    private void OnPoolMoreClick(object sender, RoutedEventArgs e)
    {
        var pool = GetCurrentMergedPool();
        if (pool == null || sender is not FrameworkElement anchor) return;
        var menu = new ContextMenu();

        var newChat = new MenuItem { Header = Strings.PoolMenuNewChat };
        newChat.Click += (_, _) => _ = StartMergedPoolNewChatAsync(pool.Id);
        menu.Items.Add(newChat);

        var manualHandoff = new MenuItem { Header = Strings.PoolMenuManualHandoff };
        manualHandoff.Click += (_, _) => _ = PerformMergedPoolHandoffAsync(pool.Id, markFromCooldown: false, reason: "manual", autoSend: false);
        menu.Items.Add(manualHandoff);

        var history = new MenuItem { Header = Strings.PoolMenuHistory };
        history.Click += (_, _) => OpenPoolHistoryWindow(pool);
        menu.Items.Add(history);

        menu.Items.Add(new Separator());

        var autoItem = new MenuItem
        {
            Header = Strings.F(nameof(Strings.PoolMenuAutoFmt), pool.AutoHandoffOnQuota ? Strings.GsStateOn : Strings.GsStateOff),
        };
        autoItem.Click += (_, _) =>
        {
            if (mergedPools == null) return;
            mergedPools.SetAutoHandoffOnQuota(pool.Id, !pool.AutoHandoffOnQuota);
            RefreshMergedPoolBar();
            var fresh = mergedPools.GetPool(pool.Id);
            if (fresh != null && sessions.Current is { IsDisposed: false } curHost)
                SyncHostQuotaGuard(curHost, fresh);
        };
        menu.Items.Add(autoItem);

        var stickyItem = new MenuItem
        {
            Header = Strings.F(nameof(Strings.PoolMenuStickyFmt), pool.HeavyMediaSticky ? Strings.GsStateOn : Strings.GsStateOff),
        };
        stickyItem.Click += (_, _) =>
        {
            if (mergedPools == null) return;
            mergedPools.SetHeavyMediaSticky(pool.Id, !pool.HeavyMediaSticky);
            RefreshMergedPoolBar();
        };
        menu.Items.Add(stickyItem);

        menu.Items.Add(new Separator());

        var cfg = new MenuItem { Header = Strings.PoolMenuConfig };
        cfg.Click += (_, _) => _ = OpenPoolConfigAsync(pool.Id);
        menu.Items.Add(cfg);

        var edit = new MenuItem { Header = Strings.PoolBtnEditMembers };
        edit.Click += (_, _) => OpenEditMergedPoolDialog(pool);
        menu.Items.Add(edit);

        OpenContextMenuAt(anchor, menu);
    }

    private void TogglePoolExpanded(string poolId)
    {
        if (!expandedPoolIds.Add(poolId)) expandedPoolIds.Remove(poolId);
        RenderAccounts();
    }

    private void AttachLongPressHandler(UIElement target, Action onShortClick, Action onLongPress)
    {
        DispatcherTimer? holdTimer = null;
        var longPressed = false;
        Point downPos = default;

        target.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (IsButtonSource(e.OriginalSource as DependencyObject)) return;
            longPressed = false;
            downPos = e.GetPosition(target);
            holdTimer?.Stop();
            holdTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(420) };
            holdTimer.Tick += (_, _) =>
            {
                holdTimer.Stop();
                longPressed = true;
                onLongPress();
            };
            holdTimer.Start();
        };
        target.PreviewMouseMove += (_, e) =>
        {
            if (holdTimer == null || !holdTimer.IsEnabled) return;
            var p = e.GetPosition(target);
            if (Math.Abs(p.X - downPos.X) > 8 || Math.Abs(p.Y - downPos.Y) > 8) holdTimer.Stop();
        };
        target.MouseLeave += (_, _) => holdTimer?.Stop();
        target.PreviewMouseLeftButtonUp += (_, e) =>
        {
            holdTimer?.Stop();
            if (IsButtonSource(e.OriginalSource as DependencyObject)) return;
            if (longPressed)
            {
                longPressed = false;
                e.Handled = true;
                return;
            }
            e.Handled = true;
            onShortClick();
        };
    }

    // ---------- 合并账号顶部超薄栏 & 导航同步 ----------

    private MergedAccountPool? GetCurrentMergedPool()
    {
        if (mergedPools == null) return null;
        var curId = store.GetCurrentId();
        return curId > 0 ? mergedPools.FindPoolForAccount(curId) : null;
    }

    private void RefreshMergedPoolBar()
    {
        if (MergedPoolBar == null) return;
        var pool = GetCurrentMergedPool();
        if (pool == null)
        {
            MergedPoolBar.Visibility = Visibility.Collapsed;
            MergedQuotaBanner.Visibility = Visibility.Collapsed;
            return;
        }
        var curId = store.GetCurrentId();
        var acct = store.FindById(curId);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var healthy = mergedPools!.CountHealthyMembers(pool, now);
        MergedPoolBar.Visibility = Visibility.Visible;
        PoolBarTitle.Text = pool.Name;
        var acctName = acct?.Name ?? ("Muse " + curId);
        pool.MemberStats.TryGetValue(curId.ToString(), out var curSt);
        if (MergedPoolStore.AreAllWeeklyQuotasExhausted(pool, now) && MergedPoolStore.IsBalanceApproved(pool, now))
        {
            BtnPoolActiveMember.Content = Strings.F(nameof(Strings.PoolBarBalanceShortFmt), acctName);
        }
        else if (curSt != null && curSt.WeeklyPercentUsed >= 0)
        {
            BtnPoolActiveMember.Content = MergedPoolStore.IsWeeklyExhausted(curSt, now)
                ? Strings.F(nameof(Strings.PoolBarEmptyShortFmt), acctName)
                : Strings.F(nameof(Strings.PoolBarWeeklyShortFmt), acctName, Math.Max(0, 100 - MergedPoolStore.EffectiveWeeklyPercent(curSt, now)));
        }
        else
        {
            BtnPoolActiveMember.Content = Strings.F(
                nameof(Strings.PoolBarActiveFmt),
                acctName,
                healthy,
                pool.MemberAccountIds.Count);
        }

        if (activeQuotaPoolId != pool.Id || activeQuotaAccountId != curId)
            MergedQuotaBanner.Visibility = Visibility.Collapsed;
    }

    private Dictionary<long, string> BuildPoolAccountNameMap(MergedAccountPool pool)
    {
        var map = new Dictionary<long, string>();
        foreach (var id in pool.MemberAccountIds)
            map[id] = store.FindById(id)?.Name ?? ("Muse " + id);
        foreach (var t in pool.Threads)
        {
            if (map.ContainsKey(t.AccountId)) continue;
            var a = store.FindById(t.AccountId);
            map[t.AccountId] = a != null ? a.Name
                : (!string.IsNullOrWhiteSpace(t.AccountNameSnapshot) ? t.AccountNameSnapshot : ("Muse " + t.AccountId));
        }
        return map;
    }

    private Dictionary<long, bool> BuildPoolMemberLoggedMap(MergedAccountPool pool)
    {
        var map = new Dictionary<long, bool>();
        foreach (var id in pool.MemberAccountIds)
        {
            var a = store.FindById(id);
            if (a != null) map[id] = a.Logged;
        }
        return map;
    }

    private int CountPoolUnavailableThreads(MergedAccountPool pool)
    {
        if (pool.Threads.Count == 0) return 0;
        var memberSet = new HashSet<long>(pool.MemberAccountIds);
        var loggedMap = BuildPoolMemberLoggedMap(pool);
        return pool.Threads.Count(t =>
            !t.ChatUrl.EndsWith("/thread/new", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrEmpty(MergedPoolBridgeHelper.ResolveEffectiveUnavailableReason(t, memberSet, loggedMap)));
    }

    private void InjectPoolHistoryIntoHost(AccountWebHost host, MergedAccountPool pool)
    {
        if (host.IsDisposed) return;
        var memberSet = new HashSet<long>(pool.MemberAccountIds);
        _ = host.InjectMergedHistoryAsync(
            pool.Name, pool.Threads, host.CurrentUrl, Strings.IsChinese,
            BuildPoolAccountNameMap(pool), memberSet, BuildPoolMemberLoggedMap(pool));
    }

    private void SyncCurrentHostPoolHistory()
    {
        if (mergedPools == null || sessions.Current is not { IsDisposed: false } curHost) return;
        var pool = mergedPools.FindPoolForAccount(curHost.AccountId);
        if (pool != null) InjectPoolHistoryIntoHost(curHost, pool);
    }

    private string ResolveAccountName(long accountId) => store.FindById(accountId)?.Name ?? "";

    private static bool HasHealthyBackupMember(MergedAccountPool pool, long excludeAccountId, long nowMs)
        => pool.MemberAccountIds.Any(id => id != excludeAccountId && !MergedPoolStore.IsInCooldown(pool, id, nowMs));

    private void SyncHostQuotaGuard(AccountWebHost host, MergedAccountPool pool)
    {
        if (host.IsDisposed || mergedPools == null) return;
        var dec = mergedPools.EvaluateQuotaAction(pool.Id, host.AccountId);
        var mode = dec.Action switch
        {
            MergedPoolStore.QuotaActionSilentSwitchWeekly => pool.AutoHandoffOnQuota ? "switch_weekly" : "allow",
            MergedPoolStore.QuotaActionConfirmBalance => "confirm_balance",
            MergedPoolStore.QuotaActionSilentSwitchBalance => pool.AutoHandoffOnQuota ? "switch_balance" : "allow",
            MergedPoolStore.QuotaActionAllExhausted => "exhausted",
            _ => "allow",
        };
        _ = host.SetQuotaGuardAsync(mode);
    }

    private void ProbeOtherWarmHostsQuota(MergedAccountPool pool, long excludeAccountId)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var snap = sessions.Snapshot();
        foreach (var mid in pool.MemberAccountIds)
        {
            if (mid == excludeAccountId) continue;
            if (!snap.TryGetValue(mid, out var otherHost) || otherHost.IsDisposed || !otherHost.Loaded) continue;
            if (pool.MemberStats.TryGetValue(mid.ToString(), out var st)
                && st.QuotaCheckedAtMs > 0 && (now - st.QuotaCheckedAtMs) < 60_000L)
                continue;
            _ = otherHost.ProbeQuotaAsync(force: true);
        }
    }

    private async Task SwitchMergedPoolToMemberSilentlyAsync(string poolId, long targetAccountId, bool openNewThread)
    {
        if (mergedPools == null || targetAccountId <= 0 || store.GetCurrentId() == targetAccountId) return;
        mergedPools.SetActivePoolId(poolId);
        mergedPools.SetPoolActiveMember(poolId, targetAccountId);
        if (openNewThread && sessions.Snapshot().TryGetValue(targetAccountId, out var warmHost) && !warmHost.IsDisposed)
        {
            var revealed = 0;
            Func<Task> revealAsync = async () =>
            {
                if (Interlocked.Exchange(ref revealed, 1) != 0 || closing) return;
                pendingPreloadReveals.Remove(targetAccountId);
                await SwitchTo(targetAccountId, animate: false);
                RenderAccounts();
                RefreshMergedPoolBar();
            };
            pendingPreloadReveals[targetAccountId] = revealAsync;
            warmHost.ResumeIfSuspended();
            warmHost.Navigate(MergedPoolBridgeHelper.NewThreadUrl);
            _ = Task.Run(async () =>
            {
                await Task.Delay(3800);
                await Dispatcher.InvokeAsync(async () => await revealAsync()).Task.Unwrap();
            });
            return;
        }
        await SwitchTo(targetAccountId, animate: false);
        if (openNewThread && sessions.Current is { IsDisposed: false } cur && cur.AccountId == targetAccountId)
            cur.Navigate(MergedPoolBridgeHelper.NewThreadUrl);
        RenderAccounts();
        RefreshMergedPoolBar();
    }

    private void SyncHostPoolBridge(AccountWebHost host)
    {
        if (mergedPools == null || host.IsDisposed) return;
        var pool = mergedPools.FindPoolForAccount(host.AccountId);
        if (pool == null)
        {
            _ = host.ApplyPoolBridgeAsync(null, null);
            return;
        }
        _ = host.ApplyPoolBridgeAsync(pool.Id, pool.Name);
        SyncHostQuotaGuard(host, pool);
        if (pool.Threads.Count > 0)
            InjectPoolHistoryIntoHost(host, pool);
    }

    private void OnHostPoolUrlChanged(AccountWebHost host, string url)
    {
        if (mergedPools == null || !MuseUrlHelper.IsMusePage(url)) return;
        var pool = mergedPools.FindPoolForAccount(host.AccountId);
        if (pool == null) return;
        mergedPools.UpsertThread(pool.Id, host.AccountId, url, null, accountNameSnapshot: ResolveAccountName(host.AccountId));
    }

    private void OnHostPoolNavigationCompleted(AccountWebHost host, bool success)
    {
        if (!success || mergedPools == null || host.IsDisposed) return;
        var pool = mergedPools.FindPoolForAccount(host.AccountId);
        if (pool == null) return;

        SyncHostPoolBridge(host);
        if (MuseUrlHelper.IsMusePage(host.CurrentUrl))
            mergedPools.UpsertThread(pool.Id, host.AccountId, host.CurrentUrl, null, accountNameSnapshot: ResolveAccountName(host.AccountId));

        if (!string.IsNullOrEmpty(host.CurrentUrl)
            && host.CurrentUrl.Contains("/thread/", StringComparison.OrdinalIgnoreCase))
        {
            if (pendingStitchByAccount.TryGetValue(host.AccountId, out var pending))
            {
                _ = DeliverPendingHandoffToHostAsync(host, pending);
            }
            else if (pendingPreloadReveals.Remove(host.AccountId, out var revealAsync))
            {
                _ = Task.Run(async () =>
                {
                    await Task.Delay(160);
                    await Dispatcher.InvokeAsync(async () =>
                    {
                        if (!closing) await revealAsync();
                    }).Task.Unwrap();
                });
            }
        }
    }

    private async Task ActivateMergedPoolAsync(string poolId)
    {
        if (mergedPools == null) return;
        var pool = mergedPools.GetPool(poolId);
        if (pool == null || pool.MemberAccountIds.Count == 0) return;

        mergedPools.SetActivePoolId(pool.Id);
        var targetId = pool.MemberAccountIds.Contains(pool.ActiveAccountId)
            ? pool.ActiveAccountId
            : pool.MemberAccountIds[0];
        if (store.GetCurrentId() != targetId)
            await SwitchTo(targetId, animate: false);
        else
            RefreshMergedPoolBar();
    }

    // ---------- 网页桥接事件处理（新对话拦截 / 跨号历史融合 / 额度告警 / 快照回传） ----------

    private void OnHostPoolEvent(AccountWebHost host, string rawJson)
    {
        if (closing || mergedPools == null) return;
        var ev = MergedPoolBridgeHelper.ParsePoolEvent(rawJson);
        if (ev == null) return;

        // 512KB 分片流式事件按序直写磁盘，避免大视频整包进内存或阻塞事件队列
        if (!string.IsNullOrEmpty(ev.Token)
            && (ev.Type == "MEDIA_BEGIN" || ev.Type == "MEDIA_CHUNK" || ev.Type == "MEDIA_END"))
        {
            if (activeWinMediaStreams.TryGetValue(ev.Token, out var streamSession))
            {
                if (ev.Type == "MEDIA_BEGIN") streamSession.BeginFile(ev.Kind, ev.FileName, ev.MimeType);
                else if (ev.Type == "MEDIA_CHUNK") streamSession.AppendChunk(ev.ChunkData);
                else if (ev.Type == "MEDIA_END") streamSession.EndFile(ev.ChunkOk);
            }
            return;
        }

        Dispatcher.BeginInvoke(new Action(async () =>
        {
            if (closing || mergedPools == null) return;
            if (ev.Type == "HANDOFF_SNAPSHOT" && !string.IsNullOrEmpty(ev.Token))
            {
                if (pendingHandoffs.Remove(ev.Token, out var tcs))
                    tcs.TrySetResult(ev);
                return;
            }

            var pool = mergedPools.FindPoolForAccount(host.AccountId);
            if (pool == null) return;

            if (ev.Type == "NEW_CHAT_REQUEST")
            {
                await StartMergedPoolNewChatAsync(pool.Id);
            }
            else if (ev.Type == "THREAD_TITLE" && !string.IsNullOrEmpty(ev.Url) && !string.IsNullOrEmpty(ev.Title))
            {
                mergedPools.UpsertThread(pool.Id, host.AccountId, ev.Url, ev.Title, accountNameSnapshot: ResolveAccountName(host.AccountId));
                if (sessions.Current is { IsDisposed: false } curHost)
                {
                    var fresh = mergedPools.GetPool(pool.Id);
                    if (fresh != null) InjectPoolHistoryIntoHost(curHost, fresh);
                }
            }
            else if (ev.Type == "HISTORY_SYNC")
            {
                var changed = mergedPools.SyncScrapedThreads(pool.Id, host.AccountId, ev.HistoryItems, accountNameSnapshot: ResolveAccountName(host.AccountId));
                if (changed > 0 && sessions.Current is { IsDisposed: false } curHost)
                {
                    var fresh = mergedPools.GetPool(pool.Id);
                    if (fresh != null) InjectPoolHistoryIntoHost(curHost, fresh);
                }
            }
            else if (ev.Type == "OPEN_THREAD" && ev.AccountId > 0 && !string.IsNullOrEmpty(ev.Url))
            {
                await OpenMergedThreadAsync(pool.Id, ev.AccountId, ev.Url);
            }
            else if (ev.Type == "OPEN_UNAVAILABLE_THREAD")
            {
                await ShowUnavailablePoolThreadDialogAsync(pool, ev.ThreadId, ev.AccountId, ev.Url, ev.Title, ev.Detail, ev.Acct);
            }
            else if (ev.Type == "THREAD_UNAVAILABLE" && !string.IsNullOrEmpty(ev.Url))
            {
                if (mergedPools.MarkThreadUnavailable(pool.Id, host.AccountId, ev.Url,
                    MergedPoolStore.ReasonThreadMissing, ResolveAccountName(host.AccountId)))
                {
                    RenderAccounts();
                    SyncCurrentHostPoolHistory();
                }
            }
            else if (ev.Type == "QUOTA_STATUS")
            {
                var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                mergedPools.UpdateMemberQuota(
                    pool.Id, host.AccountId,
                    ev.WeeklyPercentUsed, ev.WeeklyQuotaStatus, ev.WeeklyResetAtMs,
                    ev.TopupBalance, ev.TopupTotal, ev.UsageLabel, ev.TopupLabel, nowMs);
                var fresh = mergedPools.GetPool(pool.Id);
                if (fresh == null) return;
                RenderAccounts();
                RefreshMergedPoolBar();
                SyncHostQuotaGuard(host, fresh);
                if (store.GetCurrentId() == host.AccountId)
                {
                    if (ev.WeeklyPercentUsed >= 85)
                        ProbeOtherWarmHostsQuota(fresh, host.AccountId);
                    var dec = mergedPools.EvaluateQuotaAction(fresh.Id, host.AccountId, nowMs);
                    if (dec.Action == MergedPoolStore.QuotaActionSilentSwitchWeekly
                        && fresh.AutoHandoffOnQuota && !handoffBusy
                        && dec.RecommendedAccountId > 0 && dec.RecommendedAccountId != host.AccountId)
                    {
                        var curUrl = host.CurrentUrl ?? "";
                        var onBlankNew = string.IsNullOrEmpty(curUrl)
                            || curUrl.EndsWith("/thread/new", StringComparison.OrdinalIgnoreCase)
                            || System.Text.RegularExpressions.Regex.IsMatch(curUrl, @"^https?://[^/]+/?$");
                        if (onBlankNew && (Environment.TickCount64 - lastAutoHandoffTicks) >= 8_000L)
                        {
                            lastAutoHandoffTicks = Environment.TickCount64;
                            await SwitchMergedPoolToMemberSilentlyAsync(fresh.Id, dec.RecommendedAccountId,
                                curUrl.EndsWith("/thread/new", StringComparison.OrdinalIgnoreCase));
                        }
                    }
                    else if (dec.Action == MergedPoolStore.QuotaActionConfirmBalance)
                    {
                        ShowPoolBalanceWarningBanner(fresh, host.AccountId);
                    }
                    else if (dec.Action == MergedPoolStore.QuotaActionOk && activeQuotaBalanceConfirmMode)
                    {
                        activeQuotaPoolId = null;
                        activeQuotaBalanceConfirmMode = false;
                        MergedQuotaBanner.Visibility = Visibility.Collapsed;
                    }
                }
            }
            else if (ev.Type is "PRE_SEND_GUARD" or "QUOTA_DETECTED")
            {
                await HandlePoolQuotaOrPreSendAsync(pool, host, ev);
            }
        }));
    }

    private async Task HandlePoolQuotaOrPreSendAsync(MergedAccountPool pool, AccountWebHost host, ParsedPoolEvent ev)
    {
        if (mergedPools == null) return;
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var isPreSend = ev.Type == "PRE_SEND_GUARD";
        if (!isPreSend)
        {
            pool.MemberStats.TryGetValue(host.AccountId.ToString(), out var curSt);
            if (MergedPoolStore.ClassifyMemberTier(pool, host.AccountId, nowMs) <= MergedPoolStore.TierWeeklyUnknown)
            {
                mergedPools.UpdateMemberQuota(
                    pool.Id, host.AccountId, 100, "EXHAUSTED",
                    curSt?.WeeklyResetAtMs ?? 0, curSt?.TopupBalance ?? 0, curSt?.TopupTotal ?? -1,
                    curSt?.UsageLabel ?? "", curSt?.TopupLabel ?? "", nowMs);
            }
        }
        var fresh = mergedPools.GetPool(pool.Id);
        if (fresh == null) return;
        if (store.GetCurrentId() == host.AccountId)
            SyncHostQuotaGuard(host, fresh);
        ProbeOtherWarmHostsQuota(fresh, host.AccountId);

        var dec = mergedPools.EvaluateQuotaAction(fresh.Id, host.AccountId, nowMs);
        var nowTick = Environment.TickCount64;

        if (dec.Action is MergedPoolStore.QuotaActionSilentSwitchWeekly or MergedPoolStore.QuotaActionSilentSwitchBalance
            && fresh.AutoHandoffOnQuota && !handoffBusy
            && store.GetCurrentId() == host.AccountId
            && (nowTick - lastAutoHandoffTicks) >= 12_000L
            && dec.RecommendedAccountId > 0 && dec.RecommendedAccountId != host.AccountId)
        {
            lastAutoHandoffTicks = nowTick;
            var reason = dec.Action == MergedPoolStore.QuotaActionSilentSwitchWeekly ? "auto_weekly" : "auto_balance";
            await PerformMergedPoolHandoffAsync(fresh.Id, markFromCooldown: true, reason: reason, autoSend: true, overrideDraft: ev.UserDraft);
            return;
        }

        if (dec.Action == MergedPoolStore.QuotaActionConfirmBalance && store.GetCurrentId() == host.AccountId)
        {
            await ShowBalanceConsumptionConfirmDialogAsync(fresh, host.AccountId, dec, ev.UserDraft, resumeSendOnConfirm: isPreSend);
            return;
        }

        if (dec.Action == MergedPoolStore.QuotaActionAllExhausted)
        {
            ShowPoolQuotaBanner(fresh, host.AccountId, Strings.PoolAllExhaustedBanner);
            return;
        }

        if (!isPreSend && fresh.AutoHandoffOnQuota && !handoffBusy
            && store.GetCurrentId() == host.AccountId
            && (nowTick - lastAutoHandoffTicks) >= 12_000L
            && HasHealthyBackupMember(fresh, host.AccountId, nowMs))
        {
            lastAutoHandoffTicks = nowTick;
            await PerformMergedPoolHandoffAsync(fresh.Id, markFromCooldown: true, reason: "auto_quota", autoSend: true, overrideDraft: ev.UserDraft);
        }
        else if (!isPreSend)
        {
            ShowPoolQuotaBanner(fresh, host.AccountId, ev.Detail);
        }
    }

    private void ShowPoolBalanceWarningBanner(MergedAccountPool pool, long accountId)
    {
        if (store.GetCurrentId() != accountId) return;
        activeQuotaPoolId = pool.Id;
        activeQuotaAccountId = accountId;
        activeQuotaBalanceConfirmMode = true;
        PoolQuotaText.Text = Strings.PoolBalanceBannerText;
        BtnPoolQuotaAction.Content = Strings.PoolBalanceBannerAction;
        BtnPoolQuotaAction.IsEnabled = true;
        MergedQuotaBanner.Visibility = Visibility.Visible;
    }

    private async Task ShowBalanceConsumptionConfirmDialogAsync(
        MergedAccountPool pool,
        long accountId,
        QuotaDecision dec,
        string draftText,
        bool resumeSendOnConfirm,
        Func<Task>? onApprovedOverride = null)
    {
        if (balanceDialogShowing || closing || mergedPools == null) return;
        balanceDialogShowing = true;
        try
        {
            var sb = new System.Text.StringBuilder();
            foreach (var mid in pool.MemberAccountIds)
            {
                var name = store.FindById(mid)?.Name ?? ("Muse " + mid);
                pool.MemberStats.TryGetValue(mid.ToString(), out var st);
                sb.Append("• ").Append(name).Append("：").Append(Strings.PoolMemberWeeklyDone);
                if (st != null && st.TopupBalance > 0)
                {
                    sb.Append(" · ").Append(!string.IsNullOrWhiteSpace(st.TopupLabel) ? st.TopupLabel : Strings.PoolMemberHasBalance);
                }
                sb.AppendLine();
            }
            var body = Strings.F(nameof(Strings.PoolBalanceDialogBodyFmt), pool.Name, sb.ToString().Trim());
            var confirmed = MessageBox.Show(this, body, Strings.PoolBalanceDialogTitle,
                MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes;
            if (!confirmed)
            {
                ShowPoolBalanceWarningBanner(pool, accountId);
                return;
            }
            mergedPools.ApproveBalanceConsumption(pool.Id);
            activeQuotaPoolId = null;
            activeQuotaBalanceConfirmMode = false;
            MergedQuotaBanner.Visibility = Visibility.Collapsed;
            var updated = mergedPools.GetPool(pool.Id);
            RenderAccounts();
            RefreshMergedPoolBar();
            Toast(Strings.ToastPoolBalanceApproved);
            if (onApprovedOverride != null)
            {
                await onApprovedOverride();
                return;
            }
            if (updated == null) return;
            if (dec.RecommendedAccountId > 0 && dec.RecommendedAccountId != accountId)
            {
                await PerformMergedPoolHandoffAsync(updated.Id, markFromCooldown: false, reason: "balance_mode",
                    autoSend: resumeSendOnConfirm, overrideDraft: draftText);
            }
            else if (sessions.Current is { IsDisposed: false } curHost && curHost.AccountId == accountId)
            {
                SyncHostQuotaGuard(curHost, updated);
                if (resumeSendOnConfirm)
                {
                    await Task.Delay(160);
                    await curHost.TriggerSendNowAsync();
                }
            }
        }
        finally
        {
            balanceDialogShowing = false;
        }
    }

    private void ShowPoolQuotaBanner(MergedAccountPool pool, long accountId, string detail)
    {
        if (store.GetCurrentId() != accountId) return;
        activeQuotaPoolId = pool.Id;
        activeQuotaAccountId = accountId;
        activeQuotaBalanceConfirmMode = false;
        var curName = store.FindById(accountId)?.Name ?? ("Muse " + accountId);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var nextId = pool.MemberAccountIds.FirstOrDefault(id => id != accountId && !MergedPoolStore.IsInCooldown(pool, id, now));
        if (nextId == 0) nextId = pool.MemberAccountIds.FirstOrDefault(id => id != accountId);
        var nextName = nextId > 0 ? (store.FindById(nextId)?.Name ?? ("Muse " + nextId)) : "-";

        PoolQuotaText.Text = Strings.F(nameof(Strings.PoolQuotaBannerFmt), curName, string.IsNullOrWhiteSpace(detail) ? "Quota" : detail);
        BtnPoolQuotaAction.Content = Strings.F(nameof(Strings.PoolQuotaBannerAction), nextName);
        BtnPoolQuotaAction.IsEnabled = nextId > 0;
        MergedQuotaBanner.Visibility = Visibility.Visible;
    }

    // ---------- 核心交互：智能新对话 / 跨号图文视频续聊 / 聚合历史 / 成员管理 ----------

    private async Task StartMergedPoolNewChatAsync(string poolId)
    {
        if (mergedPools == null) return;
        var prePool = mergedPools.GetPool(poolId);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (prePool != null
            && MergedPoolStore.AreAllWeeklyQuotasExhausted(prePool, now)
            && MergedPoolStore.CountBalanceAvailableMembers(prePool, now) > 0
            && !MergedPoolStore.IsBalanceApproved(prePool, now))
        {
            var dec = mergedPools.EvaluateQuotaAction(poolId, store.GetCurrentId(), now);
            await ShowBalanceConsumptionConfirmDialogAsync(prePool, store.GetCurrentId(), dec, "", false,
                () => StartMergedPoolNewChatAsync(poolId));
            return;
        }
        try
        {
            var route = mergedPools.PickAccountForNewChat(poolId, nowMs: now);
            activeQuotaPoolId = null;
            activeQuotaBalanceConfirmMode = false;
            MergedQuotaBanner.Visibility = Visibility.Collapsed;
            var name = store.FindById(route.AccountId)?.Name ?? ("Muse " + route.AccountId);
            var msg = route.AllInCooldown
                ? Strings.F(nameof(Strings.ToastPoolNewChatAllCoolFmt), name)
                : Strings.F(nameof(Strings.ToastPoolNewChatFmt), name);

            // 双缓冲无感切换：若目标账号 WebView2 已在热池中，先在后台隐藏加载 /thread/new，就绪后单帧切到前台
            if (store.GetCurrentId() != route.AccountId
                && sessions.Snapshot().TryGetValue(route.AccountId, out var warmHost)
                && !warmHost.IsDisposed)
            {
                var revealed = 0;
                Func<Task> revealAsync = async () =>
                {
                    if (Interlocked.Exchange(ref revealed, 1) != 0 || closing) return;
                    pendingPreloadReveals.Remove(route.AccountId);
                    await SwitchTo(route.AccountId, animate: false);
                    RenderAccounts();
                    RefreshMergedPoolBar();
                    Toast(msg);
                };
                pendingPreloadReveals[route.AccountId] = revealAsync;
                warmHost.ResumeIfSuspended();
                warmHost.Navigate(MergedPoolBridgeHelper.NewThreadUrl);
                _ = Task.Run(async () =>
                {
                    await Task.Delay(3800);
                    await Dispatcher.InvokeAsync(async () => await revealAsync()).Task.Unwrap();
                });
                return;
            }

            await SwitchTo(route.AccountId, animate: false);
            if (sessions.Current is { IsDisposed: false } host && host.AccountId == route.AccountId)
            {
                host.Navigate(MergedPoolBridgeHelper.NewThreadUrl);
            }
            RenderAccounts();
            RefreshMergedPoolBar();
            Toast(msg);
        }
        catch (Exception ex)
        {
            Toast(Strings.F(nameof(Strings.ToastPoolErrorFmt), ex.Message));
        }
    }

    private async void OnPoolQuotaActionClick(object sender, RoutedEventArgs e)
    {
        var pool = GetCurrentMergedPool();
        if (pool == null || mergedPools == null) return;
        if (activeQuotaBalanceConfirmMode)
        {
            var curId = store.GetCurrentId();
            var dec = mergedPools.EvaluateQuotaAction(pool.Id, curId);
            await ShowBalanceConsumptionConfirmDialogAsync(pool, curId, dec, "", false);
            return;
        }
        await PerformMergedPoolHandoffAsync(pool.Id, markFromCooldown: true, reason: "quota_detected", autoSend: false);
    }

    private void OnPoolQuotaDismissClick(object sender, RoutedEventArgs e)
    {
        activeQuotaPoolId = null;
        activeQuotaBalanceConfirmMode = false;
        MergedQuotaBanner.Visibility = Visibility.Collapsed;
    }

    private void OnPoolQuickSwitchMemberClick(object sender, RoutedEventArgs e)
    {
        var pool = GetCurrentMergedPool();
        if (pool == null) return;
        expandedPoolIds.Add(pool.Id);
        OpenDrawer();
        RenderAccounts();
    }

    private async Task PerformMergedPoolHandoffAsync(string poolId, bool markFromCooldown, string reason, bool autoSend = false, string? overrideDraft = null)
    {
        if (mergedPools == null || handoffBusy) return;
        var pool = mergedPools.GetPool(poolId);
        if (pool == null) return;
        if (pool.MemberAccountIds.Count < 2)
        {
            Toast(Strings.ToastPoolNoBackup);
            return;
        }

        handoffBusy = true;
        var deferredBusyRelease = false;
        try
        {
            var fromId = store.GetCurrentId();
            var fromName = store.FindById(fromId)?.Name ?? ("Muse " + fromId);
            if (!autoSend) Toast(Strings.ToastPoolHandoffStarted);

            // 1) 在原账号 WebView 内分片流式提取前序对话 + 原图 / 原视频（支持至 250MB，活跃分片自动续期防超时）
            ParsedPoolEvent? snap = null;
            WindowsStreamedHandoffSession? mediaSession = null;
            if (sessions.Current is { IsDisposed: false, Loaded: true } srcHost && srcHost.AccountId == fromId)
            {
                var token = Guid.NewGuid().ToString("N")[..10];
                mediaSession = new WindowsStreamedHandoffSession(mergedPools.CreateHandoffWorkDir(pool.Id));
                activeWinMediaStreams[token] = mediaSession;
                var tcs = new TaskCompletionSource<ParsedPoolEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
                pendingHandoffs[token] = tcs;
                try
                {
                    await srcHost.TriggerExtractHandoffSnapshotAsync(token);
                    var startedAt = Environment.TickCount64;
                    while (!tcs.Task.IsCompleted)
                    {
                        var finishedTask = await Task.WhenAny(tcs.Task, Task.Delay(2000));
                        if (finishedTask == tcs.Task) break;
                        var nowTick = Environment.TickCount64;
                        if ((nowTick - mediaSession.LastActivityTicks) >= 12_000L || (nowTick - startedAt) >= 180_000L)
                            break;
                    }
                    if (tcs.Task.IsCompletedSuccessfully) snap = await tcs.Task;
                }
                finally
                {
                    pendingHandoffs.Remove(token);
                    activeWinMediaStreams.TryRemove(token, out _);
                }
            }

            var turns = snap?.Turns ?? new List<HandoffTurn>();
            var media = snap?.Media ?? new List<ExtractedMediaPayload>();
            var streamedPaths = mediaSession?.SnapshotFiles() ?? new List<string>();
            var workDir = mediaSession?.WorkDir;
            mediaSession?.Dispose();
            var effectiveDraft = !string.IsNullOrWhiteSpace(overrideDraft) ? overrideDraft.Trim() : snap?.UserDraft;
            var pkg = await Task.Run(() => mergedPools.SaveHandoffPackageWithPreSavedMedia(
                workDir,
                pool.Id,
                pool.Name,
                fromName,
                turns,
                streamedPaths,
                media,
                snap?.StitchPreviews,
                snap?.VideoUsedKeyframesOnly == true,
                effectiveDraft,
                Strings.IsChinese));

            // 将完整前序上下文作为 handoff_context.md 附件静默随同媒体挂入，让输入框保持干净 1~2 行
            var attachPaths = new List<string>(pkg.MediaFilePaths);
            if (turns.Count > 0 && !string.IsNullOrEmpty(pkg.TranscriptPath) && File.Exists(pkg.TranscriptPath))
                attachPaths.Add(pkg.TranscriptPath);

            // 2) 标记原号冷却并挑出最健康替补子号
            var route = mergedPools.TriggerQuotaHandoff(pool.Id, fromId, markFromCooldown, reason);
            if (route.AccountId <= 0)
            {
                Toast(Strings.ToastPoolNoBackup);
                return;
            }
            activeQuotaPoolId = null;
            MergedQuotaBanner.Visibility = Visibility.Collapsed;

            // 3) 若目标子号 WebView2 已热驻留，则后台双缓冲预装配（缝合气泡 + 挂附件 + 填词），完成后单帧零闪切到前台
            var targetName = store.FindById(route.AccountId)?.Name ?? ("Muse " + route.AccountId);
            if (sessions.Snapshot().TryGetValue(route.AccountId, out var warmDst) && !warmDst.IsDisposed)
            {
                deferredBusyRelease = true;
                var revealed = 0;
                Func<Task> revealAsync = async () =>
                {
                    if (Interlocked.Exchange(ref revealed, 1) != 0 || closing) return;
                    handoffBusy = false;
                    await SwitchTo(route.AccountId, animate: false);
                    RenderAccounts();
                    RefreshMergedPoolBar();
                    if (autoSend) Toast(Strings.F(nameof(Strings.ToastPoolAutoHandoffFmt), targetName));
                };

                var ctx = new PendingStitchContext(
                    pool.Id,
                    fromId,
                    pkg.StitchedHtml,
                    $"{turns.Count} turns · {attachPaths.Count} files",
                    pkg.PromptText,
                    attachPaths,
                    PendingDeliveryAfterNav: true,
                    AutoSend: autoSend,
                    OnReadyReveal: revealAsync);
                pendingStitchByAccount[route.AccountId] = ctx;

                warmDst.ResumeIfSuspended();
                warmDst.Navigate(MergedPoolBridgeHelper.NewThreadUrl);
                _ = Task.Run(async () =>
                {
                    await Task.Delay(7500);
                    await Dispatcher.InvokeAsync(async () => await revealAsync()).Task.Unwrap();
                });
                return;
            }

            var coldCtx = new PendingStitchContext(
                pool.Id,
                fromId,
                pkg.StitchedHtml,
                $"{turns.Count} turns · {attachPaths.Count} files",
                pkg.PromptText,
                attachPaths,
                PendingDeliveryAfterNav: true,
                AutoSend: autoSend,
                OnReadyReveal: null);
            pendingStitchByAccount[route.AccountId] = coldCtx;

            await SwitchTo(route.AccountId, animate: false);
            RenderAccounts();
            RefreshMergedPoolBar();

            if (sessions.Current is { IsDisposed: false } dstHost && dstHost.AccountId == route.AccountId)
            {
                dstHost.Navigate(MergedPoolBridgeHelper.NewThreadUrl);
            }
        }
        catch (Exception ex)
        {
            Toast(Strings.F(nameof(Strings.ToastPoolErrorFmt), ex.Message));
        }
        finally
        {
            if (!deferredBusyRelease) handoffBusy = false;
        }
    }

    private async Task DeliverPendingHandoffToHostAsync(AccountWebHost host, PendingStitchContext ctx)
    {
        if (!pendingStitchByAccount.Remove(host.AccountId)) return;
        await Task.Delay(650);
        if (host.IsDisposed) return;

        // Level 3A：在目标子号页面 [role="log"] 顶部缝合原生气泡样式的前序只读对话
        await host.InjectStitchedHistoryAsync(ctx.StitchedHtml, isDarkTheme);

        // 投喂原图 / 原视频（或关键帧）+ handoff_context.md 附件
        SharedFeedMode? mode = null;
        if (ctx.MediaFiles.Count > 0)
        {
            var res = await host.FeedFilesAsync(ctx.MediaFiles);
            mode = res.Mode;
            // CDP 传的是本地磁盘路径，留出 15 分钟给浏览器向云端上传超大视频，到期后自动阅后即焚清理本地临时大文件
            var filesToBurn = ctx.MediaFiles.ToList();
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(TimeSpan.FromMinutes(15));
                    MergedPoolStore.DeleteTempMediaFiles(filesToBurn);
                }
                catch { }
            });
        }

        // 填入精简续聊提示词
        try { Clipboard.SetText(ctx.PromptText); } catch { }
        var injected = await host.InjectPromptTextAsync(ctx.PromptText, autoSend: false);
        if (!injected)
        {
            await Task.Delay(900);
            if (!host.IsDisposed)
            {
                await host.InjectStitchedHistoryAsync(ctx.StitchedHtml, isDarkTheme);
                await host.InjectPromptTextAsync(ctx.PromptText, autoSend: false);
            }
        }

        // 若处于双缓冲隐藏态，等全部 DOM/附件就绪后再单帧切到前台
        if (ctx.OnReadyReveal != null)
        {
            await Task.Delay(250);
            await ctx.OnReadyReveal();
        }

        if (ctx.AutoSend && !host.IsDisposed)
        {
            await host.InjectPromptTextAsync(ctx.PromptText, autoSend: true);
        }

        var targetName = store.FindById(host.AccountId)?.Name ?? ("Muse " + host.AccountId);
        if (ctx.AutoSend && ctx.OnReadyReveal == null)
            Toast(Strings.F(nameof(Strings.ToastPoolAutoHandoffFmt), targetName));
        else if (!ctx.AutoSend)
        {
            if (ctx.MediaFiles.Count > 0 && mode == SharedFeedMode.ArmedChooserIntercept)
                Toast(Strings.F(nameof(Strings.ToastPoolHandoffArmedFmt), targetName));
            else
                Toast(Strings.F(nameof(Strings.ToastPoolHandoffDoneFmt), targetName, ctx.MediaFiles.Count));
        }
    }

    private async Task OpenMergedThreadAsync(string poolId, long accountId, string url)
    {
        if (mergedPools == null) return;
        mergedPools.SetActivePoolId(poolId);
        mergedPools.SetPoolActiveMember(poolId, accountId);
        var normTarget = (url ?? "").TrimEnd('/');

        if (store.GetCurrentId() != accountId
            && !string.IsNullOrEmpty(normTarget)
            && sessions.Snapshot().TryGetValue(accountId, out var warmHost)
            && !warmHost.IsDisposed
            && !string.Equals(warmHost.CurrentUrl?.TrimEnd('/'), normTarget, StringComparison.OrdinalIgnoreCase))
        {
            var revealed = 0;
            Func<Task> revealAsync = async () =>
            {
                if (Interlocked.Exchange(ref revealed, 1) != 0 || closing) return;
                pendingPreloadReveals.Remove(accountId);
                await SwitchTo(accountId, animate: false);
                RenderAccounts();
                RefreshMergedPoolBar();
            };
            pendingPreloadReveals[accountId] = revealAsync;
            warmHost.ResumeIfSuspended();
            warmHost.Navigate(url!);
            _ = Task.Run(async () =>
            {
                await Task.Delay(3800);
                await Dispatcher.InvokeAsync(async () => await revealAsync()).Task.Unwrap();
            });
            return;
        }

        if (store.GetCurrentId() != accountId)
            await SwitchTo(accountId, animate: false);
        if (sessions.Current is { IsDisposed: false } host && host.AccountId == accountId)
        {
            if (!string.IsNullOrEmpty(normTarget)
                && !string.Equals(host.CurrentUrl?.TrimEnd('/'), normTarget, StringComparison.OrdinalIgnoreCase))
                host.Navigate(url!);
        }
        RenderAccounts();
        RefreshMergedPoolBar();
    }

    private async Task ShowUnavailablePoolThreadDialogAsync(
        MergedAccountPool pool,
        string threadId,
        long accountId,
        string url,
        string title,
        string reason,
        string acctSnapshot)
    {
        if (mergedPools == null) return;
        var existingAcct = accountId > 0 ? store.FindById(accountId) : null;
        var acctName = existingAcct?.Name
            ?? (!string.IsNullOrWhiteSpace(acctSnapshot) ? acctSnapshot : ("Muse " + accountId));
        var msg = reason switch
        {
            MergedPoolStore.ReasonAccountDeleted => Strings.F(nameof(Strings.PoolUnavailMsgDeletedFmt), acctName),
            MergedPoolStore.ReasonMemberRemoved => Strings.F(nameof(Strings.PoolUnavailMsgRemovedFmt), acctName),
            MergedPoolStore.ReasonAccountLoggedOut => Strings.F(nameof(Strings.PoolUnavailMsgLoggedOutFmt), acctName),
            MergedPoolStore.ReasonAccountChanged => Strings.F(nameof(Strings.PoolUnavailMsgChangedFmt), acctName),
            _ => Strings.F(nameof(Strings.PoolUnavailMsgMissingFmt), acctName),
        };

        var win = new Window
        {
            Title = string.IsNullOrWhiteSpace(title) ? Strings.PoolUnavailDialogTitle : $"{title} · {Strings.PoolUnavailDialogTitle}",
            Width = 420,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
            Background = palette.DrawerBg,
            Owner = this,
        };
        var sp = new StackPanel { Margin = new Thickness(18) };
        sp.Children.Add(new TextBlock
        {
            Text = msg,
            Foreground = palette.Foreground,
            FontSize = 12.5,
            LineHeight = 20,
            TextWrapping = TextWrapping.Wrap,
        });

        var actions = new WrapPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        string? pickedAction = null;

        void AddActionBtn(string text, string key, Brush bg, Brush fg)
        {
            var b = new Button
            {
                Content = text,
                Template = (ControlTemplate)FindResource("PillTemplate"),
                Background = bg,
                Foreground = fg,
                FontSize = 11.5,
                Padding = new Thickness(12, 6, 12, 6),
                Margin = new Thickness(6, 4, 0, 0),
                Cursor = Cursors.Hand,
            };
            b.Click += (_, _) => { pickedAction = key; win.Close(); };
            actions.Children.Add(b);
        }

        if (reason == MergedPoolStore.ReasonMemberRemoved && existingAcct != null
            && mergedPools.FindPoolForAccount(existingAcct.Id) == null)
        {
            AddActionBtn(Strings.PoolUnavailBtnReadd, "readd", MuseNativeBlueBrush, Brushes.White);
            AddActionBtn(Strings.PoolUnavailBtnOpenStandalone, "open", palette.ButtonBg, palette.Foreground);
        }
        else if (reason == MergedPoolStore.ReasonAccountLoggedOut && existingAcct != null)
        {
            AddActionBtn(Strings.PoolUnavailBtnGoLogin, "login", MuseNativeBlueBrush, Brushes.White);
        }

        if (!string.IsNullOrEmpty(threadId))
            AddActionBtn(Strings.PoolUnavailBtnRemove, "remove", palette.ErrorBadgeBg, palette.ErrorBadgeFg);
        AddActionBtn(Strings.BtnCancel, "cancel", palette.ButtonBg, palette.SecondaryText);

        sp.Children.Add(actions);
        win.Content = sp;
        win.ShowDialog();

        if (pickedAction == "readd" && existingAcct != null)
        {
            try
            {
                var nextIds = new List<long>(pool.MemberAccountIds) { existingAcct.Id };
                mergedPools.UpdatePoolMembers(pool.Id, pool.Name, nextIds, accountNameSnapshots: BuildPoolAccountNameMap(pool));
                RenderAccounts();
                RefreshMergedPoolBar();
                SyncCurrentHostPoolHistory();
                Toast(Strings.F(nameof(Strings.ToastPoolMemberReaddedFmt), existingAcct.Name));
            }
            catch (Exception ex) { Toast(Strings.F(nameof(Strings.ToastPoolErrorFmt), ex.Message)); }
        }
        else if (pickedAction == "open" && existingAcct != null)
        {
            await SwitchTo(existingAcct.Id, animate: false);
            if (sessions.Current is { IsDisposed: false } h && h.AccountId == existingAcct.Id && !string.IsNullOrEmpty(url))
                h.Navigate(url);
        }
        else if (pickedAction == "login" && existingAcct != null)
        {
            await SwitchTo(existingAcct.Id, animate: false);
        }
        else if (pickedAction == "remove" && !string.IsNullOrEmpty(threadId))
        {
            if (mergedPools.RemoveThread(pool.Id, threadId))
            {
                RenderAccounts();
                SyncCurrentHostPoolHistory();
                Toast(Strings.ToastPoolThreadRemoved);
            }
        }
    }

    private void OpenPoolHistoryWindow(MergedAccountPool pool)
    {
        if (pool == null) return;

        var win = new Window
        {
            Title = Strings.F(nameof(Strings.PoolHistoryTitleFmt), pool.Name),
            Width = 460,
            Height = 500,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = palette.DrawerBg,
            Owner = this,
        };
        var dock = new DockPanel { LastChildFill = true };
        var scroller = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var panel = new StackPanel { Margin = new Thickness(14) };

        var memberSet = new HashSet<long>(pool.MemberAccountIds);
        var loggedMap = BuildPoolMemberLoggedMap(pool);
        var unavailCount = 0;

        if (pool.Threads.Count == 0)
        {
            panel.Children.Add(new TextBlock
            {
                Text = Strings.PoolHistoryEmpty,
                Foreground = palette.MutedText,
                FontSize = 12.5,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(6, 20, 6, 0),
                TextAlignment = TextAlignment.Center,
            });
        }
        else
        {
            var hasReal = pool.Threads.Any(t => !t.ChatUrl.EndsWith("/thread/new", StringComparison.OrdinalIgnoreCase));
            foreach (var th in pool.Threads)
            {
                if (hasReal && th.ChatUrl.EndsWith("/thread/new", StringComparison.OrdinalIgnoreCase)) continue;
                var reason = MergedPoolBridgeHelper.ResolveEffectiveUnavailableReason(th, memberSet, loggedMap);
                var isUnavail = reason.Length > 0;
                if (isUnavail) unavailCount++;
                var acctName = store.FindById(th.AccountId)?.Name
                    ?? (!string.IsNullOrWhiteSpace(th.AccountNameSnapshot) ? th.AccountNameSnapshot : ("Muse " + th.AccountId));
                var btn = new Button
                {
                    Template = (ControlTemplate)FindResource("PillTemplate"),
                    Background = palette.CardBg,
                    Foreground = palette.Foreground,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    Padding = new Thickness(12, 9, 12, 9),
                    Margin = new Thickness(0, 0, 0, 6),
                    Opacity = isUnavail ? 0.68 : 1.0,
                    Cursor = Cursors.Hand,
                };
                var rowDock = new DockPanel { LastChildFill = true };
                if (isUnavail)
                {
                    var badge = new Border
                    {
                        Background = palette.ErrorBadgeBg,
                        CornerRadius = new CornerRadius(9),
                        Padding = new Thickness(7, 2, 7, 2),
                        Margin = new Thickness(8, 0, 0, 0),
                        VerticalAlignment = VerticalAlignment.Center,
                        Child = new TextBlock
                        {
                            Text = MergedPoolBridgeHelper.UnavailableBadgeLabel(reason, Strings.IsChinese),
                            Foreground = palette.ErrorBadgeFg,
                            FontSize = 10.5,
                            FontWeight = FontWeights.SemiBold,
                        },
                    };
                    DockPanel.SetDock(badge, Dock.Right);
                    rowDock.Children.Add(badge);
                }
                var sp = new StackPanel();
                var titleTb = new TextBlock
                {
                    Text = th.Title,
                    Foreground = palette.Foreground,
                    FontSize = 12.5,
                    FontWeight = FontWeights.Bold,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                };
                if (isUnavail) titleTb.TextDecorations = TextDecorations.Strikethrough;
                sp.Children.Add(titleTb);
                sp.Children.Add(new TextBlock
                {
                    Text = $"{acctName} · {th.ChatUrl}",
                    Foreground = palette.MutedText,
                    FontSize = 10.5,
                    Margin = new Thickness(0, 2, 0, 0),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                });
                rowDock.Children.Add(sp);
                btn.Content = rowDock;
                var captured = th;
                var capturedReason = reason;
                btn.Click += async (_, _) =>
                {
                    win.Close();
                    if (capturedReason.Length > 0)
                        await ShowUnavailablePoolThreadDialogAsync(pool, captured.Id, captured.AccountId, captured.ChatUrl, captured.Title, capturedReason, captured.AccountNameSnapshot);
                    else
                        await OpenMergedThreadAsync(pool.Id, captured.AccountId, captured.ChatUrl);
                };
                panel.Children.Add(btn);
            }
        }

        if (unavailCount > 0)
        {
            var foot = new Border { BorderBrush = palette.BorderBrush, BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(14, 8, 14, 8) };
            var btnClear = new Button
            {
                Content = Strings.F(nameof(Strings.PoolHistoryClearUnavailFmt), unavailCount),
                Template = (ControlTemplate)FindResource("PillTemplate"),
                Background = palette.ErrorBadgeBg,
                Foreground = palette.ErrorBadgeFg,
                FontSize = 11.5,
                Padding = new Thickness(12, 6, 12, 6),
                HorizontalAlignment = HorizontalAlignment.Right,
                Cursor = Cursors.Hand,
            };
            btnClear.Click += (_, _) =>
            {
                var n = mergedPools!.RemoveUnavailableThreads(pool.Id);
                RenderAccounts();
                SyncCurrentHostPoolHistory();
                Toast(Strings.F(nameof(Strings.ToastPoolUnavailClearedFmt), n));
                win.Close();
            };
            foot.Child = btnClear;
            DockPanel.SetDock(foot, Dock.Bottom);
            dock.Children.Add(foot);
        }

        scroller.Content = panel;
        dock.Children.Add(scroller);
        win.Content = dock;
        win.ShowDialog();
    }

    // ---------- 弹窗：创建合并组 / 编辑成员（删成员强警告） / 解散合并组 ----------

    private void OnCreateMergedPoolClick(object sender, RoutedEventArgs e)
    {
        if (mergedPools == null) return;
        var all = store.All();
        var eligible = all.Where(a => mergedPools.FindPoolForAccount(a.Id) == null).ToList();
        if (eligible.Count < 2)
        {
            Toast(Strings.ToastPoolNeedTwo);
            return;
        }
        var picked = ShowPoolMembersDialog(Strings.PoolDialogCreateTitle, Strings.PoolNameDefault, eligible, preselected: null, minSelect: 2);
        if (picked == null) return;

        try
        {
            var created = mergedPools.CreatePool(picked.Value.Name, picked.Value.AccountIds);
            RenderAccounts();
            RefreshMergedPoolBar();
            Toast(Strings.F(nameof(Strings.ToastPoolCreatedFmt), created.Name));
            _ = ActivateMergedPoolAsync(created.Id);
        }
        catch (Exception ex)
        {
            Toast(Strings.F(nameof(Strings.ToastPoolErrorFmt), ex.Message));
        }
    }

    private void OpenEditMergedPoolDialog(MergedAccountPool pool)
    {
        if (mergedPools == null) return;
        var all = store.All();
        var eligible = all.Where(a =>
        {
            var owner = mergedPools.FindPoolForAccount(a.Id);
            return owner == null || owner.Id == pool.Id;
        }).ToList();

        var picked = ShowPoolMembersDialog(
            Strings.PoolDialogEditTitle,
            pool.Name,
            eligible,
            preselected: new HashSet<long>(pool.MemberAccountIds),
            minSelect: 1);
        if (picked == null) return;

        var removed = pool.MemberAccountIds.Where(id => !picked.Value.AccountIds.Contains(id)).ToList();
        if (removed.Count > 0)
        {
            var orphanCount = pool.Threads.Count(t => removed.Contains(t.AccountId));
            var confirm = MessageBox.Show(
                Strings.F(nameof(Strings.PoolEditRemoveWarnFmt), removed.Count, orphanCount),
                Strings.PoolDialogEditTitle,
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning,
                MessageBoxResult.No);
            if (confirm != MessageBoxResult.Yes) return;
        }

        try
        {
            var snaps = BuildPoolAccountNameMap(pool);
            var res = mergedPools.UpdatePoolMembers(pool.Id, picked.Value.Name, picked.Value.AccountIds, accountNameSnapshots: snaps);
            foreach (var remId in res.RemovedAccountIds)
            {
                if (sessions.Snapshot().TryGetValue(remId, out var h))
                    _ = h.ApplyPoolBridgeAsync(null, null);
            }
            if (!res.Pool.MemberAccountIds.Contains(store.GetCurrentId()) && res.Pool.MemberAccountIds.Count > 0)
            {
                _ = SwitchTo(res.Pool.ActiveAccountId, animate: false);
            }
            RenderAccounts();
            RefreshMergedPoolBar();
            SyncCurrentHostPoolHistory();
            Toast(Strings.F(nameof(Strings.ToastPoolUpdatedFmt), res.Pool.Name));
        }
        catch (Exception ex)
        {
            Toast(Strings.F(nameof(Strings.ToastPoolErrorFmt), ex.Message));
        }
    }

    private void ConfirmDissolvePool(MergedAccountPool pool)
    {
        if (mergedPools == null) return;
        var ans = MessageBox.Show(
            Strings.F(nameof(Strings.PoolDissolveConfirmFmt), pool.Name),
            Strings.PoolDissolveTitle,
            MessageBoxButton.YesNo,
            MessageBoxImage.Question,
            MessageBoxResult.No);
        if (ans != MessageBoxResult.Yes) return;

        foreach (var id in pool.MemberAccountIds)
        {
            if (sessions.Snapshot().TryGetValue(id, out var h))
                _ = h.ApplyPoolBridgeAsync(null, null);
        }
        mergedPools.DeletePool(pool.Id);
        expandedPoolIds.Remove(pool.Id);
        RenderAccounts();
        RefreshMergedPoolBar();
        Toast(Strings.F(nameof(Strings.ToastPoolDissolvedFmt), pool.Name));
    }

    private (string Name, List<long> AccountIds)? ShowPoolMembersDialog(
        string title,
        string defaultName,
        List<Account> candidates,
        HashSet<long>? preselected,
        int minSelect)
    {
        var win = new Window
        {
            Title = title,
            Width = 390,
            SizeToContent = SizeToContent.Height,
            MaxHeight = 560,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
            Background = palette.DrawerBg,
            Owner = this,
        };
        var panel = new StackPanel { Margin = new Thickness(18) };
        panel.Children.Add(new TextBlock
        {
            Text = Strings.PoolNameLabel,
            Foreground = palette.Foreground,
            FontSize = 12,
            FontWeight = FontWeights.Bold,
            Margin = new Thickness(0, 0, 0, 5),
        });
        var nameBox = new TextBox
        {
            Text = defaultName,
            Background = palette.InputBg,
            Foreground = palette.Foreground,
            CaretBrush = palette.Foreground,
            BorderBrush = palette.BorderBrush,
            Padding = new Thickness(8, 6, 8, 6),
            FontSize = 13,
        };
        panel.Children.Add(nameBox);

        panel.Children.Add(new TextBlock
        {
            Text = Strings.PoolPickMembersHint,
            Foreground = palette.MutedText,
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 10, 0, 8),
        });

        var scroller = new ScrollViewer { MaxHeight = 230, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var list = new StackPanel();
        var boxes = new List<(Account Acct, CheckBox Box)>();
        Button btnOk = null!;

        void RefreshOk()
        {
            btnOk.IsEnabled = boxes.Count(x => x.Box.IsChecked == true) >= minSelect;
        }

        foreach (var acct in candidates)
        {
            var cb = new CheckBox
            {
                Content = acct.Name,
                Foreground = palette.Foreground,
                FontSize = 12.5,
                Margin = new Thickness(2, 4, 2, 4),
                IsChecked = preselected != null && preselected.Contains(acct.Id),
            };
            cb.Checked += (_, _) => RefreshOk();
            cb.Unchecked += (_, _) => RefreshOk();
            boxes.Add((acct, cb));
            list.Children.Add(cb);
        }
        scroller.Content = list;
        panel.Children.Add(scroller);

        (string Name, List<long> AccountIds)? result = null;
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        var btnCancel = new Button
        {
            Content = Strings.BtnCancel,
            Padding = new Thickness(14, 6, 14, 6),
            Margin = new Thickness(0, 0, 8, 0),
            Background = palette.ButtonBg,
            Foreground = palette.Foreground,
            Template = (ControlTemplate)FindResource("PillTemplate"),
        };
        btnCancel.Click += (_, _) => win.Close();

        btnOk = new Button
        {
            Content = Strings.GsDone,
            Padding = new Thickness(16, 6, 16, 6),
            Background = palette.Accent,
            Foreground = Brushes.White,
            FontWeight = FontWeights.Bold,
            Template = (ControlTemplate)FindResource("PillTemplate"),
        };
        btnOk.Click += (_, _) =>
        {
            var ids = boxes.Where(x => x.Box.IsChecked == true).Select(x => x.Acct.Id).ToList();
            if (ids.Count < minSelect) return;
            var nm = nameBox.Text.Trim();
            if (nm.Length == 0) nm = defaultName;
            result = (nm, ids);
            win.Close();
        };
        RefreshOk();
        row.Children.Add(btnCancel);
        row.Children.Add(btnOk);
        panel.Children.Add(row);

        win.Content = panel;
        win.ShowDialog();
        return result;
    }
}
