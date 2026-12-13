using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using MuseLauncher.Core;

namespace MuseLauncher;

public partial class MainWindow
{
    private SharedSpaceStore sharedSpace = null!;
    private bool sharedSpaceEnabled = false;
    private bool sharedAutoArchiveEnabled;
    private bool showingSharedTab;
    private bool sharedListDirty = true;
    private bool suppressWorkspaceComboEvents;
    private readonly HashSet<string> selectedSharedItemIds = new(StringComparer.Ordinal);

    private void InitSharedSpace(string? sharedRoot)
    {
        sharedSpace = new SharedSpaceStore(sharedRoot ?? SharedSpaceStore.DefaultRootDirectory);
        InitWorkflowEngine();
        sharedSpaceEnabled = store.IsSharedSpaceEnabled();
        sharedAutoArchiveEnabled = store.IsSharedSpaceAutoArchive();
    }

    private void ApplySharedSpaceLanguage()
    {
        BtnRailShared.ToolTip = Strings.CdOpenSharedSpace;
        BtnSharedNewWs.Content = Strings.SharedBtnNewWs;
        BtnSharedImportWs.Content = Strings.SharedBtnImportWs;
        BtnSharedExportWs.Content = Strings.SharedBtnExportWs;
        BtnSharedDeleteWs.Content = Strings.SharedBtnDeleteWs;
        BtnSharedClearWs.Content = Strings.SharedBtnClearWs;
        BtnSharedAddClipboard.Content = Strings.SharedBtnClipboard;
        BtnSharedAddFiles.Content = Strings.SharedBtnAddFiles;
        BtnSharedSelectAll.Content = Strings.SharedBtnSelectAll;
        BtnSharedOpenFolder.Content = Strings.SharedBtnOpenFolder;
        SharedBoundBanner.ToolTip = Strings.SharedBoundTooltip;
        SharedFeedHint.Text = Strings.SharedFeedHint;
        ApplyWorkflowLanguage();
    }

    private void ApplySharedSpaceTheme()
    {
        IconRailShared.Foreground = palette.SecondaryText;
        SharedSpaceSummary.Foreground = palette.MutedText;
        SharedSpaceEmpty.Foreground = palette.MutedText;
        SharedFeedHint.Foreground = palette.MutedText;
        SharedBoundBanner.Background = palette.CardBg;
        SharedBoundBanner.BorderBrush = palette.BorderBrush;
        SharedBoundAccountsText.Foreground = palette.SecondaryText;
        foreach (var btn in new[]
        {
            BtnSharedNewWs, BtnSharedImportWs, BtnSharedExportWs, BtnSharedClearWs,
            BtnSharedSelectAll, BtnSharedOpenFolder
        })
        {
            btn.Background = palette.ButtonBg;
            btn.Foreground = palette.SecondaryText;
        }
        BtnSharedDeleteWs.Background = palette.ErrorBadgeBg;
        BtnSharedDeleteWs.Foreground = palette.ErrorBadgeFg;
        foreach (var btn in new[] { BtnSharedAddClipboard, BtnSharedAddFiles })
        {
            btn.Background = palette.CardBg;
            btn.Foreground = palette.Foreground;
        }
        BtnSharedFeed.Background = palette.Accent;
        BtnSharedFeed.Foreground = Brushes.White;
        RefreshSharedAutoArchiveVisual();
        ApplyWorkflowTheme();
    }

    private void RefreshSharedAutoArchiveVisual()
    {
        BtnSharedAutoArchive.Content = sharedAutoArchiveEnabled
            ? Strings.SharedAutoArchiveOn
            : Strings.SharedAutoArchiveOff;
        BtnSharedAutoArchive.Background = sharedAutoArchiveEnabled ? palette.Accent : palette.ButtonBg;
        BtnSharedAutoArchive.Foreground = sharedAutoArchiveEnabled ? Brushes.White : palette.SecondaryText;
    }

    private bool ToggleSharedSpace()
    {
        if (closing) return sharedSpaceEnabled;
        var next = !sharedSpaceEnabled;
        try { store.SetSharedSpaceEnabled(next); }
        catch (Exception ex) { ReportOperationFailure(Strings.ToastSharedSaveFailed, ex); return sharedSpaceEnabled; }

        sharedSpaceEnabled = next;
        if (!next && showingSharedTab) showingSharedTab = false;
        UpdateGlobalSettingsBadge();
        RenderDrawerTabsAndPanels();
        Toast(sharedSpaceEnabled ? Strings.ToastSharedEnabled : Strings.ToastSharedDisabled);
        return sharedSpaceEnabled;
    }

