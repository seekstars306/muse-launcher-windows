using System.Diagnostics;
using System.IO;
using System.Windows;
using MuseLauncher.Core;

namespace MuseLauncher;

public partial class UpdateDialogWindow : Window
{
    private readonly AppUpdateHelper.ReleaseInfo release;
    private readonly string? accountProxy;
    private readonly string downloadDir;
    private CancellationTokenSource? downloadCts;
    private string? downloadedFilePath;

    public UpdateDialogWindow(
        AppUpdateHelper.ReleaseInfo release,
        string currentVersion,
        string? accountProxy,
        string? customDownloadDir,
        ThemePalette palette)
    {
        this.release = release;
        this.accountProxy = accountProxy;
        downloadDir = !string.IsNullOrWhiteSpace(customDownloadDir) && Directory.Exists(customDownloadDir)
            ? customDownloadDir
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");

        InitializeComponent();
        Title = Strings.UpdateTitle;
        BtnClose.Content = Strings.UpdateBtnLater;
        BtnDownload.Content = Strings.UpdateBtnDownload;
        BtnOpenWeb.Content = Strings.UpdateBtnOpenWeb;
        ApplyTheme(palette);

        TitleLabel.Text = string.IsNullOrWhiteSpace(release.Title) ? Strings.F(nameof(Strings.UpdateTitleTagFmt), release.TagName) : release.Title;
        var sizeSuffix = release.AssetSizeBytes > 0 ? $" · {release.AssetSizeBytes / (1024.0 * 1024.0):F1} MB" : "";
        VersionLabel.Text = Strings.F(nameof(Strings.UpdateVersionLineFmt), AppUpdateHelper.NormalizeVersion(currentVersion), release.VersionName, sizeSuffix);
        NotesText.Text = string.IsNullOrWhiteSpace(release.Notes) ? Strings.UpdateDefaultNotes : release.Notes;
        if (string.IsNullOrWhiteSpace(release.AssetUrl))
            BtnDownload.Visibility = Visibility.Collapsed;

        Closed += (_, _) => downloadCts?.Cancel();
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
        if (!string.IsNullOrEmpty(downloadedFilePath) && File.Exists(downloadedFilePath))
        {
            OpenContainingFolder(downloadedFilePath);
            return;
        }
        if (downloadCts != null) return;

        downloadCts = new CancellationTokenSource();
        BtnDownload.IsEnabled = false;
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
                StatusText.Text = Strings.F(nameof(Strings.UpdateProgressRatioFmt), p.Downloaded / (1024.0 * 1024.0), p.Total / (1024.0 * 1024.0));
            }
            else
            {
                DownloadProgress.IsIndeterminate = true;
                StatusText.Text = Strings.F(nameof(Strings.UpdateProgressBytesFmt), p.Downloaded / (1024.0 * 1024.0));
            }
        });

        try
        {
            var path = await UpdateService.DownloadAssetAsync(release, downloadDir, accountProxy, progress, downloadCts.Token);
            downloadedFilePath = path;
            DownloadProgress.IsIndeterminate = false;
            DownloadProgress.Value = 100;
            StatusText.Text = Strings.F(nameof(Strings.UpdateDoneFmt), path);
            BtnDownload.Content = Strings.UpdateBtnOpenFolder;
            BtnDownload.IsEnabled = true;
            BtnClose.Content = Strings.BtnClose;
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = Strings.UpdateCancelled;
            BtnDownload.IsEnabled = true;
            BtnClose.Content = Strings.UpdateBtnLater;
        }
        catch (Exception ex)
        {
            StatusText.Text = Strings.UpdateFailedPrefix + ex.Message;
            BtnDownload.IsEnabled = true;
            BtnClose.Content = Strings.BtnClose;
        }
        finally
        {
            downloadCts?.Dispose();
            downloadCts = null;
        }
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

    private static void OpenContainingFolder(string filePath)
    {
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{filePath}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log.I("Update", "open folder failed: " + ex.GetType().Name);
        }
    }
}
