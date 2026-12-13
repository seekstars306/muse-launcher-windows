using System.IO;
using System.Windows;
using MuseLauncher.Core;

namespace MuseLauncher;

public partial class UpdateDialogWindow : Window
{
    private readonly AppUpdateHelper.ReleaseInfo release;
    private readonly string? accountProxy;
    private readonly AppUpdateHelper.UpdateAsset? preferredAsset;
    private CancellationTokenSource? downloadCts;

    /// <summary>升级包校验通过且后台替换脚本已拉起，调用方应立即优雅退出主窗口。</summary>
    public bool UpgradeLaunched { get; private set; }

    public UpdateDialogWindow(
        AppUpdateHelper.ReleaseInfo release,
        string currentVersion,
        string? accountProxy,
        string? customDownloadDir,
        ThemePalette palette)
    {
        _ = customDownloadDir;
        this.release = release;
        this.accountProxy = accountProxy;
        preferredAsset = release.SelectPreferredAsset(preferPatch: true);

        InitializeComponent();
        Title = Strings.UpdateTitle;
        BtnClose.Content = Strings.UpdateBtnLater;
        BtnDownload.Content = Strings.UpdateBtnUpgrade;
        BtnOpenWeb.Content = Strings.UpdateBtnOpenWeb;
        ApplyTheme(palette);

        TitleLabel.Text = string.IsNullOrWhiteSpace(release.Title)
            ? Strings.F(nameof(Strings.UpdateTitleTagFmt), release.TagName)
            : release.Title;

        var sizeSuffix = FormatPackageBadge(preferredAsset);
        VersionLabel.Text = Strings.F(
            nameof(Strings.UpdateVersionLineFmt),
            AppUpdateHelper.NormalizeVersion(currentVersion),
            release.VersionName,
            sizeSuffix);
        NotesText.Text = string.IsNullOrWhiteSpace(release.Notes) ? Strings.UpdateDefaultNotes : release.Notes;
        if (preferredAsset == null)
            BtnDownload.Visibility = Visibility.Collapsed;

        Closed += (_, _) => downloadCts?.Cancel();
    }

    private static string FormatPackageBadge(AppUpdateHelper.UpdateAsset? asset)
    {
        if (asset == null) return "";
        if (asset.IsPatch)
        {
            return asset.SizeBytes > 0
                ? Strings.F(nameof(Strings.UpdateBadgePatchFmt), asset.SizeBytes / (1024.0 * 1024.0))
                : Strings.UpdateBadgePatchNoSize;
        }
        return asset.SizeBytes > 0
            ? Strings.F(nameof(Strings.UpdateBadgeFullFmt), asset.SizeBytes / (1024.0 * 1024.0))
            : "";
    }

    private void ApplyTheme(ThemePalette palette)
    {
        Background = palette.DrawerBg;
        TitleLabel.Foreground = palette.Foreground;
        VersionLabel.Foreground = palette.MutedText;
        NotesCard.Background = palette.InputBg;
        NotesCard.BorderBrush = palette.BorderBrush;
        NotesText.Foreground = palette.Foreground;
        StatusText.Foreground = palette.MutedText;
        DownloadProgress.Foreground = palette.Accent;
        DownloadProgress.Background = palette.BorderBrush;
        BtnClose.Background = palette.ButtonBg;
        BtnClose.Foreground = palette.Foreground;
        BtnOpenWeb.Background = palette.ButtonBg;
        BtnOpenWeb.Foreground = palette.Foreground;
        BtnDownload.Background = palette.Accent;
    }

    private void OnOpenWebClick(object sender, RoutedEventArgs e)
    {
        App.TryOpenUrl(release.HtmlUrl);
    }