    private bool ToggleSharedAutoArchive()
    {
        if (closing) return sharedAutoArchiveEnabled;
        var next = !sharedAutoArchiveEnabled;
        try { store.SetSharedSpaceAutoArchive(next); }
        catch (Exception ex) { ReportOperationFailure(Strings.ToastSharedSaveFailed, ex); return sharedAutoArchiveEnabled; }

        sharedAutoArchiveEnabled = next;
        RefreshSharedAutoArchiveVisual();
        Toast(sharedAutoArchiveEnabled ? Strings.ToastSharedAutoArchiveOn : Strings.ToastSharedAutoArchiveOff);
        return sharedAutoArchiveEnabled;
    }

    private void OnRailSharedClick(object sender, RoutedEventArgs e)
    {
        if (!sharedSpaceEnabled) return;
        showingTaskTab = false;
        showingSharedTab = true;
        OpenDrawer();
        RenderDrawerTabsAndPanels();
    }

    private void OnTabSharedClick(object sender, RoutedEventArgs e)
    {
        if (!sharedSpaceEnabled) return;
        showingTaskTab = false;
        showingSharedTab = true;
        RenderDrawerTabsAndPanels();
    }

    private void OnSharedAutoArchiveToggleClick(object sender, RoutedEventArgs e) => ToggleSharedAutoArchive();

