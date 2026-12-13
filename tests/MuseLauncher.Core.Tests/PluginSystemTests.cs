using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using MuseLauncher.Core;
using Xunit;

namespace MuseLauncher.Core.Tests;

public sealed class PluginSystemTests : IDisposable
{
    private readonly string tempDir;

    public PluginSystemTests()
    {
        tempDir = Path.Combine(Path.GetTempPath(), "muse-plugin-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(tempDir))
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ParseManifest_ParsesPlatformThumbnailAndPermissions()
    {
        const string json = """
        {
          "id": "night-watch",
          "name": "深夜门禁",
          "nameEn": "Night Watch",
          "version": "1.0.1",
          "bridgeVersion": 1,
          "platform": "multi",
          "entry": "index.html",
          "thumbnail": "thumbnail.png",
          "author": "seekstars306",
          "description": "雨夜值班室",
          "permissions": ["muse.fuel", "storage", "unknown.perm"]
        }
        """;
        var mf = PluginManifest.Parse(json);
        Assert.Equal("night-watch", mf.Id);
        Assert.Equal("multi", mf.Platform);
        Assert.Equal("thumbnail.png", mf.Thumbnail);
        Assert.True(mf.IsDesktopCompatible);
        Assert.True(mf.IsMobileCompatible);
        Assert.Equal("PC / 手机", mf.DisplayPlatformLabel(true));
        Assert.Equal(2, mf.Permissions.Count);
        Assert.True(mf.HasPermission("muse.fuel"));
        Assert.False(mf.HasPermission("unknown.perm"));
    }

    [Fact]
    public void InstallAndStorage_WorksAndRejectsZipSlipAndShaMismatch()
    {
        var mgr = new PluginManager(tempDir);
        const string mfJson = """
        {"id":"hadal-rescue","name":"海沟 3800","version":"0.3.5","bridgeVersion":1,"platform":"mobile","entry":"index.html","thumbnail":"thumbnail.png","permissions":["storage"]}
        """;
        var zip = BuildZip(
            ("manifest.json", Encoding.UTF8.GetBytes(mfJson)),
            ("index.html", Encoding.UTF8.GetBytes("<html><body>ok</body></html>")),
            ("thumbnail.png", new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }));

        var sha = Convert.ToHexString(SHA256.HashData(zip)).ToLowerInvariant();
        var installed = mgr.InstallFromZipData(zip, sha);
        Assert.Equal("hadal-rescue", installed.Manifest.Id);
        Assert.Equal("mobile", installed.Manifest.Platform);
        Assert.False(installed.Manifest.IsDesktopCompatible);
        Assert.NotNull(mgr.GetInstalledThumbnailPath(installed));
        Assert.Single(mgr.ListInstalled());

        var storage = mgr.OpenStorage("hadal-rescue");
        Assert.True(storage.Set("depth", "3800"));
        Assert.Equal("3800", storage.Get("depth"));

        var shim = PluginManager.BuildWindowsHostShimScript(installed.Manifest, storage.Snapshot(), "demo", "", false);
        Assert.Contains("window.MusePluginHost", shim);
        Assert.Contains("\"depth\":\"3800\"", shim);

        // SHA mismatch rejected
        Assert.Throws<IOException>(() => mgr.InstallFromZipData(zip, "0000deadbeef"));

        // Zip Slip rejected
        var slipZip = BuildZip(
            ("manifest.json", Encoding.UTF8.GetBytes(mfJson)),
            ("index.html", Encoding.UTF8.GetBytes("<html></html>")),
            ("../../evil.txt", Encoding.UTF8.GetBytes("nope")));
        Assert.Throws<IOException>(() => mgr.InstallFromZipData(slipZip));

        mgr.Uninstall("hadal-rescue", deleteSaveData: true);
        Assert.Empty(mgr.ListInstalled());
    }

    [Fact]
    public void ParseCatalogJson_ParsesPlatformThumbnailAndFiltersUnsafeEntries()
    {
        const string json = """
        {
          "schemaVersion": 1,
          "plugins": [
            {
              "id": "night-watch",
              "name": "深夜门禁",
              "nameEn": "Night Watch",
              "version": "1.0.1",
              "bridgeVersion": 1,
              "platform": "multi",
              "author": "seekstars306",
              "downloadUrl": "https://github.com/seekstars306/muse-plugin-night-watch/releases/download/v1.0.1/night-watch-v1.0.1.zip",
              "thumbnailUrl": "https://github.com/seekstars306/muse-plugin-night-watch/releases/download/v1.0.1/night-watch-v1.0.1-thumb.png",
              "sha256": "abc123",
              "sizeBytes": 296425
            },
            {
              "id": "hadal-rescue",
              "name": "海沟 3800",
              "version": "0.3.5",
              "bridgeVersion": 1,
              "platform": "mobile",
              "downloadUrl": "https://example.com/hadal.zip",
              "thumbnailUrl": "http://insecure.example/thumb.png",
              "sizeBytes": 92710
            },
            {
              "id": "bad-http",
              "name": "Insecure",
              "version": "1.0.0",
              "downloadUrl": "http://example.com/bad.zip"
            }
          ]
        }
        """;

        var list = PluginManager.ParseCatalogJson(json);
        Assert.Equal(2, list.Count);
        Assert.Equal("multi", list[0].Platform);
        Assert.True(list[0].IsDesktopCompatible);
        Assert.StartsWith("https://", list[0].ThumbnailUrl);
        Assert.Equal("seekstars306", list[0].Author);

        Assert.Equal("mobile", list[1].Platform);
        Assert.False(list[1].IsDesktopCompatible);
        Assert.Equal("", list[1].ThumbnailUrl); // non-HTTPS thumbnail rejected
        Assert.Equal("仅手机", list[1].DisplayPlatformLabel(true));
    }

    private static byte[] BuildZip(params (string path, byte[] data)[] entries)
    {
        using var ms = new MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (path, data) in entries)
            {
                var entry = archive.CreateEntry(path);
                using var s = entry.Open();
                s.Write(data, 0, data.Length);
            }
        }
        return ms.ToArray();
    }
}
