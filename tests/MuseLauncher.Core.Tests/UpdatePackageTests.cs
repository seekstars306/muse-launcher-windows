using System.IO.Compression;
using System.Text;
using MuseLauncher.Core;
using Xunit;

namespace MuseLauncher.Core.Tests;

public sealed class UpdatePackageTests : IDisposable
{
    private readonly string tempRoot;

    public UpdatePackageTests()
    {
        tempRoot = Path.Combine(Path.GetTempPath(), "muse-update-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
    }

    [Fact]
    public void ParseReleaseJson_IdentifiesPatchAndFullAssetsSeparately()
    {
        const string json = """
        {
          "tag_name": "v1.2.2",
          "name": "Muse Launcher v1.2.2",
          "body": "- 轻量升级包支持",
          "html_url": "https://github.com/seekstars306/muse-launcher-windows/releases/tag/v1.2.2",
          "assets": [
            {
              "name": "MuseLauncher-WindowsSmoke-v1.2.2.zip",
              "browser_download_url": "https://example.com/smoke.zip",
              "size": 1000
            },
            {
              "name": "MuseLauncher-win-x64-v1.2.2.zip",
              "browser_download_url": "https://example.com/full.zip",
              "size": 72000000
            },
            {
              "name": "MuseLauncher-win-x64-v1.2.2-patch.zip",
              "browser_download_url": "https://example.com/patch.zip",
              "size": 1450000
            }
          ]
        }
        """;

        var info = AppUpdateHelper.ParseReleaseJson(json);
        Assert.NotNull(info);
        Assert.True(info!.HasPatchAsset);
        Assert.True(info.HasFullAsset);
        Assert.Equal("MuseLauncher-win-x64-v1.2.2-patch.zip", info.PatchAssetName);
        Assert.Equal("https://example.com/patch.zip", info.PatchAssetUrl);
        Assert.Equal(1450000, info.PatchAssetSizeBytes);
        Assert.Equal("MuseLauncher-win-x64-v1.2.2.zip", info.AssetName);
        Assert.Equal("https://example.com/full.zip", info.AssetUrl);

        var preferred = info.SelectPreferredAsset(preferPatch: true);
        Assert.NotNull(preferred);
        Assert.True(preferred!.IsPatch);
        Assert.Equal("https://example.com/patch.zip", preferred.Url);

        var fallback = info.SelectPreferredAsset(preferPatch: false);
        Assert.NotNull(fallback);
        Assert.False(fallback!.IsPatch);
        Assert.Equal("https://example.com/full.zip", fallback.Url);
    }

    [Fact]
    public void TryNormalizeRelativePath_BlocksTraversalAndUnsafePaths()
    {
        Assert.True(UpdatePackageHelper.TryNormalizeRelativePath("MuseLauncher.dll", out var p1));
        Assert.Equal("MuseLauncher.dll", p1);

        Assert.True(UpdatePackageHelper.TryNormalizeRelativePath(@"sub\dir\file.dll", out var p2));
        Assert.Equal("sub/dir/file.dll", p2);

        Assert.False(UpdatePackageHelper.TryNormalizeRelativePath("../evil.dll", out _));
        Assert.False(UpdatePackageHelper.TryNormalizeRelativePath("a/../../evil.dll", out _));
        Assert.False(UpdatePackageHelper.TryNormalizeRelativePath("/abs/path.dll", out _));
        Assert.False(UpdatePackageHelper.TryNormalizeRelativePath(@"C:\Windows\evil.dll", out _));
        Assert.False(UpdatePackageHelper.TryNormalizeRelativePath("dir/", out _));
        Assert.False(UpdatePackageHelper.TryNormalizeRelativePath("", out _));
        Assert.False(UpdatePackageHelper.TryNormalizeRelativePath("foo\0bar.dll", out _));
    }

    [Fact]
    public void SelectPatchFileNamesFromDepsJson_IncludesAppAndNuGet_SkipsRuntimePack()
    {
        const string depsJson = """
        {
          "targets": {
            ".NETCoreApp,Version=v8.0/win-x64": {
              "MuseLauncher/1.2.2": {
                "runtime": { "MuseLauncher.dll": {} }
              },
              "runtimepack.Microsoft.NETCore.App.Runtime.win-x64/8.0.30": {
                "runtime": { "System.Private.CoreLib.dll": {} },
                "native": { "coreclr.dll": {} }
              },
              "Microsoft.Web.WebView2/1.0.2903.40": {
                "native": { "runtimes/win-x64/native/WebView2Loader.dll": {} }
              },
              "Microsoft.Data.Sqlite.Core/8.0.11": {
                "runtime": { "lib/net8.0/Microsoft.Data.Sqlite.dll": {} }
              }
            }
          }
        }
        """;

        var files = UpdatePackageHelper.SelectPatchFileNamesFromDepsJson(depsJson);
        Assert.Contains("MuseLauncher.exe", files);
        Assert.Contains("MuseLauncher.dll", files);
        Assert.Contains("MuseLauncher.Core.dll", files);
        Assert.Contains("WebView2Loader.dll", files);
        Assert.Contains("Microsoft.Data.Sqlite.dll", files);
        Assert.DoesNotContain("System.Private.CoreLib.dll", files);
        Assert.DoesNotContain("coreclr.dll", files);
    }

    [Fact]
    public void CreateAndVerifyPatchPackage_RoundTripSucceeds()
    {
        var publishDir = Path.Combine(tempRoot, "publish");
        Directory.CreateDirectory(publishDir);
        File.WriteAllText(Path.Combine(publishDir, "MuseLauncher.exe"), "fake-exe-v122");
        File.WriteAllText(Path.Combine(publishDir, "MuseLauncher.dll"), "fake-dll-v122");
        File.WriteAllText(Path.Combine(publishDir, "MuseLauncher.Core.dll"), "fake-core-v122");
        File.WriteAllText(Path.Combine(publishDir, "System.Private.CoreLib.dll"), "huge-runtime-dll");

        var patchZip = Path.Combine(tempRoot, "MuseLauncher-win-x64-v1.2.2-patch.zip");
        var manifest = UpdatePackageHelper.CreatePatchPackage(
            publishDir, patchZip, "v1.2.2", removeFiles: new[] { "obsolete.dll" });

        Assert.Equal("1.2.2", manifest.Version);
        Assert.Equal("patch", manifest.Kind);
        Assert.Equal(3, manifest.Files.Count);
        Assert.DoesNotContain(manifest.Files, f => f.Path == "System.Private.CoreLib.dll");

        var stageDir = Path.Combine(tempRoot, "stage");
        var staged = UpdatePackageHelper.VerifyAndStagePackage(patchZip, stageDir, "net8.0");
        Assert.Equal(UpdatePackageHelper.StageStatus.Ok, staged.Status);
        Assert.True(staged.IsPatch);
        Assert.Equal("1.2.2", staged.Version);
        Assert.Equal(3, staged.FileCount);
        Assert.Contains("obsolete.dll", staged.RemoveFiles);
        Assert.Equal("fake-dll-v122", File.ReadAllText(Path.Combine(staged.PayloadDir, "MuseLauncher.dll")));
    }

    [Fact]
    public void VerifyAndStagePackage_DetectsTamperedFileAndIncompatibleRuntime()
    {
        var publishDir = Path.Combine(tempRoot, "pub2");
        Directory.CreateDirectory(publishDir);
        File.WriteAllText(Path.Combine(publishDir, "MuseLauncher.exe"), "exe-orig");
        File.WriteAllText(Path.Combine(publishDir, "MuseLauncher.dll"), "dll-orig");

        var patchZip = Path.Combine(tempRoot, "patch.zip");
        UpdatePackageHelper.CreatePatchPackage(publishDir, patchZip, "1.2.2", runtimeFramework: "net9.0");

        // 运行时不匹配 -> 返回 IncompatibleRuntime（触发自动回退完整包）
        var runtimeMismatch = UpdatePackageHelper.VerifyAndStagePackage(
            patchZip, Path.Combine(tempRoot, "stage-rt"), currentRuntimeFramework: "net8.0");
        Assert.Equal(UpdatePackageHelper.StageStatus.IncompatibleRuntime, runtimeMismatch.Status);

        // 篡改 zip 内文件 -> SHA-256 校验失败
        var tamperedZip = Path.Combine(tempRoot, "tampered.zip");
        UpdatePackageHelper.CreatePatchPackage(publishDir, tamperedZip, "1.2.2", runtimeFramework: "net8.0");
        using (var archive = ZipFile.Open(tamperedZip, ZipArchiveMode.Update))
        {
            archive.GetEntry("MuseLauncher.dll")!.Delete();
            var entry = archive.CreateEntry("MuseLauncher.dll");
            using var w = new StreamWriter(entry.Open(), Encoding.UTF8);
            w.Write("dll-EVIL");
        }

        var tamperedResult = UpdatePackageHelper.VerifyAndStagePackage(
            tamperedZip, Path.Combine(tempRoot, "stage-tampered"), currentRuntimeFramework: "net8.0");
        Assert.Equal(UpdatePackageHelper.StageStatus.IntegrityCheckFailed, tamperedResult.Status);
    }

    [Fact]
    public void VerifyAndStagePackage_BlocksZipSlipAndSupportsLegacyFullZip()
    {
        // Zip-slip 攻击包
        var evilZip = Path.Combine(tempRoot, "evil.zip");
        using (var archive = ZipFile.Open(evilZip, ZipArchiveMode.Create))
        {
            var entry = archive.CreateEntry("../escape.txt");
            using var w = new StreamWriter(entry.Open());
            w.Write("pwned");
        }
        var evilResult = UpdatePackageHelper.VerifyAndStagePackage(evilZip, Path.Combine(tempRoot, "stage-evil"));
        Assert.Equal(UpdatePackageHelper.StageStatus.InvalidArchive, evilResult.Status);

        // 传统完整包（单层目录包装，无 update-manifest.json）
        var fullZip = Path.Combine(tempRoot, "full.zip");
        using (var archive = ZipFile.Open(fullZip, ZipArchiveMode.Create))
        {
            using (var w = new StreamWriter(archive.CreateEntry("MuseLauncher-win-x64-v1.2.2/MuseLauncher.exe").Open()))
                w.Write("exe");
            using (var w = new StreamWriter(archive.CreateEntry("MuseLauncher-win-x64-v1.2.2/MuseLauncher.dll").Open()))
                w.Write("dll");
        }
        var fullResult = UpdatePackageHelper.VerifyAndStagePackage(fullZip, Path.Combine(tempRoot, "stage-full"));
        Assert.Equal(UpdatePackageHelper.StageStatus.Ok, fullResult.Status);
        Assert.False(fullResult.IsPatch);
        Assert.True(File.Exists(Path.Combine(fullResult.PayloadDir, "MuseLauncher.exe")));
    }

    [Fact]
    public void BuildWindowsUpdaterScript_EscapesPathsAndIncludesRollback()
    {
        var script = UpdatePackageHelper.BuildWindowsUpdaterScript(
            targetPid: 4321,
            installDir: @"C:\Users\O'Brien\桌面\Muse登录器",
            payloadDir: @"C:\Temp\stage\payload",
            stagingDir: @"C:\Temp\stage",
            backupDir: @"C:\Temp\backup",
            entryExecutable: "MuseLauncher.exe",
            errorLogPath: @"C:\Temp\update-error.log",
            removeFiles: new[] { "old.dll" });

        Assert.Contains("$TargetPid = 4321", script);
        Assert.Contains(@"C:\Users\O''Brien\桌面\Muse登录器", script);
        Assert.Contains("'old.dll'", script);
        Assert.Contains("Copy-WithRetry", script);
        Assert.Contains("Roll back", script);
        Assert.Contains("Start-Process -FilePath $launchPath", script);
    }
}
