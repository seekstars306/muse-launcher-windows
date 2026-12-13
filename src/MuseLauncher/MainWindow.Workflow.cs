using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using MuseLauncher.Core;

namespace MuseLauncher;

public partial class MainWindow
{
    private WorkflowEngine workflowEngine = null!;
    private bool showingWorkflowSubTab = true;
    private bool workflowAutoSend;

    private void InitWorkflowEngine()
    {
        workflowEngine = new WorkflowEngine(sharedSpace);
    }

    private void ApplyWorkflowLanguage()
    {
        BtnSharedSubWorkflow.Content = Strings.SharedSubTabWorkflow;
        BtnSharedSubFiles.Content = Strings.SharedSubTabFiles;
        BtnWfSetup.Content = Strings.WfBtnSetup;
        BtnWfDispatchPlanner.Content = Strings.WfDispatchPlanner;
        BtnWfDispatchReplan.Content = Strings.WfDispatchReplan;
        RefreshWorkflowAutoSendVisual();
    }

    private void ApplyWorkflowTheme()
    {
        WorkflowGoalCard.Background = palette.CardBg;
        WorkflowGoalCard.BorderBrush = palette.BorderBrush;
        WorkflowGoalText.Foreground = palette.Foreground;
        WorkflowPlannerText.Foreground = palette.MutedText;
        WorkflowStatusText.Foreground = palette.MutedText;
        WorkflowEmptyText.Foreground = palette.MutedText;
        foreach (var btn in new[] { BtnWfSetup, BtnWfImportDag })
        {
            btn.Background = palette.CardBg;
            btn.Foreground = palette.Foreground;
        }
        BtnWfDispatchPlanner.Background = palette.Accent;
        BtnWfDispatchPlanner.Foreground = Brushes.White;
        RefreshWorkflowAutoSendVisual();
    }

    private void RefreshWorkflowAutoSendVisual()
    {
        BtnWfAutoSend.Content = workflowAutoSend ? Strings.WfAutoSendOn : Strings.WfAutoSendOff;
        BtnWfAutoSend.Background = workflowAutoSend ? palette.Accent : palette.ButtonBg;
        BtnWfAutoSend.Foreground = workflowAutoSend ? Brushes.White : palette.SecondaryText;
    }

    private void OnSharedSubWorkflowClick(object sender, RoutedEventArgs e)
    {
        showingWorkflowSubTab = true;
        RenderSharedSpace();
    }

    private void OnSharedSubFilesClick(object sender, RoutedEventArgs e)
    {
        showingWorkflowSubTab = false;
        RenderSharedSpace();
    }

    private void OnWfToggleAutoSendClick(object sender, RoutedEventArgs e)
    {
        workflowAutoSend = !workflowAutoSend;
        RefreshWorkflowAutoSendVisual();
    }

