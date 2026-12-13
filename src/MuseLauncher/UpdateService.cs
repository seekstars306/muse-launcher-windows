using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using MuseLauncher.Core;

namespace MuseLauncher;

/// <summary>
/// 对接 GitHub Releases 的更新检查与下载服务：
/// 自动复用当前账号代理（经 LoopbackProxyBridge），代理不可用时自动回退直连。
/// </summary>
public static class UpdateService
{
    private static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan DownloadTimeout = TimeSpan.FromMinutes(10);

    public static string UpdatesRootDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MuseLauncher",
        "Updates");

    public static string ErrorLogPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MuseLauncher",
        "update-error.log");

    public static string CurrentVersion
    {
        get
        {
            var info = Assembly.GetExecutingAssembly()
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (!string.IsNullOrWhiteSpace(info))
            {
                var plus = info.IndexOf('+');
                return plus >= 0 ? info[..plus] : info;
            }
            return Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.0.4";
        }
    }

    public static async Task<AppUpdateHelper.ReleaseInfo?> FetchLatestReleaseAsync(
        string? accountProxy, CancellationToken cancellationToken)
    {
        ProxyConfiguration? proxy = null;
        try { proxy = ProxyConfiguration.Parse(accountProxy); } catch { }

        if (proxy != null)
        {
            try
            {
                return await FetchWithProxyAsync(proxy, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Log.I("Update", "proxy check failed, fallback direct: " + ex.GetType().Name);
            }
        }
        return await FetchDirectAsync(cancellationToken);
    }

    public static Task<string> DownloadAssetAsync(
        AppUpdateHelper.ReleaseInfo release,
        string destinationDirectory,
        string? accountProxy,
        IProgress<(long Downloaded, long Total)> progress,
        CancellationToken cancellationToken)
    {
        var asset = release.SelectPreferredAsset(preferPatch: true)
            ?? throw new InvalidOperationException(Strings.UpdateNoWindowsAsset);
        return DownloadPackageAsync(asset, release.TagName, destinationDirectory, accountProxy, progress, cancellationToken);
    }

    public static async Task<string> DownloadPackageAsync(
        AppUpdateHelper.UpdateAsset asset,
        string tagName,
        string destinationDirectory,
        string? accountProxy,
        IProgress<(long Downloaded, long Total)> progress,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(asset.Url))
            throw new InvalidOperationException(Strings.UpdateNoWindowsAsset);

        Directory.CreateDirectory(destinationDirectory);
        var defaultName = asset.IsPatch
            ? $"MuseLauncher-win-x64-{tagName}-patch.zip"
            : $"MuseLauncher-win-x64-{tagName}.zip";
        var safeName = Path.GetFileName(string.IsNullOrWhiteSpace(asset.Name) ? defaultName : asset.Name);
        var finalPath = Path.Combine(destinationDirectory, safeName);
        var tempPath = finalPath + ".downloading";

        ProxyConfiguration? proxy = null;
        try { proxy = ProxyConfiguration.Parse(accountProxy); } catch { }

        try
        {
            if (proxy != null)
            {
                try
                {
                    await DownloadCoreAsync(asset.Url, tempPath, proxy, progress, cancellationToken);
                    File.Move(tempPath, finalPath, overwrite: true);
                    return finalPath;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    Log.I("Update", "proxy download failed, fallback direct: " + ex.GetType().Name);
                    TryDelete(tempPath);
                }
            }

            await DownloadCoreAsync(asset.Url, tempPath, null, progress, cancellationToken);
            File.Move(tempPath, finalPath, overwrite: true);
            return finalPath;
        }
        catch
        {
            TryDelete(tempPath);
            throw;
        }
    }

    /// <summary>
    /// 启动后台热替换脚本：等待当前进程退出、备份旧文件、覆盖升级包并自动重启应用。
    /// 若安装目录无写入权限（如 Program Files），自动以管理员权限（UAC）拉起脚本。
    /// </summary>
    public static void LaunchUpdaterProcess(
        UpdatePackageHelper.StagedUpdateResult staged,
        string stagingDir)
    {
        var installDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.IsNullOrWhiteSpace(installDir) || !Directory.Exists(installDir))
            throw new InvalidOperationException("Cannot determine installation directory.");

        Directory.CreateDirectory(UpdatesRootDirectory);
        var id = Guid.NewGuid().ToString("N")[..10];
        var backupDir = Path.Combine(UpdatesRootDirectory, "backup-" + id);
        var scriptPath = Path.Combine(UpdatesRootDirectory, $"apply-update-{id}.ps1");

        var script = UpdatePackageHelper.BuildWindowsUpdaterScript(
            targetPid: Environment.ProcessId,
            installDir: installDir,
            payloadDir: staged.PayloadDir,
            stagingDir: stagingDir,
            backupDir: backupDir,
            entryExecutable: staged.EntryExecutable,
            errorLogPath: ErrorLogPath,
            removeFiles: staged.RemoveFiles);

        // 使用带 UTF-8 BOM 写入，确保 Windows PowerShell 5.1 正确解析含中文的安装路径
        File.WriteAllText(scriptPath, script, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

        var args = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\"";
        var needsElevation = !IsDirectoryWritable(installDir);
        var psi = needsElevation
            ? new ProcessStartInfo("powershell.exe", args)
            {
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden,
            }
            : new ProcessStartInfo("powershell.exe", args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            };

        var proc = Process.Start(psi);
        if (proc == null)
            throw new InvalidOperationException("Failed to launch updater process.");
        Log.I("Update", $"updater launched (pid={proc.Id}, patch={staged.IsPatch}, files={staged.FileCount}, elevated={needsElevation})");
    }

    public static void CleanupOldUpdateArtifacts()
    {
        try
        {
            if (!Directory.Exists(UpdatesRootDirectory)) return;
            foreach (var dir in Directory.GetDirectories(UpdatesRootDirectory))
            {
                try { Directory.Delete(dir, recursive: true); } catch { }
            }
            foreach (var file in Directory.GetFiles(UpdatesRootDirectory))
            {
                try { File.Delete(file); } catch { }
            }
        }
        catch { }
    }

    private static bool IsDirectoryWritable(string dir)
    {
        var probe = Path.Combine(dir, $".muse-write-probe-{Guid.NewGuid():N}");
        try
        {
            File.WriteAllBytes(probe, Array.Empty<byte>());
            File.Delete(probe);
            return true;
        }
        catch
        {
            TryDelete(probe);
            return false;
        }
    }

    private static async Task<AppUpdateHelper.ReleaseInfo?> FetchWithProxyAsync(
        ProxyConfiguration proxy, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(CheckTimeout);
        await using var bridge = await LoopbackProxyBridge.StartAsync(proxy, timeout.Token);
        using var handler = new HttpClientHandler
        {
            UseProxy = true,
            Proxy = new WebProxy(bridge.Address)
            {
                Credentials = new NetworkCredential(bridge.Username, bridge.Password),
            },
        };
        using var client = CreateClient(handler, CheckTimeout);
        using var response = await client.GetAsync(AppUpdateHelper.ReleasesApiUrl, timeout.Token);
        response.EnsureSuccessStatusCode();
        var json = await response.Content.ReadAsStringAsync(timeout.Token);
        return AppUpdateHelper.ParseReleaseJson(json);
    }

    private static async Task<AppUpdateHelper.ReleaseInfo?> FetchDirectAsync(CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(CheckTimeout);
        using var handler = new HttpClientHandler();
        using var client = CreateClient(handler, CheckTimeout);
        using var response = await client.GetAsync(AppUpdateHelper.ReleasesApiUrl, timeout.Token);
        response.EnsureSuccessStatusCode();
        var json = await response.Content.ReadAsStringAsync(timeout.Token);
        return AppUpdateHelper.ParseReleaseJson(json);
    }

    private static async Task DownloadCoreAsync(
        string url,
        string tempPath,
        ProxyConfiguration? proxy,
        IProgress<(long Downloaded, long Total)> progress,
        CancellationToken cancellationToken)
    {
        LoopbackProxyBridge? bridge = null;
        try
        {
            using var handler = new HttpClientHandler { AllowAutoRedirect = true };
            if (proxy != null)
            {
                bridge = await LoopbackProxyBridge.StartAsync(proxy, cancellationToken);
                handler.UseProxy = true;
                handler.Proxy = new WebProxy(bridge.Address)
                {
                    Credentials = new NetworkCredential(bridge.Username, bridge.Password),
                };
            }
            using var client = CreateClient(handler, DownloadTimeout);
            using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            response.EnsureSuccessStatusCode();
            var total = response.Content.Headers.ContentLength ?? -1L;
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            await using var output = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);

            var buffer = new byte[65536];
            long downloaded = 0;
            int read;
            while ((read = await stream.ReadAsync(buffer, cancellationToken)) > 0)
            {
                await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                downloaded += read;
                progress.Report((downloaded, total));
            }
        }
        finally
        {
            if (bridge != null) await bridge.DisposeAsync();
        }
    }

    private static HttpClient CreateClient(HttpClientHandler handler, TimeSpan timeout)
    {
        var client = new HttpClient(handler) { Timeout = timeout };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("MuseLauncher-Windows/" + CurrentVersion);
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