    private async void OnDownloadClick(object sender, RoutedEventArgs e)
    {
        if (preferredAsset == null || downloadCts != null) return;

        downloadCts = new CancellationTokenSource();
        BtnDownload.IsEnabled = false;
        BtnOpenWeb.IsEnabled = false;
        BtnClose.Content = Strings.UpdateBtnCancelDownload;
        ProgressPanel.Visibility = Visibility.Visible;
        DownloadProgress.IsIndeterminate = true;
        StatusText.Text = Strings.UpdateConnecting;

        var progress = new Progress<(long Downloaded, long Total)>(p =>
        {
            if (p.Total > 0)
            {
                DownloadProgress.IsIndeterminate = false;
                DownloadProgress.Value = Math.Clamp(p.Downloaded * 100.0 / p.Total, 0, 100);
                StatusText.Text = Strings.F(
                    nameof(Strings.UpdateProgressRatioFmt),
                    p.Downloaded / (1024.0 * 1024.0),
                    p.Total / (1024.0 * 1024.0));
            }
            else
            {
                DownloadProgress.IsIndeterminate = true;
                StatusText.Text = Strings.F(nameof(Strings.UpdateProgressBytesFmt), p.Downloaded / (1024.0 * 1024.0));
            }
        });

        string? downloadedZip = null;
        string? stagingDir = null;

        try
        {
            var downloadsRoot = Path.Combine(UpdateService.UpdatesRootDirectory, "downloads");
            var activeAsset = preferredAsset;
            UpdatePackageHelper.StagedUpdateResult? staged = null;

            for (var attempt = 0; attempt < 2; attempt++)
            {
                downloadedZip = await UpdateService.DownloadPackageAsync(
                    activeAsset, release.TagName, downloadsRoot, accountProxy, progress, downloadCts.Token);

                DownloadProgress.IsIndeterminate = true;
                StatusText.Text = Strings.UpdateVerifying;

                stagingDir = Path.Combine(
                    UpdateService.UpdatesRootDirectory,
                    $"stage-{release.VersionName}-{Guid.NewGuid():N}"[..Math.Min(48, $"stage-{release.VersionName}-{Guid.NewGuid():N}".Length)]);

                var zipForVerify = downloadedZip;
                var dirForVerify = stagingDir;
                staged = await Task.Run(
                    () => UpdatePackageHelper.VerifyAndStagePackage(
                        zipForVerify, dirForVerify, UpdatePackageHelper.CurrentRuntimeFramework),
                    downloadCts.Token);

                if (staged.Status == UpdatePackageHelper.StageStatus.IncompatibleRuntime
                    && activeAsset.IsPatch
                    && release.HasFullAsset
                    && attempt == 0)
                {
                    TryDeleteFile(downloadedZip);
                    TryDeleteDir(stagingDir);
                    downloadedZip = null;
                    stagingDir = null;

                    StatusText.Text = Strings.UpdateFallbackFull;
                    activeAsset = release.SelectPreferredAsset(preferPatch: false)!;
                    continue;
                }

                break;
            }

            if (staged == null || staged.Status != UpdatePackageHelper.StageStatus.Ok)
            {
                TryDeleteFile(downloadedZip);
                TryDeleteDir(stagingDir);
                StatusText.Text = Strings.UpdateVerifyFailedPrefix + (staged?.ErrorMessage ?? "Unknown error");
                ResetButtonsForRetry();
                return;
            }

            // 校验并解压成功后删除临时压缩包，节省空间
            TryDeleteFile(downloadedZip);
            downloadedZip = null;

            DownloadProgress.IsIndeterminate = false;
            DownloadProgress.Value = 100;
            StatusText.Text = Strings.UpdateApplying;

            try
            {
                UpdateService.LaunchUpdaterProcess(staged, stagingDir!);
            }
            catch (Exception ex)
            {
                TryDeleteDir(stagingDir);
                StatusText.Text = Strings.UpdateLaunchFailedPrefix + ex.Message;
                ResetButtonsForRetry();
                return;
            }

            UpgradeLaunched = true;
            DialogResult = true;
            Close();
        }
        catch (OperationCanceledException)
        {
            TryDeleteFile(downloadedZip);
            TryDeleteDir(stagingDir);
            StatusText.Text = Strings.UpdateCancelled;
            ResetButtonsForRetry();
            BtnClose.Content = Strings.UpdateBtnLater;
        }
        catch (Exception ex)
        {
            TryDeleteFile(downloadedZip);
            TryDeleteDir(stagingDir);
            StatusText.Text = Strings.UpdateFailedPrefix + ex.Message;
            ResetButtonsForRetry();
        }
        finally
        {
            downloadCts?.Dispose();
            downloadCts = null;
        }
    }

    private void ResetButtonsForRetry()
    {
        DownloadProgress.IsIndeterminate = false;
        BtnDownload.IsEnabled = true;
        BtnOpenWeb.IsEnabled = true;
        BtnClose.Content = Strings.BtnClose;
    }

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        if (downloadCts != null)
        {
            downloadCts.Cancel();
            return;
        }
        Close();
    }

    private static void TryDeleteFile(string? path)
    {
        if (string.IsNullOrEmpty(path)) return;
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static void TryDeleteDir(string? path)
    {
        if (string.IsNullOrEmpty(path)) return;
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch { }
    }
}