    private void RenderWorkflowSubView(SharedWorkspaceInfo? activeInfo)
    {
        if (SharedSubTabBar == null || SharedWorkflowView == null || SharedFilesView == null) return;

        if (activeInfo == null)
        {
            SharedSubTabBar.Visibility = Visibility.Collapsed;
            SharedWorkflowView.Visibility = Visibility.Collapsed;
            SharedFilesView.Visibility = Visibility.Visible;
            WorkflowNodeList.Children.Clear();
            return;
        }

        SharedSubTabBar.Visibility = Visibility.Visible;
        BtnSharedSubWorkflow.Background = showingWorkflowSubTab ? palette.Accent : palette.ButtonBg;
        BtnSharedSubWorkflow.Foreground = showingWorkflowSubTab ? Brushes.White : palette.SecondaryText;
        BtnSharedSubFiles.Background = !showingWorkflowSubTab ? palette.Accent : palette.ButtonBg;
        BtnSharedSubFiles.Foreground = !showingWorkflowSubTab ? Brushes.White : palette.SecondaryText;

        SharedWorkflowView.Visibility = showingWorkflowSubTab ? Visibility.Visible : Visibility.Collapsed;
        SharedFilesView.Visibility = !showingWorkflowSubTab ? Visibility.Visible : Visibility.Collapsed;

        if (!showingWorkflowSubTab || DrawerContent.Visibility != Visibility.Visible || !showingSharedTab)
            return;

        workflowEngine.RecoverExpiredLeases(activeInfo.Id);
        var state = workflowEngine.GetWorkflow(activeInfo.Id);
        WorkflowNodeList.Children.Clear();

        if (state == null)
        {
            WorkflowGoalCard.Visibility = Visibility.Collapsed;
            WorkflowStatusText.Visibility = Visibility.Collapsed;
            BtnWfImportDag.IsEnabled = false;
            BtnWfImportDag.Content = Strings.WfBtnImportDag;
            WorkflowEmptyText.Text = Strings.WfEmptyInitHint;
            WorkflowEmptyText.Visibility = Visibility.Visible;
            return;
        }

        var plannerName = ResolveAccountDisplayName(state.PlannerAccountId, activeInfo);
        WorkflowGoalCard.Visibility = Visibility.Visible;
        WorkflowGoalText.Text = state.Goal;
        WorkflowGoalText.ToolTip = state.Goal;
        WorkflowPlannerText.Text = Strings.F(nameof(Strings.WfPlannerLabelFmt), plannerName, state.GraphVersion);

        var hasNodes = state.Nodes.Count > 0;
        var hasReplan = !string.IsNullOrWhiteSpace(state.PendingReplanReason);
        BtnWfImportDag.IsEnabled = true;
        BtnWfImportDag.Content = hasReplan ? Strings.WfBtnPatchDag : Strings.WfBtnImportDag;
        BtnWfDispatchPlanner.Visibility = !hasNodes ? Visibility.Visible : Visibility.Collapsed;
        BtnWfDispatchReplan.Visibility = hasReplan ? Visibility.Visible : Visibility.Collapsed;

        if (!hasNodes)
        {
            WorkflowStatusText.Visibility = Visibility.Collapsed;
            WorkflowEmptyText.Text = Strings.WfEmptyDagHint;
            WorkflowEmptyText.Visibility = Visibility.Visible;
            return;
        }

        var ready = state.Nodes.Count(n => n.Status is WorkflowNodeStatus.Ready or WorkflowNodeStatus.Rework);
        var running = state.Nodes.Count(n => n.Status == WorkflowNodeStatus.Running);
        var verifying = state.Nodes.Count(n => n.Status == WorkflowNodeStatus.Verifying);
        var committed = state.Nodes.Count(n => n.Status == WorkflowNodeStatus.Committed);
        WorkflowStatusText.Text = Strings.F(nameof(Strings.WfSummaryFmt), ready, running, verifying, committed, state.Nodes.Count);
        WorkflowStatusText.Visibility = Visibility.Visible;
        WorkflowEmptyText.Visibility = Visibility.Collapsed;

        foreach (var node in state.Nodes)
            WorkflowNodeList.Children.Add(MakeWorkflowNodeCard(activeInfo, state, node));
    }

