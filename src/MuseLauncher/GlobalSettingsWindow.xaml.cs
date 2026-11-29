using System.Windows;
using System.Windows.Media;
using MuseLauncher.Core;

namespace MuseLauncher;

/// <summary>全局设置弹窗：统一收敛外观主题、自动审批分级、主任务面板开关、下载目录、凭证迁移与在线更新。</summary>
public partial class GlobalSettingsWindow : Window
{
    private readonly Func<bool> toggleTheme;
    private readonly Func<int, int> setAutoApproveLevel;
    private readonly Func<bool> toggleTaskBoard;
    private readonly Func<string> pickDownloadDir;
    private readonly Func<string> resetDownloadDir;
    private readonly Action openCredentials;
    private readonly Action checkUpdate;
    private readonly bool hasUpdate;
    private readonly string currentVersion;
    private bool taskBoardEnabled;
    private bool suppressLevelEvents = true;
    private ThemePalette palette;

    public GlobalSettingsWindow(
        bool isDarkTheme,
        int autoApproveLevel,
        bool taskBoardEnabled,
        string downloadDir,
        string currentVersion,
        bool hasUpdate,
        Func<bool> toggleTheme,
        Func<int, int> setAutoApproveLevel,
        Func<bool> toggleTaskBoard,
        Func<string> pickDownloadDir,
        Func<string> resetDownloadDir,
        Action openCredentials,
        Action checkUpdate)
    {
        this.taskBoardEnabled = taskBoardEnabled;
        this.toggleTheme = toggleTheme;
        this.setAutoApproveLevel = setAutoApproveLevel;
        this.toggleTaskBoard = toggleTaskBoard;
        this.pickDownloadDir = pickDownloadDir;
        this.resetDownloadDir = resetDownloadDir;
        this.openCredentials = openCredentials;
        this.checkUpdate = checkUpdate;
        this.hasUpdate = hasUpdate;
        this.currentVersion = currentVersion;
        palette = ThemePalette.For(isDarkTheme);

        InitializeComponent();
        SelectLevelRadio(autoApproveLevel);
        suppressLevelEvents = false;
        RefreshDynamicText(isDarkTheme, autoApproveLevel, downloadDir);
        ApplyTheme();
    }

    private void SelectLevelRadio(int level)
    {
        var clamped = AutoApproveHelper.ClampLevel(level);
        RbLevel0.IsChecked = clamped == AutoApproveHelper.LevelOff;
        RbLevel1.IsChecked = clamped == AutoApproveHelper.LevelForeground;
        RbLevel2.IsChecked = clamped == AutoApproveHelper.LevelMultiAccount;
        RbLevel3.IsChecked = clamped == AutoApproveHelper.LevelFullBackground;
    }

    private void RefreshDynamicText(bool isDark, int level, string downloadDir)
    {
        SubTheme.Text = isDark ? "当前：夜间模式（实时同步 muse.ai 网页）" : "当前：日间模式（实时同步 muse.ai 网页）";
        BtnThemeToggle.Content = isDark ? "切到日间" : "切到夜间";

        AutoApproveBadge.Text = level == AutoApproveHelper.LevelOff
            ? "已关闭"
            : $"L{level} · {AutoApproveHelper.LevelShortName(level)}";
        AutoApproveBadge.Foreground = level > AutoApproveHelper.LevelOff ? palette.Accent : palette.MutedText;

        RefreshTaskBoardToggleVisual();

        SubDownload.Text = string.IsNullOrWhiteSpace(downloadDir) ? "当前：系统默认下载目录" : downloadDir;
        BtnResetDir.Visibility = string.IsNullOrWhiteSpace(downloadDir) ? Visibility.Collapsed : Visibility.Visible;

        SubUpdate.Text = hasUpdate
            ? $"当前 v{currentVersion} · 发现新版本可更新"
            : $"当前版本 v{currentVersion}（自动复用账号代理）";
        BtnCheckUpdate.Content = hasUpdate ? "查看更新" : "检查更新";
    }