    private void OnAccountDownloadCompleted(AccountWebHost host, string filePath)
    {
        if (closing || !sharedAutoArchiveEnabled || string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return;
        try
        {
            var wsId = sharedSpace.GetActiveWorkspaceId();
            if (string.IsNullOrEmpty(wsId) || !sharedSpace.IsAccountBound(wsId, host.AccountId))
                return;
            var acctName = store.FindById(host.AccountId)?.Name ?? ("Muse " + host.AccountId);
            var added = sharedSpace.AddFile(wsId, filePath, host.AccountId, acctName);
            sharedListDirty = true;
            RenderSharedSpace();
            Toast(Strings.F(nameof(Strings.ToastSharedArchivedFmt), added.FileName));
        }
        catch (Exception ex)
        {
            Log.I("MuseSharedSpace", $"auto-archive failed id={host.AccountId} type={ex.GetType().Name}");
        }
    }

    private void OnAccountSharedFeedCompleted(AccountWebHost host, bool ok, string? error)
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (closing) return;
            if (ok) Toast(Strings.ToastSharedFeedArmedDone);
            else Toast(Strings.F(nameof(Strings.ToastSharedFeedFailedFmt), error ?? Strings.ErrorGeneric));
        }));
    }

    private void RenderDrawerTabsAndPanels()
    {
        if (DrawerTabBar == null) return;

        if (!taskBoardEnabled && showingTaskTab) showingTaskTab = false;
        if (!sharedSpaceEnabled && showingSharedTab) showingSharedTab = false;
        if (showingTaskTab && showingSharedTab) showingTaskTab = false;

        var showTabBar = taskBoardEnabled || sharedSpaceEnabled;
        DrawerTabBar.Visibility = showTabBar ? Visibility.Visible : Visibility.Collapsed;

        ColTabAccounts.Width = new GridLength(1, GridUnitType.Star);
        ColTabTasks.Width = taskBoardEnabled ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        ColTabShared.Width = sharedSpaceEnabled ? new GridLength(1, GridUnitType.Star) : new GridLength(0);

        BtnTabTasks.Visibility = taskBoardEnabled ? Visibility.Visible : Visibility.Collapsed;
        BtnTabTasks.Margin = sharedSpaceEnabled ? new Thickness(2, 0, 2, 0) : new Thickness(3, 0, 0, 0);
        BtnTabShared.Visibility = sharedSpaceEnabled ? Visibility.Visible : Visibility.Collapsed;

        var onAccounts = !showingTaskTab && !showingSharedTab;
        BtnTabAccounts.Background = onAccounts ? palette.Accent : palette.ButtonBg;
        BtnTabAccounts.Foreground = onAccounts ? Brushes.White : palette.SecondaryText;

        BtnTabTasks.Background = showingTaskTab ? palette.Accent : palette.ButtonBg;
        BtnTabTasks.Foreground = showingTaskTab ? Brushes.White : palette.SecondaryText;

        BtnTabShared.Background = showingSharedTab ? palette.Accent : palette.ButtonBg;
        BtnTabShared.Foreground = showingSharedTab ? Brushes.White : palette.SecondaryText;

        AccountListArea.Visibility = onAccounts ? Visibility.Visible : Visibility.Collapsed;
        TaskBoardPanel.Visibility = showingTaskTab ? Visibility.Visible : Visibility.Collapsed;
        SharedSpacePanel.Visibility = showingSharedTab ? Visibility.Visible : Visibility.Collapsed;

        RenderTaskBoardBody();
        RenderSharedSpace();
    }

    private string FormatBoundAccountsDisplay(SharedWorkspaceInfo info)
    {
        var names = new List<string>(info.BoundAccountIds.Count);
        for (var i = 0; i < info.BoundAccountIds.Count; i++)
        {
            var id = info.BoundAccountIds[i];
            var live = store.FindById(id)?.Name;
            if (!string.IsNullOrWhiteSpace(live)) names.Add(live);
            else if (i < info.BoundAccountNames.Count && !string.IsNullOrWhiteSpace(info.BoundAccountNames[i]))
                names.Add(info.BoundAccountNames[i]);
            else
                names.Add("Muse " + id);
        }
        return string.Join("、", names);
    }

    private void RenderSharedSpace()
    {
        if (RailSharedGrid == null || SharedItemList == null) return;
        if (!sharedSpaceEnabled)
        {
            RailSharedGrid.Visibility = Visibility.Collapsed;
            if (SharedItemList.Children.Count > 0) SharedItemList.Children.Clear();
            sharedListDirty = false;
            return;
        }

        RailSharedGrid.Visibility = Visibility.Visible;
        var workspaces = sharedSpace.ListWorkspaces();
        var activeId = sharedSpace.GetActiveWorkspaceId();

        if (workspaces.Count == 0 || string.IsNullOrEmpty(activeId))
        {
            selectedSharedItemIds.Clear();
            suppressWorkspaceComboEvents = true;
            try { SharedWorkspaceCombo.Items.Clear(); }
            finally { suppressWorkspaceComboEvents = false; }

            SharedWorkspaceCombo.Visibility = Visibility.Collapsed;
            SharedBoundBanner.Visibility = Visibility.Collapsed;
            SharedUnboundWarning.Visibility = Visibility.Collapsed;
            RailSharedBadge.Visibility = Visibility.Collapsed;
            BtnTabShared.Content = Strings.TabShared;
            SharedSpaceSummary.Text = Strings.F(nameof(Strings.SharedSummaryFmt), 0, "0 B");
            BtnSharedExportWs.IsEnabled = false;
            BtnSharedDeleteWs.IsEnabled = false;
            BtnSharedClearWs.IsEnabled = false;
            BtnSharedSelectAll.IsEnabled = false;
            BtnSharedOpenFolder.IsEnabled = false;
            BtnSharedAddClipboard.IsEnabled = false;
            BtnSharedAddFiles.IsEnabled = false;
            BtnSharedFeed.IsEnabled = false;
            BtnSharedFeed.Content = Strings.SharedBtnFeed;
            SharedSpaceEmpty.Text = Strings.SharedNoProjectsEmpty;
            SharedSpaceEmpty.Visibility = Visibility.Visible;
            SharedItemList.Children.Clear();
            RefreshSharedAutoArchiveVisual();
            RenderWorkflowSubView(null);
            sharedListDirty = false;
            return;
        }

        SharedWorkspaceCombo.Visibility = Visibility.Visible;
        var activeInfo = workspaces.FirstOrDefault(w => w.Id == activeId) ?? workspaces[0];
        var manifest = sharedSpace.GetManifest(activeInfo.Id);

        var curAccountId = store.GetCurrentId();
        var curAccountName = curAccountId > 0 ? (store.FindById(curAccountId)?.Name ?? ("Muse " + curAccountId)) : "";
        var curBound = curAccountId > 0 && sharedSpace.IsAccountBound(activeInfo.Id, curAccountId);

        SharedBoundBanner.Visibility = Visibility.Visible;
        SharedBoundAccountsText.Text = Strings.F(nameof(Strings.SharedBoundAccountsFmt), FormatBoundAccountsDisplay(activeInfo));
        if (curAccountId > 0 && !curBound)
        {
            SharedUnboundWarning.Visibility = Visibility.Visible;
            SharedUnboundWarningText.Text = Strings.F(nameof(Strings.SharedUnboundWarningFmt), curAccountName);
        }
        else
        {
            SharedUnboundWarning.Visibility = Visibility.Collapsed;
        }

        var count = manifest.Items.Count;
        if (count > 0)
        {
            RailSharedCount.Text = count > 99 ? "99+" : count.ToString(CultureInfo.InvariantCulture);
            RailSharedBadge.Background = palette.StatusLogged;
            RailSharedBadge.Visibility = Visibility.Visible;
            BtnTabShared.Content = Strings.F(nameof(Strings.TabSharedCountFmt), count);
        }
        else
        {
            RailSharedBadge.Visibility = Visibility.Collapsed;
            BtnTabShared.Content = Strings.TabShared;
        }

        var existingIds = manifest.Items.Select(i => i.Id).ToHashSet(StringComparer.Ordinal);
        selectedSharedItemIds.RemoveWhere(id => !existingIds.Contains(id));

        suppressWorkspaceComboEvents = true;
        try
        {
            SharedWorkspaceCombo.Items.Clear();
            var selectedIdx = 0;
            for (var i = 0; i < workspaces.Count; i++)
            {
                var w = workspaces[i];
                SharedWorkspaceCombo.Items.Add(new ComboBoxItem
                {
                    Content = $"{w.Name} ({w.ItemCount})",
                    Tag = w.Id,
                });
                if (w.Id == activeInfo.Id) selectedIdx = i;
            }
            if (SharedWorkspaceCombo.Items.Count > 0) SharedWorkspaceCombo.SelectedIndex = selectedIdx;
        }
        finally
        {
            suppressWorkspaceComboEvents = false;
        }

        SharedSpaceSummary.Text = Strings.F(nameof(Strings.SharedSummaryFmt), count, SharedSpaceStore.FormatByteSize(activeInfo.TotalBytes));
        BtnSharedExportWs.IsEnabled = true;
        BtnSharedDeleteWs.IsEnabled = true;
        BtnSharedClearWs.IsEnabled = count > 0;
        BtnSharedSelectAll.IsEnabled = count > 0;
        BtnSharedOpenFolder.IsEnabled = true;
        BtnSharedAddClipboard.IsEnabled = curBound;
        BtnSharedAddFiles.IsEnabled = curBound;
        BtnSharedFeed.IsEnabled = count > 0 && curBound;
        BtnSharedFeed.Content = selectedSharedItemIds.Count > 0
            ? Strings.F(nameof(Strings.SharedBtnFeedSelectedFmt), selectedSharedItemIds.Count)
            : Strings.SharedBtnFeed;
        SharedSpaceEmpty.Text = Strings.SharedEmpty;
        SharedSpaceEmpty.Visibility = count == 0 ? Visibility.Visible : Visibility.Collapsed;
        RefreshSharedAutoArchiveVisual();
        RenderWorkflowSubView(activeInfo);

        var visible = DrawerContent.Visibility == Visibility.Visible && showingSharedTab;
        if (!visible)
        {
            sharedListDirty = true;
            return;
        }
        sharedListDirty = false;

        SharedItemList.Children.Clear();
        foreach (var item in manifest.Items)
            SharedItemList.Children.Add(MakeSharedItemCard(activeInfo.Id, item));
    }

    private UIElement MakeSharedItemCard(string workspaceId, SharedArtifactItem item)
    {
        var isChecked = selectedSharedItemIds.Contains(item.Id);
        var card = new Border
        {
            Background = palette.CardBg,
            BorderBrush = isChecked ? palette.Accent : palette.BorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(8, 7, 8, 7),
            Margin = new Thickness(0, 0, 0, 6),
        };

        var root = new DockPanel { LastChildFill = true };

        var cb = new CheckBox
        {
            IsChecked = isChecked,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 7, 0),
        };
        cb.Checked += (_, _) =>
        {
            selectedSharedItemIds.Add(item.Id);
            RenderSharedSpace();
        };
        cb.Unchecked += (_, _) =>
        {
            selectedSharedItemIds.Remove(item.Id);
            RenderSharedSpace();
        };
        DockPanel.SetDock(cb, Dock.Left);
        root.Children.Add(cb);

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(4, 0, 0, 0),
        };
        var btnOpen = new Button
        {
            Content = "↗",
            Width = 22,
            Height = 22,
            FontSize = 11,
            Background = palette.ButtonBg,
            Foreground = palette.SecondaryText,
            Cursor = System.Windows.Input.Cursors.Hand,
            ToolTip = Strings.SharedItemOpenTooltip,
            Template = (ControlTemplate)FindResource("PillTemplate"),
            Padding = new Thickness(0),
            Margin = new Thickness(0, 0, 3, 0),
        };
        btnOpen.Click += (_, _) => OpenSharedArtifact(workspaceId, item.Id);

        var btnDel = new Button
        {
            Content = "×",
            Width = 22,
            Height = 22,
            FontSize = 12,
            Background = palette.ButtonBg,
            Foreground = palette.SecondaryText,
            Cursor = System.Windows.Input.Cursors.Hand,
            ToolTip = Strings.SharedItemRemoveTooltip,
            Template = (ControlTemplate)FindResource("PillTemplate"),
            Padding = new Thickness(0),
        };
        btnDel.Click += (_, _) =>
        {
            selectedSharedItemIds.Remove(item.Id);
            sharedSpace.RemoveItem(workspaceId, item.Id);
            RenderSharedSpace();
        };
        actions.Children.Add(btnOpen);
        actions.Children.Add(btnDel);
        DockPanel.SetDock(actions, Dock.Right);
        root.Children.Add(actions);

        var body = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var titleRow = new DockPanel { LastChildFill = true };
        var badge = new Border
        {
            Background = KindBadgeBrush(item.Kind),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(4, 1, 4, 1),
            Margin = new Thickness(0, 0, 5, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        badge.Child = new TextBlock
        {
            Text = item.Kind.ToUpperInvariant(),
            FontSize = 8.5,
            FontWeight = FontWeights.Bold,
            Foreground = Brushes.White,
        };
        DockPanel.SetDock(badge, Dock.Left);
        titleRow.Children.Add(badge);

        titleRow.Children.Add(new TextBlock
        {
            Text = item.FileName,
            Foreground = palette.Foreground,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = item.FileName,
        });
        body.Children.Add(titleRow);

        var fromLabel = string.IsNullOrWhiteSpace(item.SourceAccountName)
            ? Strings.SharedFromLocal
            : item.SourceAccountName;
        var metaText = $"{fromLabel} · {SharedSpaceStore.FormatByteSize(item.SizeBytes)}";
        body.Children.Add(new TextBlock
        {
            Text = metaText,
            Foreground = palette.MutedText,
            FontSize = 10.5,
            Margin = new Thickness(0, 2, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
        });

        if (!string.IsNullOrWhiteSpace(item.Summary))
        {
            body.Children.Add(new TextBlock
            {
                Text = item.Summary,
                Foreground = palette.SecondaryText,
                FontSize = 10.5,
                Margin = new Thickness(0, 2, 0, 0),
                TextTrimming = TextTrimming.CharacterEllipsis,
                ToolTip = item.Summary,
            });
        }

        root.Children.Add(body);
        card.Child = root;
        return card;
    }

    private SolidColorBrush KindBadgeBrush(string kind) => kind switch
    {
        "image" => DonePillBrush,
        "json" => ReviewPillBrush,
        "code" => RunningPillBrush,
        "note" => RunningPillBrush,
        "video" => ReviewAmberBrush,
        _ => EvictedPillBrush,
    };

    private void OnSharedWorkspaceSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (suppressWorkspaceComboEvents || SharedWorkspaceCombo.SelectedItem is not ComboBoxItem item) return;
        if (item.Tag is not string id || string.IsNullOrWhiteSpace(id)) return;
        try
        {
            sharedSpace.SetActiveWorkspace(id);
            selectedSharedItemIds.Clear();
            RenderSharedSpace();
        }
        catch (Exception ex)
        {
            Toast(Strings.F(nameof(Strings.ToastSharedOpFailedFmt), ex.Message));
        }
    }

    private void OnSharedNewWorkspaceClick(object sender, RoutedEventArgs e)
    {
        var accounts = store.All();
        if (accounts.Count == 0)
        {
            Toast(Strings.ToastSharedNeedAccountFirst);
            return;
        }
        var picked = PromptProjectWithBoundAccounts(
            Strings.SharedPickAccountsTitle,
            Strings.SharedNewWsPromptDefault,
            accounts);
        if (picked == null) return;

        try
        {
            var nameMap = accounts.ToDictionary(a => a.Id, a => a.Name);
            var created = sharedSpace.CreateWorkspace(picked.Value.Name, picked.Value.AccountIds, nameMap);
            selectedSharedItemIds.Clear();
            RenderSharedSpace();
            Toast(Strings.F(nameof(Strings.ToastSharedWsCreatedFmt), created.Name));
        }
        catch (Exception ex)
        {
            Toast(Strings.F(nameof(Strings.ToastSharedOpFailedFmt), ex.Message));
        }
    }

    private void OnSharedDeleteWorkspaceClick(object sender, RoutedEventArgs e)
    {
        var wsId = sharedSpace.GetActiveWorkspaceId();
        if (string.IsNullOrEmpty(wsId)) return;
        var manifest = sharedSpace.GetManifest(wsId);

        var res = MessageBox.Show(
            Strings.F(nameof(Strings.SharedDeleteConfirmMsgFmt), manifest.WorkspaceName),
            Strings.SharedDeleteConfirmTitle,
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);
        if (res != MessageBoxResult.Yes) return;

        try
        {
            var name = manifest.WorkspaceName;
            sharedSpace.DeleteWorkspace(wsId);
            selectedSharedItemIds.Clear();
            RenderSharedSpace();
            Toast(Strings.F(nameof(Strings.ToastSharedWsDeletedFmt), name));
        }
        catch (Exception ex)
        {
            Toast(Strings.F(nameof(Strings.ToastSharedOpFailedFmt), ex.Message));
        }
    }

    private void OnSharedClearWorkspaceClick(object sender, RoutedEventArgs e)
    {
        var wsId = sharedSpace.GetActiveWorkspaceId();
        if (string.IsNullOrEmpty(wsId)) return;
        var manifest = sharedSpace.GetManifest(wsId);
        if (manifest.Items.Count == 0) return;

        var res = MessageBox.Show(
            Strings.F(nameof(Strings.SharedClearConfirmMsgFmt), manifest.WorkspaceName),
            Strings.SharedClearConfirmTitle,
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);
        if (res != MessageBoxResult.Yes) return;

        try
        {
            sharedSpace.ClearWorkspace(wsId);
            selectedSharedItemIds.Clear();
            RenderSharedSpace();
            Toast(Strings.ToastSharedWsCleared);
        }
        catch (Exception ex)
        {
            Toast(Strings.F(nameof(Strings.ToastSharedOpFailedFmt), ex.Message));
        }
    }

    private bool TryResolveBoundCurrentAccount(out string wsId, out long accountId, out string accountName)
    {
        wsId = sharedSpace.GetActiveWorkspaceId() ?? "";
        accountId = store.GetCurrentId();
        accountName = accountId > 0 ? (store.FindById(accountId)?.Name ?? ("Muse " + accountId)) : "";
        if (string.IsNullOrEmpty(wsId))
        {
            Toast(Strings.ToastSharedNeedProjectFirst);
            return false;
        }
        if (accountId <= 0)
        {
            Toast(Strings.ToastSharedNoActiveAccount);
            return false;
        }
        if (!sharedSpace.IsAccountBound(wsId, accountId))
        {
            var wsName = sharedSpace.GetManifest(wsId).WorkspaceName;
            Toast(Strings.F(nameof(Strings.ToastSharedAccountNotBoundFmt), wsName));
            return false;
        }
        return true;
    }

    private void OnSharedAddClipboardClick(object sender, RoutedEventArgs e)
    {
        if (!TryResolveBoundCurrentAccount(out var wsId, out var curId, out var curName)) return;
        try
        {
            if (!Clipboard.ContainsText())
            {
                Toast(Strings.ToastSharedClipboardEmpty);
                return;
            }
            var text = Clipboard.GetText();
            if (string.IsNullOrWhiteSpace(text))
            {
                Toast(Strings.ToastSharedClipboardEmpty);
                return;
            }
            var saved = sharedSpace.AddNoteText(wsId, text, curId, null, curName);
            RenderSharedSpace();
            Toast(Strings.F(nameof(Strings.ToastSharedNoteSavedFmt), saved.FileName));
        }
        catch (Exception ex)
        {
            Toast(Strings.F(nameof(Strings.ToastSharedOpFailedFmt), ex.Message));
        }
    }

    private void OnSharedAddFilesClick(object sender, RoutedEventArgs e)
    {
        if (!TryResolveBoundCurrentAccount(out var wsId, out var curId, out var curName)) return;
        var dialog = new OpenFileDialog
        {
            Title = Strings.SharedDialogAddFilesTitle,
            Multiselect = true,
            CheckFileExists = true,
        };
        if (dialog.ShowDialog(this) != true || dialog.FileNames.Length == 0) return;

        try
        {
            var added = 0;
            foreach (var file in dialog.FileNames)
            {
                sharedSpace.AddFile(wsId, file, curId, curName);
                added++;
            }
            RenderSharedSpace();
            Toast(Strings.F(nameof(Strings.ToastSharedFilesAddedFmt), added));
        }
        catch (Exception ex)
        {
            Toast(Strings.F(nameof(Strings.ToastSharedOpFailedFmt), ex.Message));
        }
    }

    private void OnSharedSelectAllClick(object sender, RoutedEventArgs e)
    {
        var wsId = sharedSpace.GetActiveWorkspaceId();
        if (string.IsNullOrEmpty(wsId)) return;
        var items = sharedSpace.GetManifest(wsId).Items;
        if (items.Count == 0) return;
        if (selectedSharedItemIds.Count == items.Count)
            selectedSharedItemIds.Clear();
        else
            foreach (var item in items) selectedSharedItemIds.Add(item.Id);
        RenderSharedSpace();
    }

    private void OnSharedOpenFolderClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var wsId = sharedSpace.GetActiveWorkspaceId();
            if (string.IsNullOrEmpty(wsId)) return;
            var dir = Path.Combine(sharedSpace.RootDirectory, "workspaces", wsId, "files");
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo { FileName = dir, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Toast(Strings.F(nameof(Strings.ToastSharedOpFailedFmt), ex.Message));
        }
    }

    private void OpenSharedArtifact(string workspaceId, string itemId)
    {
        try
        {
            var path = sharedSpace.GetArtifactFilePath(workspaceId, itemId);
            if (string.IsNullOrEmpty(path)) return;
            Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Toast(Strings.F(nameof(Strings.ToastSharedOpFailedFmt), ex.Message));
        }
    }

    private void OnSharedExportClick(object sender, RoutedEventArgs e)
    {
        var wsId = sharedSpace.GetActiveWorkspaceId();
        if (string.IsNullOrEmpty(wsId)) return;
        var manifest = sharedSpace.GetManifest(wsId);
        var defaultName = SharedSpaceStore.SanitizeDisplayFileName(manifest.WorkspaceName, "workspace") + ".musespace.zip";
        var dialog = new SaveFileDialog
        {
            Title = Strings.SharedDialogExportTitle,
            Filter = Strings.SharedDialogArchiveFilter,
            FileName = defaultName,
            DefaultExt = ".zip",
        };
        if (dialog.ShowDialog(this) != true || string.IsNullOrWhiteSpace(dialog.FileName)) return;

        try
        {
            sharedSpace.ExportWorkspaceArchive(wsId, dialog.FileName);
            Toast(Strings.F(nameof(Strings.ToastSharedExportedFmt), Path.GetFileName(dialog.FileName)));
        }
        catch (Exception ex)
        {
            Toast(Strings.F(nameof(Strings.ToastSharedOpFailedFmt), ex.Message));
        }
    }

    private void OnSharedImportClick(object sender, RoutedEventArgs e)
    {
        var accounts = store.All();
        if (accounts.Count == 0)
        {
            Toast(Strings.ToastSharedNeedAccountFirst);
            return;
        }
        var dialog = new OpenFileDialog
        {
            Title = Strings.SharedDialogImportTitle,
            Filter = Strings.SharedDialogArchiveFilter,
            CheckFileExists = true,
        };
        if (dialog.ShowDialog(this) != true || string.IsNullOrWhiteSpace(dialog.FileName)) return;

        var defaultName = Path.GetFileNameWithoutExtension(dialog.FileName);
        if (defaultName.EndsWith(".musespace", StringComparison.OrdinalIgnoreCase))
            defaultName = defaultName[..^".musespace".Length];

        var picked = PromptProjectWithBoundAccounts(
            Strings.SharedImportBindTitle,
            defaultName,
            accounts);
        if (picked == null) return;

        try
        {
            var nameMap = accounts.ToDictionary(a => a.Id, a => a.Name);
            var imported = sharedSpace.ImportWorkspaceArchive(
                dialog.FileName, picked.Value.AccountIds, nameMap, picked.Value.Name);
            selectedSharedItemIds.Clear();
            RenderSharedSpace();
            Toast(Strings.F(nameof(Strings.ToastSharedImportedFmt), imported.Name, imported.ItemCount));
        }
        catch (Exception ex)
        {
            Toast(Strings.F(nameof(Strings.ToastSharedOpFailedFmt), ex.Message));
        }
    }

    private async void OnSharedFeedClick(object sender, RoutedEventArgs e)
    {
        if (closing) return;
        if (!TryResolveBoundCurrentAccount(out var wsId, out var curId, out _)) return;

        var host = sessions.Current;
        if (host == null || host.IsDisposed || !host.Loaded || host.AccountId != curId)
        {
            Toast(Strings.ToastSharedNoActiveAccount);
            return;
        }

        var manifest = sharedSpace.GetManifest(wsId);
        if (manifest.Items.Count == 0)
        {
            Toast(Strings.ToastSharedNoItems);
            return;
        }

        try
        {
            var picked = selectedSharedItemIds.Count > 0 ? selectedSharedItemIds.ToArray() : null;
            var payload = await Task.Run(() => sharedSpace.PrepareFeedPayload(wsId, curId, picked, Strings.IsChinese));
            try { Clipboard.SetText(payload.HandoffPrompt); } catch { }

            var result = await host.FeedFilesAsync(new[] { payload.FilePath });
            switch (result.Mode)
            {
                case SharedFeedMode.DirectInjected:
                    Toast(Strings.F(nameof(Strings.ToastSharedFeedDirectFmt), payload.DisplayFileName));
                    break;
                case SharedFeedMode.ArmedChooserIntercept:
                    Toast(Strings.F(nameof(Strings.ToastSharedFeedArmedFmt), payload.DisplayFileName));
                    break;
                default:
                    Toast(Strings.F(nameof(Strings.ToastSharedFeedFailedFmt), result.ErrorMessage ?? Strings.ErrorGeneric));
                    break;
            }
        }
        catch (Exception ex)
        {
            Toast(Strings.F(nameof(Strings.ToastSharedFeedFailedFmt), ex.Message));
        }
    }

    /// <summary>新建/导入项目弹窗：输入项目名并手动勾选参与账号（默认不自动勾选，至少勾选 1 个，创建后不可修改）。</summary>
    private (string Name, List<long> AccountIds)? PromptProjectWithBoundAccounts(
        string title, string defaultName, IReadOnlyList<Account> accounts)
    {
        var win = new Window
        {
            Title = title,
            Width = 410,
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
            Text = Strings.SharedProjectNameLabel,
            Foreground = palette.Foreground,
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 5),
        });

        var box = new TextBox
        {
            Text = defaultName,
            Height = 32,
            VerticalContentAlignment = VerticalAlignment.Center,
            Background = palette.InputBg,
            Foreground = palette.Foreground,
            CaretBrush = palette.Foreground,
            BorderBrush = palette.BorderBrush,
            Padding = new Thickness(8, 0, 8, 0),
        };
        box.SelectAll();
        panel.Children.Add(box);

        panel.Children.Add(new TextBlock
        {
            Text = Strings.SharedPickAccountsHint,
            Foreground = palette.MutedText,
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 12, 0, 8),
        });

        var listBorder = new Border
        {
            Background = palette.CardBg,
            BorderBrush = palette.BorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            MaxHeight = 230,
            Padding = new Thickness(8, 6, 8, 6),
        };
        var scroller = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var checksPanel = new StackPanel();
        var checkMap = new List<(long AccountId, CheckBox Box)>();

        var btnOk = new Button
        {
            Content = Strings.GsDone,
            Padding = new Thickness(16, 6, 16, 6),
            Background = palette.Accent,
            Foreground = Brushes.White,
            FontWeight = FontWeights.Bold,
            Template = (ControlTemplate)FindResource("PillTemplate"),
            IsDefault = true,
            IsEnabled = false,
        };

        void RefreshOkState()
        {
            btnOk.IsEnabled = checkMap.Any(x => x.Box.IsChecked == true);
        }

        foreach (var acct in accounts)
        {
            var cb = new CheckBox
            {
                Content = acct.Name + (acct.Tags.Count > 0 ? $"  [{string.Join(", ", acct.Tags)}]" : ""),
                Foreground = palette.Foreground,
                FontSize = 12.5,
                Margin = new Thickness(2, 4, 2, 4),
                IsChecked = false, // 强制用户手动选择
            };
            cb.Checked += (_, _) => RefreshOkState();
            cb.Unchecked += (_, _) => RefreshOkState();
            checkMap.Add((acct.Id, cb));
            checksPanel.Children.Add(cb);
        }

        scroller.Content = checksPanel;
        listBorder.Child = scroller;
        panel.Children.Add(listBorder);

        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 14, 0, 0),
        };
        (string Name, List<long> AccountIds)? result = null;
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
        btnOk.Click += (_, _) =>
        {
            var chosenIds = checkMap.Where(x => x.Box.IsChecked == true).Select(x => x.AccountId).ToList();
            if (chosenIds.Count == 0)
            {
                Toast(Strings.ToastSharedSelectAtLeastOne);
                return;
            }
            var chosenName = string.IsNullOrWhiteSpace(box.Text) ? defaultName : box.Text.Trim();
            result = (chosenName, chosenIds);
            win.Close();
        };
        row.Children.Add(btnCancel);
        row.Children.Add(btnOk);
        panel.Children.Add(row);
        win.Content = panel;
        win.Loaded += (_, _) => box.Focus();
        win.ShowDialog();
        return result;
    }
}