    private UIElement MakeWorkflowNodeCard(SharedWorkspaceInfo wsInfo, WorkflowState state, WorkflowNode node)
    {
        var card = new Border
        {
            Background = palette.CardBg,
            BorderBrush = node.Status == WorkflowNodeStatus.Running ? palette.Accent : palette.BorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(9, 8, 9, 8),
            Margin = new Thickness(0, 0, 0, 7),
        };
        var panel = new StackPanel();

        // 标题行：状态徽章 + NodeId · Title
        var topRow = new DockPanel { LastChildFill = true };
        var statusBadge = new Border
        {
            Background = StatusBadgeBrush(node.Status),
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(5, 1.5, 5, 1.5),
            Margin = new Thickness(0, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        statusBadge.Child = new TextBlock
        {
            Text = node.Status,
            FontSize = 8.5,
            FontWeight = FontWeights.Bold,
            Foreground = Brushes.White,
        };
        DockPanel.SetDock(statusBadge, Dock.Left);
        topRow.Children.Add(statusBadge);

        topRow.Children.Add(new TextBlock
        {
            Text = $"{node.NodeId} · {node.Title}",
            Foreground = palette.Foreground,
            FontSize = 12,
            FontWeight = FontWeights.Bold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = $"{node.NodeId} · {node.Title}\n{node.Instructions}",
        });
        panel.Children.Add(topRow);

        // 依赖与能力行
        var metaParts = new List<string>();
        if (node.Deps.Count > 0)
            metaParts.Add(Strings.F(nameof(Strings.WfNodeDepsFmt), string.Join(",", node.Deps)));
        if (node.RequiredCaps.Count > 0)
            metaParts.Add(Strings.F(nameof(Strings.WfNodeCapsFmt), string.Join(",", node.RequiredCaps)));
        if (node.CriticRequired) metaParts.Add("Critic");
        if (metaParts.Count > 0)
        {
            panel.Children.Add(new TextBlock
            {
                Text = string.Join(" · ", metaParts),
                Foreground = palette.MutedText,
                FontSize = 10,
                Margin = new Thickness(0, 3, 0, 0),
                TextWrapping = TextWrapping.Wrap,
            });
        }

        if (!string.IsNullOrWhiteSpace(node.ReworkFeedback))
        {
            panel.Children.Add(new TextBlock
            {
                Text = "⚠ " + node.ReworkFeedback,
                Foreground = ReviewAmberBrush,
                FontSize = 10.5,
                Margin = new Thickness(0, 3, 0, 0),
                TextWrapping = TextWrapping.Wrap,
            });
        }

        if (node.Status == WorkflowNodeStatus.Committed)
        {
            panel.Children.Add(new TextBlock
            {
                Text = Strings.F(nameof(Strings.WfNodeCommittedFmt), node.ArtifactItemIds.Count),
                Foreground = DonePillBrush,
                FontSize = 10.5,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 4, 0, 0),
            });
            if (!string.IsNullOrWhiteSpace(node.OutputSummary))
            {
                panel.Children.Add(new TextBlock
                {
                    Text = node.OutputSummary,
                    Foreground = palette.SecondaryText,
                    FontSize = 10.5,
                    Margin = new Thickness(0, 2, 0, 0),
                    TextWrapping = TextWrapping.Wrap,
                });
            }
        }
        else if (node.Status is WorkflowNodeStatus.Ready or WorkflowNodeStatus.Rework)
        {
            var rec = workflowEngine.RecommendAccountForNode(wsInfo.Id, node.NodeId, forCritic: false);
            var recName = ResolveAccountDisplayName(rec.AccountId, wsInfo);
            var btnRow = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 6, 0, 0) };
            var btnPick = new Button
            {
                Content = Strings.WfBtnPickAcct,
                Template = (ControlTemplate)FindResource("PillTemplate"),
                Background = palette.ButtonBg,
                Foreground = palette.SecondaryText,
                FontSize = 10.5,
                Padding = new Thickness(8, 5, 8, 5),
                Margin = new Thickness(4, 0, 0, 0),
                Cursor = System.Windows.Input.Cursors.Hand,
            };
            btnPick.Click += async (_, _) =>
            {
                var chosen = PromptPickBoundAccount(wsInfo, excludeAccountId: 0);
                if (chosen > 0) await DispatchWorkflowNodeAsync(wsInfo.Id, node.NodeId, chosen);
            };
            DockPanel.SetDock(btnPick, Dock.Right);
            btnRow.Children.Add(btnPick);

            var btnGo = new Button
            {
                Content = Strings.F(nameof(Strings.WfBtnDispatchFmt), recName),
                Template = (ControlTemplate)FindResource("PillTemplate"),
                Background = palette.Accent,
                Foreground = Brushes.White,
                FontSize = 11,
                FontWeight = FontWeights.Bold,
                Padding = new Thickness(8, 5, 8, 5),
                Cursor = System.Windows.Input.Cursors.Hand,
                ToolTip = rec.Reason,
            };
            btnGo.Click += async (_, _) => await DispatchWorkflowNodeAsync(wsInfo.Id, node.NodeId, rec.AccountId);
            btnRow.Children.Add(btnGo);
            panel.Children.Add(btnRow);
        }
        else if (node.Status == WorkflowNodeStatus.Running)
        {
            var workerName = ResolveAccountDisplayName(node.AssignedAccountId, wsInfo);
            panel.Children.Add(new TextBlock
            {
                Text = $"▶ {workerName} (Attempt #{node.Attempt})",
                Foreground = palette.Accent,
                FontSize = 10.5,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 4, 0, 0),
            });

