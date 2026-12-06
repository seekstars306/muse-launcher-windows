using System.IO.Compression;
using System.Text;
using MuseLauncher.Core;
using Xunit;

namespace MuseLauncher.Core.Tests;

public sealed class SharedSpaceStoreTests : IDisposable
{
    private readonly string tempDir;

    public SharedSpaceStoreTests()
    {
        tempDir = Path.Combine(Path.GetTempPath(), "muse_shared_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
    }

    [Fact]
    public void FreshStore_HasNoDefaultWorkspace_AndCreateRequiresBoundAccounts()
    {
        var store = new SharedSpaceStore(tempDir);
        Assert.Empty(store.ListWorkspaces());
        Assert.Null(store.GetActiveWorkspaceId());

        Assert.Throws<ArgumentException>(() => store.CreateWorkspace("空账号项目", Array.Empty<long>()));
        Assert.Throws<ArgumentException>(() => store.CreateWorkspace("非法账号项目", new long[] { 0, -2 }));

        var names = new Dictionary<long, string> { [1] = "主力号", [3] = "生图号" };
        var ws = store.CreateWorkspace("竞品调研", new long[] { 3, 1, 3 }, names);
        Assert.Equal(new long[] { 1, 3 }, ws.BoundAccountIds);
        Assert.Equal(new[] { "主力号", "生图号" }, ws.BoundAccountNames);
        Assert.True(store.IsAccountBound(ws.Id, 1));
        Assert.True(store.IsAccountBound(ws.Id, 3));
        Assert.False(store.IsAccountBound(ws.Id, 2));
    }

    [Fact]
    public void BoundAccounts_StrictlyEnforcedOnWriteAndFeed_AndImmutableAcrossReload()
    {
        var store = new SharedSpaceStore(tempDir);
        var ws = store.CreateWorkspace("隔离项目", new long[] { 1, 2 },
            new Dictionary<long, string> { [1] = "Muse 1", [2] = "Muse 2" });

        // Bound accounts can write
        var note = store.AddNoteText(ws.Id, "# 竞品分析\n核心差异", 1, "competitor", "Muse 1");
        Assert.Equal("note", note.Kind);
        var jsonItem = store.AddNoteText(ws.Id, "{\"node_id\":\"N-01\",\"ok\":true}", 2, "node_result", "Muse 2");
        Assert.Equal("json", jsonItem.Kind);

        // Unbound account #9 cannot add note, add file, or feed
        var tmpFile = Path.Combine(tempDir, "leak.txt");
        File.WriteAllText(tmpFile, "should be rejected");
        Assert.Throws<UnauthorizedAccessException>(() => store.AddNoteText(ws.Id, "unauthorized", 9));
        Assert.Throws<UnauthorizedAccessException>(() => store.AddFile(ws.Id, tmpFile, 9, "Muse 9"));
        Assert.Throws<UnauthorizedAccessException>(() => store.PrepareFeedPayload(ws.Id, 9, null));

        // Reload preserves immutable binding
        var reloaded = new SharedSpaceStore(tempDir);
        var manifest = reloaded.GetManifest(ws.Id);
        Assert.Equal(new long[] { 1, 2 }, manifest.BoundAccountIds);
        Assert.Equal(2, manifest.Items.Count);
        Assert.True(File.Exists(reloaded.GetArtifactFilePath(ws.Id, note.Id)));
    }

    [Fact]
    public void PrepareFeedPayload_SingleFileReturnsCleanFile_MultiFileReturnsZipBundle()
    {
        var store = new SharedSpaceStore(tempDir);
        var ws = store.CreateWorkspace("设计项目", new long[] { 1, 2 },
            new Dictionary<long, string> { [1] = "账号A", [2] = "账号B" });

        var srcImg = Path.Combine(tempDir, "concept_cover.png");
        File.WriteAllBytes(srcImg, new byte[] { 0x89, 0x50, 0x4E, 0x47, 1, 2, 3, 4 });

        var imgItem = store.AddFile(ws.Id, srcImg, 1, "账号A");
        var noteItem = store.AddNoteText(ws.Id, "第一轮调研摘要内容", 2, "summary", "账号B");

        var single = store.PrepareFeedPayload(ws.Id, 2, new[] { imgItem.Id }, chinesePrompt: true);
        Assert.False(single.IsBundleZip);
        Assert.Equal("concept_cover.png", single.DisplayFileName);
        Assert.Equal("concept_cover.png", Path.GetFileName(single.FilePath));
        Assert.True(File.Exists(single.FilePath));

        var multi = store.PrepareFeedPayload(ws.Id, 1, new[] { imgItem.Id, noteItem.Id }, chinesePrompt: false);
        Assert.True(multi.IsBundleZip);
        Assert.EndsWith(".zip", multi.FilePath);
        Assert.Equal(2, multi.ItemCount);

        using var zip = ZipFile.OpenRead(multi.FilePath);
        var entryNames = zip.Entries.Select(e => e.FullName).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("manifest.json", entryNames);
        Assert.Contains("README_HANDOFF.txt", entryNames);
        Assert.Contains("files/concept_cover.png", entryNames);
        Assert.Contains("files/summary.md", entryNames);
    }

    [Fact]
    public void ExportAndImport_RequiresLocalBoundAccountsAndDoesNotOverwrite()
    {
        var storeA = new SharedSpaceStore(Path.Combine(tempDir, "storeA"));
        var wsA = storeA.CreateWorkspace("项目Alpha", new long[] { 1, 3 },
            new Dictionary<long, string> { [1] = "Muse 1", [3] = "Muse 3" });
        var rawFile = Path.Combine(tempDir, "report.txt");
        File.WriteAllText(rawFile, "hello cross-platform shared space", Encoding.UTF8);
        storeA.AddFile(wsA.Id, rawFile, 3, "Muse 3", "测试摘要");
        storeA.AddNoteText(wsA.Id, "{\"status\":\"ready\"}", 1, "state", "Muse 1");

        var archivePath = Path.Combine(tempDir, "alpha.musespace.zip");
        storeA.ExportWorkspaceArchive(wsA.Id, archivePath);
        Assert.True(File.Exists(archivePath));

        var storeB = new SharedSpaceStore(Path.Combine(tempDir, "storeB"));
        Assert.Throws<ArgumentException>(() => storeB.ImportWorkspaceArchive(archivePath, Array.Empty<long>()));

        var imported = storeB.ImportWorkspaceArchive(
            archivePath,
            new long[] { 5, 8 },
            new Dictionary<long, string> { [5] = "本机号A", [8] = "本机号B" });
        Assert.Equal("项目Alpha", imported.Name);
        Assert.NotEqual(wsA.Id, imported.Id);
        Assert.Equal(new long[] { 5, 8 }, imported.BoundAccountIds);
        Assert.Equal(2, imported.ItemCount);
        Assert.False(storeB.IsAccountBound(imported.Id, 1));
        Assert.True(storeB.IsAccountBound(imported.Id, 5));

        var importedManifest = storeB.GetManifest(imported.Id);
        var reportItem = importedManifest.Items.Single(i => i.FileName == "report.txt");
        var reportPath = storeB.GetArtifactFilePath(imported.Id, reportItem.Id);
        Assert.NotNull(reportPath);
        Assert.Equal("hello cross-platform shared space", File.ReadAllText(reportPath!, Encoding.UTF8));
    }

    [Fact]
    public void Import_RejectsZipSlipTraversalAndMissingManifest()
    {
        var store = new SharedSpaceStore(tempDir);

        var evilZip = Path.Combine(tempDir, "evil.musespace.zip");
        using (var zip = ZipFile.Open(evilZip, ZipArchiveMode.Create))
        {
            var e = zip.CreateEntry("../escape.txt");
            using var s = e.Open();
            s.Write(Encoding.UTF8.GetBytes("bad"));
        }
        Assert.Throws<InvalidDataException>(() => store.ImportWorkspaceArchive(evilZip, new long[] { 1 }));

        var noManifestZip = Path.Combine(tempDir, "empty.musespace.zip");
        using (var zip = ZipFile.Open(noManifestZip, ZipArchiveMode.Create))
        {
            var e = zip.CreateEntry("files/a.txt");
            using var s = e.Open();
            s.Write(Encoding.UTF8.GetBytes("hi"));
        }
        Assert.Throws<InvalidDataException>(() => store.ImportWorkspaceArchive(noManifestZip, new long[] { 1 }));
    }

    [Fact]
    public void DeleteLastWorkspace_LeavesStoreEmptyWithoutAutoDefault()
    {
        var store = new SharedSpaceStore(tempDir);
        var ws = store.CreateWorkspace("临时项目", new long[] { 1 });
        var note = store.AddNoteText(ws.Id, "temp note", 1);
        var path = store.GetArtifactFilePath(ws.Id, note.Id)!;
        Assert.True(File.Exists(path));

        store.DeleteWorkspace(ws.Id);
        Assert.Empty(store.ListWorkspaces());
        Assert.Null(store.GetActiveWorkspaceId());
        Assert.False(File.Exists(path));
    }
}