    private void RefreshTaskBoardToggleVisual()
    {
        BtnTaskBoardToggle.Content = taskBoardEnabled ? "已开启" : "已关闭";
        BtnTaskBoardToggle.Background = taskBoardEnabled ? palette.Accent : palette.ButtonBg;
        BtnTaskBoardToggle.Foreground = taskBoardEnabled ? Brushes.White : palette.Foreground;
    }

    private void ApplyTheme()
    {
        Background = palette.DrawerBg;
        foreach (var card in new[] { CardTheme, CardAutoApprove, CardTaskBoard, CardDownload, CardCredentials, CardUpdate })
            card.Background = palette.CardBg;
        foreach (var title in new[] { LblTheme, LblAutoApprove, LblTaskBoard, LblDownload, LblCredentials, LblUpdate, TxtL0Title, TxtL1Title, TxtL2Title, TxtL3Title })
            title.Foreground = palette.Foreground;
        foreach (var sub in new[] { SubTheme, SubAutoApprove, SubTaskBoard, SubDownload, SubCredentials, SubUpdate, TxtL0Desc, TxtL1Desc, TxtL2Desc, TxtL3Desc })
            sub.Foreground = palette.MutedText;
        foreach (var btn in new[] { BtnThemeToggle, BtnResetDir, BtnPickDir, BtnCredentials, BtnCheckUpdate })
        {
            btn.Background = palette.ButtonBg;
            btn.Foreground = palette.Foreground;
        }
        RefreshTaskBoardToggleVisual();
        if (hasUpdate)
        {
            BtnCheckUpdate.Background = palette.Accent;
            BtnCheckUpdate.Foreground = Brushes.White;
        }
        BtnClose.Background = palette.Accent;
    }

    private void OnThemeToggleClick(object sender, RoutedEventArgs e)
    {
        var nowDark = toggleTheme();
        palette = ThemePalette.For(nowDark);
        ApplyTheme();
        RefreshDynamicText(nowDark, CurrentSelectedLevel(), SubDownload.Text.StartsWith("当前：") ? "" : SubDownload.Text);
    }

    private void OnTaskBoardToggleClick(object sender, RoutedEventArgs e)
    {
        taskBoardEnabled = toggleTaskBoard();
        RefreshTaskBoardToggleVisual();
    }

    private int CurrentSelectedLevel()
    {
        if (RbLevel3.IsChecked == true) return AutoApproveHelper.LevelFullBackground;
        if (RbLevel2.IsChecked == true) return AutoApproveHelper.LevelMultiAccount;
        if (RbLevel1.IsChecked == true) return AutoApproveHelper.LevelForeground;
        return AutoApproveHelper.LevelOff;
    }

    private void OnLevelChecked(object sender, RoutedEventArgs e)
    {
        if (suppressLevelEvents) return;
        var chosen = CurrentSelectedLevel();
        var applied = setAutoApproveLevel(chosen);
        if (applied != chosen)
        {
            suppressLevelEvents = true;
            SelectLevelRadio(applied);
            suppressLevelEvents = false;
        }
        AutoApproveBadge.Text = applied == AutoApproveHelper.LevelOff
            ? "已关闭"
            : $"L{applied} · {AutoApproveHelper.LevelShortName(applied)}";
        AutoApproveBadge.Foreground = applied > AutoApproveHelper.LevelOff ? palette.Accent : palette.MutedText;
    }

    private void OnPickDirClick(object sender, RoutedEventArgs e)
    {
        var dir = pickDownloadDir();
        SubDownload.Text = string.IsNullOrWhiteSpace(dir) ? "当前：系统默认下载目录" : dir;
        BtnResetDir.Visibility = string.IsNullOrWhiteSpace(dir) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnResetDirClick(object sender, RoutedEventArgs e)
    {
        var dir = resetDownloadDir();
        SubDownload.Text = string.IsNullOrWhiteSpace(dir) ? "当前：系统默认下载目录" : dir;
        BtnResetDir.Visibility = string.IsNullOrWhiteSpace(dir) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnCredentialsClick(object sender, RoutedEventArgs e)
    {
        Close();
        openCredentials();
    }

    private void OnCheckUpdateClick(object sender, RoutedEventArgs e)
    {
        Close();
        checkUpdate();
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