            var actions = new Grid { Margin = new Thickness(0, 6, 0, 0) };
            actions.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            actions.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var btnSubmit = new Button
            {
                Content = Strings.WfBtnSubmitL1,
                Template = (ControlTemplate)FindResource("PillTemplate"),
                Background = DonePillBrush,
                Foreground = Brushes.White,
                FontSize = 11,
                FontWeight = FontWeights.Bold,
                Padding = new Thickness(8, 5, 8, 5),
                Margin = new Thickness(0, 0, 4, 0),
                Cursor = System.Windows.Input.Cursors.Hand,
            };
            btnSubmit.Click += async (_, _) => await SubmitWorkflowNodeAsync(wsInfo, node);
            Grid.SetColumn(btnSubmit, 0);
            actions.Children.Add(btnSubmit);

            var btnTrip = new Button
            {
                Content = Strings.WfBtnTripCap,
                Template = (ControlTemplate)FindResource("PillTemplate"),
                Background = palette.ErrorBadgeBg,
                Foreground = palette.ErrorBadgeFg,
                FontSize = 10.5,
                Padding = new Thickness(8, 5, 8, 5),
                Cursor = System.Windows.Input.Cursors.Hand,
            };
            btnTrip.Click += (_, _) => TripWorkflowCapability(wsInfo, node);
            Grid.SetColumn(btnTrip, 1);
            actions.Children.Add(btnTrip);
            panel.Children.Add(actions);
        }
        else if (node.Status == WorkflowNodeStatus.Verifying)
        {
            var recCritic = workflowEngine.RecommendAccountForNode(wsInfo.Id, node.NodeId, forCritic: true);
            var criticName = ResolveAccountDisplayName(recCritic.AccountId, wsInfo);
            var actions = new Grid { Margin = new Thickness(0, 6, 0, 0) };
            actions.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            actions.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var btnCritic = new Button
            {
                Content = Strings.F(nameof(Strings.WfBtnDispatchCriticFmt), criticName),
                Template = (ControlTemplate)FindResource("PillTemplate"),
                Background = ReviewPillBrush,
                Foreground = Brushes.White,
                FontSize = 11,
                FontWeight = FontWeights.Bold,
                Padding = new Thickness(8, 5, 8, 5),
                Margin = new Thickness(0, 0, 4, 0),
                Cursor = System.Windows.Input.Cursors.Hand,
                ToolTip = recCritic.Reason,
            };
            btnCritic.Click += async (_, _) => await DispatchCriticAsync(wsInfo.Id, node.NodeId, recCritic.AccountId);
            Grid.SetColumn(btnCritic, 0);
            actions.Children.Add(btnCritic);

            var btnVerdict = new Button
            {
                Content = Strings.WfBtnSubmitCritic,
                Template = (ControlTemplate)FindResource("PillTemplate"),
                Background = DonePillBrush,
                Foreground = Brushes.White,
                FontSize = 10.5,
                FontWeight = FontWeights.Bold,
                Padding = new Thickness(8, 5, 8, 5),
                Cursor = System.Windows.Input.Cursors.Hand,
            };
            btnVerdict.Click += async (_, _) => await SubmitCriticVerdictAsync(wsInfo, node);
            Grid.SetColumn(btnVerdict, 1);
            actions.Children.Add(btnVerdict);
            panel.Children.Add(actions);
        }

        card.Child = panel;
        return card;
    }

    private Brush StatusBadgeBrush(string status) => status switch
    {
        WorkflowNodeStatus.Ready => RunningPillBrush,
        WorkflowNodeStatus.Running => RunningPillBrush,
        WorkflowNodeStatus.Verifying => ReviewPillBrush,
        WorkflowNodeStatus.Rework => ReviewAmberBrush,
        WorkflowNodeStatus.Committed => DonePillBrush,
        WorkflowNodeStatus.Failed => palette.ErrorBadgeFg,
        _ => EvictedPillBrush,
    };

    private string ResolveAccountDisplayName(long accountId, SharedWorkspaceInfo wsInfo)
    {
        var live = store.FindById(accountId)?.Name;
        if (!string.IsNullOrWhiteSpace(live)) return live;
        for (var i = 0; i < wsInfo.BoundAccountIds.Count; i++)
        {
            if (wsInfo.BoundAccountIds[i] == accountId && i < wsInfo.BoundAccountNames.Count)
                return wsInfo.BoundAccountNames[i];
        }
        return "Muse " + accountId;
    }

    private void OnWfSetupClick(object sender, RoutedEventArgs e)
    {
        var wsId = sharedSpace.GetActiveWorkspaceId();
        if (string.IsNullOrEmpty(wsId))
        {
            Toast(Strings.ToastSharedNeedProjectFirst);
            return;
        }
        var wsInfo = sharedSpace.GetWorkspaceInfo(wsId);
        if (wsInfo == null) return;
        var existing = workflowEngine.GetWorkflow(wsId);
        var setup = PromptWorkflowSetup(wsInfo, existing);
        if (setup == null) return;

        try
        {
            workflowEngine.InitWorkflow(wsId, setup.Value.Goal, setup.Value.PlannerId, setup.Value.Capabilities);
            showingWorkflowSubTab = true;
            RenderSharedSpace();
            Toast(Strings.ToastWfInitialized);
        }
        catch (Exception ex)
        {
            Toast(Strings.F(nameof(Strings.ToastWfErrorFmt), ex.Message));
        }
    }

    private async void OnWfDispatchPlannerClick(object sender, RoutedEventArgs e)
    {
        var wsId = sharedSpace.GetActiveWorkspaceId();
        if (string.IsNullOrEmpty(wsId)) return;
        try
        {
            var state = workflowEngine.GetWorkflow(wsId);
            if (state == null) return;
            var prompt = workflowEngine.BuildPlannerPrompt(wsId, Strings.IsChinese);
            await SwitchAndDeliverPromptAsync(state.PlannerAccountId, prompt, null);
            Toast(Strings.ToastWfPlannerDispatched);
        }
        catch (Exception ex)
        {
            Toast(Strings.F(nameof(Strings.ToastWfErrorFmt), ex.Message));
        }
    }

    private async void OnWfDispatchReplanClick(object sender, RoutedEventArgs e)
    {
        var wsId = sharedSpace.GetActiveWorkspaceId();
        if (string.IsNullOrEmpty(wsId)) return;
        try
        {
            var state = workflowEngine.GetWorkflow(wsId);
            if (state == null) return;
            var prompt = workflowEngine.BuildReplanPrompt(wsId, state.PendingReplanReason, Strings.IsChinese);
            await SwitchAndDeliverPromptAsync(state.PlannerAccountId, prompt, null);
            Toast(Strings.ToastWfPlannerDispatched);
        }
        catch (Exception ex)
        {
            Toast(Strings.F(nameof(Strings.ToastWfErrorFmt), ex.Message));
        }
    }

    private async void OnWfImportDagClick(object sender, RoutedEventArgs e)
    {
        var wsId = sharedSpace.GetActiveWorkspaceId();
        if (string.IsNullOrEmpty(wsId)) return;
        try
        {
            var state = workflowEngine.GetWorkflow(wsId);
            if (state == null) return;
            var raw = await CaptureJsonSourceFromPageOrClipboardAsync();
            if (string.IsNullOrWhiteSpace(raw))
            {
                Toast(Strings.ToastWfNoJsonFound);
                return;
            }
            if (!string.IsNullOrWhiteSpace(state.PendingReplanReason) && state.Nodes.Any(n => n.Status == WorkflowNodeStatus.Committed))
            {
                var patched = workflowEngine.HotPatchSubDag(wsId, raw);
                RenderSharedSpace();
                Toast(Strings.F(nameof(Strings.ToastWfSubDagPatchedFmt), patched.GraphVersion));
            }
            else
            {
                var compiled = workflowEngine.CompileDagFromJson(wsId, raw);
                var readyCount = compiled.Nodes.Count(n => n.Status == WorkflowNodeStatus.Ready);
                RenderSharedSpace();
                Toast(Strings.F(nameof(Strings.ToastWfDagCompiledFmt), compiled.Nodes.Count, readyCount));
            }
        }
        catch (Exception ex)
        {
            Toast(Strings.F(nameof(Strings.ToastWfErrorFmt), ex.Message));
        }
    }

    private async Task DispatchWorkflowNodeAsync(string wsId, string nodeId, long targetAccountId)
    {
        try
        {
            var pkg = await Task.Run(() => workflowEngine.ClaimAndBuildDispatch(wsId, nodeId, targetAccountId, Strings.IsChinese));
            var feedResult = await SwitchAndDeliverPromptAsync(targetAccountId, pkg.Prompt, pkg.Attachment);
            RenderSharedSpace();
            var acctName = store.FindById(targetAccountId)?.Name ?? ("Muse " + targetAccountId);
            if (pkg.Attachment != null && feedResult == SharedFeedMode.ArmedChooserIntercept)
                Toast(Strings.F(nameof(Strings.ToastWfDispatchedArmedFmt), nodeId, acctName));
            else
                Toast(Strings.F(nameof(Strings.ToastWfDispatchedFmt), nodeId, acctName));
        }
        catch (Exception ex)
        {
            Toast(Strings.F(nameof(Strings.ToastWfErrorFmt), ex.Message));
        }
    }

    private async Task DispatchCriticAsync(string wsId, string nodeId, long criticAccountId)
    {
        try
        {
            var pkg = await Task.Run(() => workflowEngine.BuildCriticDispatch(wsId, nodeId, criticAccountId, Strings.IsChinese));
            var feedResult = await SwitchAndDeliverPromptAsync(criticAccountId, pkg.Prompt, pkg.Attachment);
            RenderSharedSpace();
            var acctName = store.FindById(criticAccountId)?.Name ?? ("Muse " + criticAccountId);
            if (pkg.Attachment != null && feedResult == SharedFeedMode.ArmedChooserIntercept)
                Toast(Strings.F(nameof(Strings.ToastWfDispatchedArmedFmt), nodeId, acctName));
            else
                Toast(Strings.F(nameof(Strings.ToastWfDispatchedFmt), nodeId, acctName));
        }
        catch (Exception ex)
        {
            Toast(Strings.F(nameof(Strings.ToastWfErrorFmt), ex.Message));
        }
    }

    private async Task SubmitWorkflowNodeAsync(SharedWorkspaceInfo wsInfo, WorkflowNode node)
    {
        try
        {
            var workerId = node.AssignedAccountId > 0 ? node.AssignedAccountId : store.GetCurrentId();
            var raw = await CaptureJsonSourceFromPageOrClipboardAsync();
            if (string.IsNullOrWhiteSpace(raw))
            {
                Toast(Strings.ToastWfNoJsonFound);
                return;
            }
            var workerName = ResolveAccountDisplayName(workerId, wsInfo);
            var result = workflowEngine.SubmitNodeOutput(wsInfo.Id, node.NodeId, raw, workerId, workerName, null, Strings.IsChinese);
            RenderSharedSpace();
            if (!result.Passed)
            {
                try { Clipboard.SetText(result.CorrectionPrompt); } catch { }
                if (sessions.Current is { IsDisposed: false } host && host.AccountId == workerId)
                    await host.InjectPromptTextAsync(result.CorrectionPrompt, autoSend: false);
                Toast(Strings.F(nameof(Strings.ToastWfL1FailedFmt), node.NodeId, string.Join("; ", result.Errors)));
                return;
            }
            if (result.NewStatus == WorkflowNodeStatus.Verifying)
            {
                Toast(Strings.F(nameof(Strings.ToastWfL1VerifyingFmt), node.NodeId));
            }
            else
            {
                var unlocked = result.UnlockedNodeIds.Count > 0 ? string.Join(", ", result.UnlockedNodeIds) : "-";
                Toast(Strings.F(nameof(Strings.ToastWfL1PassedFmt), node.NodeId, unlocked));
            }
        }
        catch (Exception ex)
        {
            Toast(Strings.F(nameof(Strings.ToastWfErrorFmt), ex.Message));
        }
    }

    private async Task SubmitCriticVerdictAsync(SharedWorkspaceInfo wsInfo, WorkflowNode node)
    {
        try
        {
            var raw = await CaptureJsonSourceFromPageOrClipboardAsync();
            if (string.IsNullOrWhiteSpace(raw))
            {
                Toast(Strings.ToastWfNoJsonFound);
                return;
            }
            var res = workflowEngine.SubmitCriticVerdict(wsInfo.Id, node.NodeId, raw, Strings.IsChinese);
            RenderSharedSpace();
            if (res.Verdict == "PASS")
            {
                var unlocked = res.UnlockedNodeIds.Count > 0 ? string.Join(", ", res.UnlockedNodeIds) : "-";
                Toast(Strings.F(nameof(Strings.ToastWfCriticPassFmt), node.NodeId, unlocked));
            }
            else if (res.Verdict == "REWORK")
            {
                Toast(Strings.F(nameof(Strings.ToastWfCriticReworkFmt), node.NodeId, string.Join("; ", res.Issues)));
            }
            else
            {
                try { Clipboard.SetText(res.ReplanPrompt); } catch { }
                Toast(Strings.F(nameof(Strings.ToastWfCriticReplanFmt), node.NodeId));
            }
        }
        catch (Exception ex)
        {
            Toast(Strings.F(nameof(Strings.ToastWfErrorFmt), ex.Message));
        }
    }

    private void TripWorkflowCapability(SharedWorkspaceInfo wsInfo, WorkflowNode node)
    {
        try
        {
            var acctId = node.AssignedAccountId > 0 ? node.AssignedAccountId : store.GetCurrentId();
            var res = workflowEngine.TripCapabilityCircuitBreaker(wsInfo.Id, node.NodeId, acctId);
            RenderSharedSpace();
            Toast(res.Message);
        }
        catch (Exception ex)
        {
            Toast(Strings.F(nameof(Strings.ToastWfErrorFmt), ex.Message));
        }
    }

    private async Task<SharedFeedMode?> SwitchAndDeliverPromptAsync(long accountId, string prompt, SharedFeedPayload? attachment)
    {
        try { Clipboard.SetText(prompt); } catch { }
        if (store.GetCurrentId() != accountId)
            await SwitchTo(accountId, animate: false);

        var host = sessions.Current;
        if (host == null || host.IsDisposed || host.AccountId != accountId) return null;

        SharedFeedMode? feedMode = null;
        if (attachment != null)
        {
            var feedRes = await host.FeedFilesAsync(new[] { attachment.FilePath });
            feedMode = feedRes.Mode;
        }
        // 仅当不需要手动点 "+" 传附件时才允许 autoSend，防止附件还没挂上就把消息发出
        var allowAutoSend = workflowAutoSend && (attachment == null || feedMode == SharedFeedMode.DirectInjected);
        await host.InjectPromptTextAsync(prompt, autoSend: allowAutoSend);
        return feedMode;
    }

    private async Task<string> CaptureJsonSourceFromPageOrClipboardAsync()
    {
        if (sessions.Current is { IsDisposed: false, Loaded: true } host)
        {
            var pageText = await host.ExtractLatestAssistantTextAsync();
            if (WorkflowEngine.ExtractJsonObject(pageText) != null) return pageText;
        }
        try
        {
            if (Clipboard.ContainsText())
            {
                var clip = Clipboard.GetText();
                if (WorkflowEngine.ExtractJsonObject(clip) != null) return clip;
            }
        }
        catch { }
        return "";
    }

    private long PromptPickBoundAccount(SharedWorkspaceInfo wsInfo, long excludeAccountId)
    {
        var win = new Window
        {
            Title = Strings.WfPickAccountTitle,
            Width = 340,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
            Background = palette.DrawerBg,
            Owner = this,
        };
        var panel = new StackPanel { Margin = new Thickness(16) };
        long chosen = 0;
        foreach (var id in wsInfo.BoundAccountIds)
        {
            if (id == excludeAccountId) continue;
            var btn = new Button
            {
                Content = ResolveAccountDisplayName(id, wsInfo),
                Template = (ControlTemplate)FindResource("PillTemplate"),
                Background = palette.CardBg,
                Foreground = palette.Foreground,
                FontSize = 12.5,
                Padding = new Thickness(10, 8, 10, 8),
                Margin = new Thickness(0, 0, 0, 6),
                Cursor = System.Windows.Input.Cursors.Hand,
            };
            var captured = id;
            btn.Click += (_, _) => { chosen = captured; win.Close(); };
            panel.Children.Add(btn);
        }
        win.Content = panel;
        win.ShowDialog();
        return chosen;
    }

    private (string Goal, long PlannerId, Dictionary<long, IReadOnlyCollection<string>> Capabilities)? PromptWorkflowSetup(
        SharedWorkspaceInfo wsInfo, WorkflowState? existing)
    {
        var win = new Window
        {
            Title = Strings.WfSetupTitle,
            Width = 460,
            SizeToContent = SizeToContent.Height,
            MaxHeight = 640,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
            Background = palette.DrawerBg,
            Owner = this,
        };
        var scroller = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var panel = new StackPanel { Margin = new Thickness(18) };

        panel.Children.Add(new TextBlock
        {
            Text = Strings.WfGoalLabel,
            Foreground = palette.Foreground,
            FontSize = 12.5,
            FontWeight = FontWeights.Bold,
            Margin = new Thickness(0, 0, 0, 5),
        });
        var goalBox = new TextBox
        {
            Text = existing?.Goal ?? "",
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            Height = 72,
            Background = palette.InputBg,
            Foreground = palette.Foreground,
            CaretBrush = palette.Foreground,
            BorderBrush = palette.BorderBrush,
            Padding = new Thickness(8, 6, 8, 6),
            ToolTip = Strings.WfGoalHint,
        };
        panel.Children.Add(goalBox);

        panel.Children.Add(new TextBlock
        {
            Text = Strings.WfPlannerPickLabel,
            Foreground = palette.Foreground,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 12, 0, 5),
        });
        var plannerCombo = new ComboBox { Height = 30, FontSize = 12 };
        var selectedPlannerIdx = 0;
        for (var i = 0; i < wsInfo.BoundAccountIds.Count; i++)
        {
            var id = wsInfo.BoundAccountIds[i];
            plannerCombo.Items.Add(new ComboBoxItem { Content = ResolveAccountDisplayName(id, wsInfo), Tag = id });
            if (existing != null && existing.PlannerAccountId == id) selectedPlannerIdx = i;
        }
        if (plannerCombo.Items.Count > 0) plannerCombo.SelectedIndex = selectedPlannerIdx;
        panel.Children.Add(plannerCombo);

        panel.Children.Add(new TextBlock
        {
            Text = Strings.WfCapsLabel,
            Foreground = palette.Foreground,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 12, 0, 6),
        });

        var capControls = new Dictionary<long, List<(string Cap, CheckBox Box)>>();
        foreach (var id in wsInfo.BoundAccountIds)
        {
            var card = new Border
            {
                Background = palette.CardBg,
                BorderBrush = palette.BorderBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(10, 7, 10, 7),
                Margin = new Thickness(0, 0, 0, 6),
            };
            var sp = new StackPanel();
            sp.Children.Add(new TextBlock
            {
                Text = ResolveAccountDisplayName(id, wsInfo),
                Foreground = palette.Foreground,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 0, 0, 4),
            });
            var existingCaps = existing?.AccountProfiles.FirstOrDefault(p => p.AccountId == id)?.Capabilities
                ?? new List<string> { "research", "browser", "writing", "code" };
            var wrap = new WrapPanel();
            var list = new List<(string Cap, CheckBox Box)>();
            foreach (var cap in WorkflowEngine.KnownCapabilities)
            {
                var cb = new CheckBox
                {
                    Content = cap,
                    Foreground = palette.SecondaryText,
                    FontSize = 11,
                    Margin = new Thickness(0, 2, 10, 2),
                    IsChecked = existingCaps.Contains(cap, StringComparer.OrdinalIgnoreCase),
                };
                list.Add((cap, cb));
                wrap.Children.Add(cb);
            }
            capControls[id] = list;
            sp.Children.Add(wrap);
            card.Child = sp;
            panel.Children.Add(card);
        }

        (string Goal, long PlannerId, Dictionary<long, IReadOnlyCollection<string>> Capabilities)? result = null;
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 10, 0, 0),
        };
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
        var btnOk = new Button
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
            var g = goalBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(g)) return;
            var plannerId = plannerCombo.SelectedItem is ComboBoxItem ci && ci.Tag is long pid ? pid : wsInfo.BoundAccountIds[0];
            var caps = new Dictionary<long, IReadOnlyCollection<string>>();
            foreach (var kv in capControls)
            {
                var picked = kv.Value.Where(x => x.Box.IsChecked == true).Select(x => x.Cap).ToList();
                if (picked.Count == 0) picked.Add("writing");
                caps[kv.Key] = picked;
            }
            result = (g, plannerId, caps);
            win.Close();
        };
        row.Children.Add(btnCancel);
        row.Children.Add(btnOk);
        panel.Children.Add(row);

        scroller.Content = panel;
        win.Content = scroller;
        win.Loaded += (_, _) => goalBox.Focus();
        win.ShowDialog();
        return result;
    }
}
