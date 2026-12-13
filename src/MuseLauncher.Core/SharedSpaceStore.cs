using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MuseLauncher.Core;

public sealed record SharedWorkspaceInfo(
    string Id,
    string Name,
    IReadOnlyList<long> BoundAccountIds,
    IReadOnlyList<string> BoundAccountNames,
    long CreatedAtMs,
    long UpdatedAtMs,
    int ItemCount,
    long TotalBytes);

public sealed record SharedArtifactItem(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("fileName")] string FileName,
    [property: JsonPropertyName("storedName")] string StoredName,
    [property: JsonPropertyName("mimeType")] string MimeType,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("sizeBytes")] long SizeBytes,
    [property: JsonPropertyName("sourceAccountId")] long SourceAccountId,
    [property: JsonPropertyName("sourceAccountName")] string SourceAccountName,
    [property: JsonPropertyName("summary")] string Summary,
    [property: JsonPropertyName("createdAtMs")] long CreatedAtMs);

public sealed class SharedWorkspaceManifest
{
    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion { get; set; } = SharedSpaceStore.CurrentSchemaVersion;

    [JsonPropertyName("workspaceId")]
    public string WorkspaceId { get; set; } = "";

    [JsonPropertyName("workspaceName")]
    public string WorkspaceName { get; set; } = "";

    [JsonPropertyName("boundAccountIds")]
    public List<long> BoundAccountIds { get; set; } = new();

    [JsonPropertyName("boundAccountNames")]
    public List<string> BoundAccountNames { get; set; } = new();

    [JsonPropertyName("createdAtMs")]
    public long CreatedAtMs { get; set; }

    [JsonPropertyName("updatedAtMs")]
    public long UpdatedAtMs { get; set; }

    [JsonPropertyName("items")]
    public List<SharedArtifactItem> Items { get; set; } = new();
}

public sealed record SharedFeedPayload(
    string FilePath,
    string DisplayFileName,
    bool IsBundleZip,
    int ItemCount,
    string HandoffPrompt,
    IReadOnlyList<SharedArtifactItem> Items);

/// <summary>
/// 跨账号本地共享区核心存储（零登录、零服务器，Windows 与 Android 共享 manifest.json v1 与 .musespace.zip 协议）。
/// 强隔离约束：每个项目必须在创建/导入时显式指定参与账号列表，创建后参与账号集合永久锁定不可修改（仅允许删除项目重建）。
/// </summary>
public sealed class SharedSpaceStore
{
    public const int CurrentSchemaVersion = 1;
    public const string DefaultWorkspaceNameZh = "共享项目";
    public const int MaxArchiveEntries = 500;
    public const long MaxSingleFileBytes = 256L * 1024 * 1024;
    public const long MaxTotalArchiveBytes = 1024L * 1024 * 1024;
    private const long BundleRetentionMs = 24L * 60 * 60 * 1000;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
    };

    private readonly object gate = new();
    private readonly string rootDir;
    private readonly string workspacesDir;
    private readonly string bundlesDir;
    private readonly string indexPath;

    public string RootDirectory => rootDir;

    public SharedSpaceStore(string rootDirectory)
    {
        if (string.IsNullOrWhiteSpace(rootDirectory))
            throw new ArgumentException("共享区目录不能为空", nameof(rootDirectory));
        rootDir = Path.GetFullPath(rootDirectory);
        workspacesDir = Path.Combine(rootDir, "workspaces");
        bundlesDir = Path.Combine(rootDir, "bundles");
        indexPath = Path.Combine(rootDir, "workspaces.json");
        Directory.CreateDirectory(workspacesDir);
        Directory.CreateDirectory(bundlesDir);
    }

    public static string DefaultRootDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MuseLauncher", "SharedSpace");

    public string? GetActiveWorkspaceId()
    {
        lock (gate)
        {
            var index = LoadIndexNoLock();
            if (index.Workspaces.Count == 0) return null;
            var match = index.Workspaces.FirstOrDefault(w => string.Equals(w.Id, index.ActiveWorkspaceId, StringComparison.Ordinal));
            return match?.Id ?? index.Workspaces[0].Id;
        }
    }

    public void SetActiveWorkspace(string workspaceId)
    {
        lock (gate)
        {
            var index = LoadIndexNoLock();
            if (!index.Workspaces.Any(w => string.Equals(w.Id, workspaceId, StringComparison.Ordinal)))
                throw new InvalidOperationException("目标共享项目不存在");
            index.ActiveWorkspaceId = workspaceId;
            SaveIndexNoLock(index);
        }
    }

    public IReadOnlyList<SharedWorkspaceInfo> ListWorkspaces()
    {
        lock (gate)
        {
            var index = LoadIndexNoLock();
            return index.Workspaces.Select(BuildInfoNoLock).ToArray();
        }
    }

    /// <summary>
    /// 创建新项目并永久锁定参与账号集合（必须至少指定 1 个有效账号 ID，创建后不支持修改，仅允许删除）。
    /// </summary>
    public SharedWorkspaceInfo CreateWorkspace(
        string name,
        IReadOnlyCollection<long> boundAccountIds,
        IReadOnlyDictionary<long, string>? accountNames = null)
    {
        var (normalizedIds, normalizedNames) = NormalizeBoundAccounts(boundAccountIds, accountNames);
        lock (gate)
        {
            var index = LoadIndexNoLock();
            var now = NowMs();
            var entry = new WorkspaceIndexEntry
            {
                Id = GenerateId("ws"),
                Name = SanitizeWorkspaceName(name),
                BoundAccountIds = normalizedIds,
                BoundAccountNames = normalizedNames,
                CreatedAtMs = now,
                UpdatedAtMs = now,
            };
            EnsureWorkspaceFilesNoLock(entry);
            index.Workspaces.Add(entry);
            index.ActiveWorkspaceId = entry.Id;
            SaveIndexNoLock(index);
            return BuildInfoNoLock(entry);
        }
    }

    public SharedWorkspaceInfo RenameWorkspace(string workspaceId, string newName)
    {
        lock (gate)
        {
            var index = LoadIndexNoLock();
            var entry = FindWorkspaceNoLock(index, workspaceId);
            entry.Name = SanitizeWorkspaceName(newName);
            entry.UpdatedAtMs = NowMs();
            var manifest = LoadManifestNoLock(entry);
            manifest.WorkspaceName = entry.Name;
            manifest.UpdatedAtMs = entry.UpdatedAtMs;
            SaveManifestNoLock(entry.Id, manifest);
            SaveIndexNoLock(index);
            return BuildInfoNoLock(entry);
        }
    }

    public bool IsAccountBound(string workspaceId, long accountId)
    {
        if (string.IsNullOrWhiteSpace(workspaceId) || accountId <= 0) return false;
        lock (gate)
        {
            var index = LoadIndexNoLock();
            var entry = index.Workspaces.FirstOrDefault(w => string.Equals(w.Id, workspaceId, StringComparison.Ordinal));
            return entry != null && IsAccountBoundNoLock(entry, accountId);
        }
    }

    public void EnsureAccountBound(string workspaceId, long accountId)
    {
        lock (gate)
        {
            var index = LoadIndexNoLock();
            var entry = FindWorkspaceNoLock(index, workspaceId);
            EnsureAccountBoundNoLock(entry, accountId);
        }
    }

    public void ClearWorkspace(string workspaceId)
    {
        lock (gate)
        {
            var index = LoadIndexNoLock();
            var entry = FindWorkspaceNoLock(index, workspaceId);
            var filesDir = WorkspaceFilesDir(entry.Id);
            if (Directory.Exists(filesDir))
            {
                foreach (var file in Directory.EnumerateFiles(filesDir))
                {
                    try { File.Delete(file); } catch { }
                }
            }
            Directory.CreateDirectory(filesDir);
            var now = NowMs();
            entry.UpdatedAtMs = now;
            var manifest = LoadManifestNoLock(entry);
            manifest.Items.Clear();
            manifest.UpdatedAtMs = now;
            SaveManifestNoLock(entry.Id, manifest);
            SaveIndexNoLock(index);
        }
    }

    /// <summary>永久删除整个共享项目及其内所有共享文件（唯一可解除账号绑定的方式）。</summary>
    public void DeleteWorkspace(string workspaceId)
    {
        lock (gate)
        {
            var index = LoadIndexNoLock();
            var entry = FindWorkspaceNoLock(index, workspaceId);
            index.Workspaces.Remove(entry);
            var dir = WorkspaceDir(entry.Id);
            try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { }

            if (index.Workspaces.Count == 0)
            {
                index.ActiveWorkspaceId = "";
            }
            else if (string.Equals(index.ActiveWorkspaceId, entry.Id, StringComparison.Ordinal))
            {
                index.ActiveWorkspaceId = index.Workspaces[0].Id;
            }
            SaveIndexNoLock(index);
        }
    }

    public string GetWorkspaceDirectory(string workspaceId)
    {
        lock (gate)
        {
            var index = LoadIndexNoLock();
            var entry = FindWorkspaceNoLock(index, workspaceId);
            return WorkspaceDir(entry.Id);
        }
    }

    public SharedWorkspaceInfo? GetWorkspaceInfo(string workspaceId)
    {
        if (string.IsNullOrWhiteSpace(workspaceId)) return null;
        lock (gate)
        {
            var index = LoadIndexNoLock();
            var entry = index.Workspaces.FirstOrDefault(w => string.Equals(w.Id, workspaceId, StringComparison.Ordinal));
            return entry == null ? null : BuildInfoNoLock(entry);
        }
    }

    public SharedWorkspaceManifest GetManifest(string workspaceId)
    {
        lock (gate)
        {
            var index = LoadIndexNoLock();
            var entry = FindWorkspaceNoLock(index, workspaceId);
            return LoadManifestNoLock(entry);
        }
    }

    public string? GetArtifactFilePath(string workspaceId, string itemId)
    {
        lock (gate)
        {
            var index = LoadIndexNoLock();
            var entry = index.Workspaces.FirstOrDefault(w => string.Equals(w.Id, workspaceId, StringComparison.Ordinal));
            if (entry == null) return null;
            var manifest = LoadManifestNoLock(entry);
            var item = manifest.Items.FirstOrDefault(i => string.Equals(i.Id, itemId, StringComparison.Ordinal));
            if (item == null || !IsSafeSingleSegment(item.StoredName)) return null;
            var path = Path.Combine(WorkspaceFilesDir(entry.Id), item.StoredName);
            return File.Exists(path) ? path : null;
        }
    }

    public SharedArtifactItem AddFile(
        string workspaceId,
        string sourceFilePath,
        long sourceAccountId,
        string? sourceAccountName = null,
        string? summary = null,
        string? displayFileName = null)
    {
        if (string.IsNullOrWhiteSpace(sourceFilePath) || !File.Exists(sourceFilePath))
            throw new FileNotFoundException("待加入共享区的源文件不存在", sourceFilePath);

        var fi = new FileInfo(sourceFilePath);
        if (fi.Length > MaxSingleFileBytes)
            throw new InvalidDataException($"单个文件超过上限 ({FormatByteSize(MaxSingleFileBytes)})");

        lock (gate)
        {
            var index = LoadIndexNoLock();
            var entry = FindWorkspaceNoLock(index, workspaceId);
            EnsureAccountBoundNoLock(entry, sourceAccountId);
            EnsureWorkspaceFilesNoLock(entry);

            var cleanName = SanitizeDisplayFileName(displayFileName ?? Path.GetFileName(sourceFilePath), "artifact.bin");
            var itemId = GenerateId("it");
            var storedName = BuildSafeStoredName(itemId, cleanName);
            var destPath = Path.Combine(WorkspaceFilesDir(entry.Id), storedName);
            File.Copy(sourceFilePath, destPath, overwrite: true);

            var actualSize = new FileInfo(destPath).Length;
            var mime = GuessMimeType(cleanName);
            var kind = ClassifyKind(cleanName, mime);
            var now = NowMs();
            var resolvedSummary = !string.IsNullOrWhiteSpace(summary)
                ? SummarizeText(summary, 100)
                : TryExtractFileSummary(destPath, kind);

            var item = new SharedArtifactItem(
                Id: itemId,
                FileName: cleanName,
                StoredName: storedName,
                MimeType: mime,
                Kind: kind,
                SizeBytes: actualSize,
                SourceAccountId: sourceAccountId,
                SourceAccountName: (sourceAccountName ?? "").Trim(),
                Summary: resolvedSummary,
                CreatedAtMs: now);

            var manifest = LoadManifestNoLock(entry);
            manifest.Items.Insert(0, item);
            manifest.UpdatedAtMs = now;
            entry.UpdatedAtMs = now;
            SaveManifestNoLock(entry.Id, manifest);
            SaveIndexNoLock(index);
            return item;
        }
    }

    public SharedArtifactItem AddNoteText(
        string workspaceId,
        string textContent,
        long sourceAccountId,
        string? title = null,
        string? sourceAccountName = null)
    {
        if (string.IsNullOrWhiteSpace(textContent))
            throw new ArgumentException("文本内容为空，无法存入共享区", nameof(textContent));

        var trimmed = textContent.Trim();
        var isJson = LooksLikeJson(trimmed);
        var ext = isJson ? ".json" : ".md";
        var baseTitle = string.IsNullOrWhiteSpace(title)
            ? DeriveTitleFromText(trimmed, isJson ? "data" : "note")
            : title.Trim();
        if (!baseTitle.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
            baseTitle += ext;

        lock (gate)
        {
            var index = LoadIndexNoLock();
            var entry = FindWorkspaceNoLock(index, workspaceId);
            EnsureAccountBoundNoLock(entry, sourceAccountId);
            EnsureWorkspaceFilesNoLock(entry);

            var cleanName = SanitizeDisplayFileName(baseTitle, isJson ? "data.json" : "note.md");
            var itemId = GenerateId("it");
            var storedName = BuildSafeStoredName(itemId, cleanName);
            var destPath = Path.Combine(WorkspaceFilesDir(entry.Id), storedName);
            var bytes = Encoding.UTF8.GetBytes(textContent);
            if (bytes.LongLength > MaxSingleFileBytes)
                throw new InvalidDataException($"文本超过单文件上限 ({FormatByteSize(MaxSingleFileBytes)})");
            AtomicWriteBytes(destPath, bytes);

            var now = NowMs();
            var item = new SharedArtifactItem(
                Id: itemId,
                FileName: cleanName,
                StoredName: storedName,
                MimeType: isJson ? "application/json" : "text/markdown",
                Kind: isJson ? "json" : "note",
                SizeBytes: bytes.LongLength,
                SourceAccountId: sourceAccountId,
                SourceAccountName: (sourceAccountName ?? "").Trim(),
                Summary: SummarizeText(trimmed, 90),
                CreatedAtMs: now);

            var manifest = LoadManifestNoLock(entry);
            manifest.Items.Insert(0, item);
            manifest.UpdatedAtMs = now;
            entry.UpdatedAtMs = now;
            SaveManifestNoLock(entry.Id, manifest);
            SaveIndexNoLock(index);
            return item;
        }
    }

    public bool RemoveItem(string workspaceId, string itemId)
    {
        lock (gate)
        {
            var index = LoadIndexNoLock();
            var entry = FindWorkspaceNoLock(index, workspaceId);
            var manifest = LoadManifestNoLock(entry);
            var idx = manifest.Items.FindIndex(i => string.Equals(i.Id, itemId, StringComparison.Ordinal));
            if (idx < 0) return false;

            var removed = manifest.Items[idx];
            manifest.Items.RemoveAt(idx);
            if (IsSafeSingleSegment(removed.StoredName))
            {
                var path = Path.Combine(WorkspaceFilesDir(entry.Id), removed.StoredName);
                try { if (File.Exists(path)) File.Delete(path); } catch { }
            }
            var now = NowMs();
            manifest.UpdatedAtMs = now;
            entry.UpdatedAtMs = now;
            SaveManifestNoLock(entry.Id, manifest);
            SaveIndexNoLock(index);
            return true;
        }
    }

    /// <summary>
    /// 准备投喂载荷（强校验 targetAccountId 属于该项目绑定账号）：
    /// 单文件直接暂存为干净原名；多文件自动打成包含 manifest.json 与 README_HANDOFF.txt 的 ZIP。
    /// </summary>
    public SharedFeedPayload PrepareFeedPayload(
        string workspaceId,
        long targetAccountId,
        IReadOnlyCollection<string>? selectedItemIds,
        bool chinesePrompt = true)
    {
        lock (gate)
        {
            PruneOldBundlesNoLock();
            var index = LoadIndexNoLock();
            var entry = FindWorkspaceNoLock(index, workspaceId);
            EnsureAccountBoundNoLock(entry, targetAccountId);
            var manifest = LoadManifestNoLock(entry);

            List<SharedArtifactItem> picked;
            if (selectedItemIds == null || selectedItemIds.Count == 0)
            {
                picked = manifest.Items.ToList();
            }
            else
            {
                var wanted = new HashSet<string>(selectedItemIds, StringComparer.Ordinal);
                picked = manifest.Items.Where(i => wanted.Contains(i.Id)).ToList();
            }

            var resolved = new List<(SharedArtifactItem Item, string FullPath)>();
            foreach (var item in picked)
            {
                if (!IsSafeSingleSegment(item.StoredName)) continue;
                var full = Path.Combine(WorkspaceFilesDir(entry.Id), item.StoredName);
                if (File.Exists(full)) resolved.Add((item, full));
            }
            if (resolved.Count == 0)
                throw new InvalidOperationException("所选共享区文件不存在或项目为空");

            Directory.CreateDirectory(bundlesDir);
            var stamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);

            if (resolved.Count == 1)
            {
                var (item, fullPath) = resolved[0];
                var stageDir = Path.Combine(bundlesDir, "single_" + stamp + "_" + RandomHex(4));
                Directory.CreateDirectory(stageDir);
                var cleanName = SanitizeDisplayFileName(item.FileName, "artifact.bin");
                var stagedFile = Path.Combine(stageDir, cleanName);
                File.Copy(fullPath, stagedFile, overwrite: true);
                var prompt = BuildSingleFilePrompt(entry.Name, item, chinesePrompt);
                return new SharedFeedPayload(stagedFile, cleanName, false, 1, prompt, new[] { item });
            }

            var wsSlug = SanitizeSlug(entry.Name, "shared_space");
            var zipName = $"{wsSlug}_bundle_{stamp}.zip";
            var zipPath = Path.Combine(bundlesDir, zipName);
            var tmpZip = zipPath + ".tmp";
            if (File.Exists(tmpZip)) File.Delete(tmpZip);

            var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var bundleManifest = new SharedWorkspaceManifest
            {
                SchemaVersion = CurrentSchemaVersion,
                WorkspaceId = entry.Id,
                WorkspaceName = entry.Name,
                BoundAccountIds = new List<long>(entry.BoundAccountIds),
                BoundAccountNames = new List<string>(entry.BoundAccountNames),
                CreatedAtMs = entry.CreatedAtMs,
                UpdatedAtMs = NowMs(),
                Items = new List<SharedArtifactItem>(resolved.Count),
            };
            var handoffText = new StringBuilder();
            handoffText.AppendLine($"Workspace: {entry.Name} ({entry.Id})");
            handoffText.AppendLine($"BoundAccounts: {string.Join(", ", entry.BoundAccountNames)}");
            handoffText.AppendLine($"ExportedAtUtc: {DateTimeOffset.UtcNow:O}");
            handoffText.AppendLine($"ItemCount: {resolved.Count}");
            handoffText.AppendLine();
            handoffText.AppendLine("Files:");

            try
            {
                using (var archive = ZipFile.Open(tmpZip, ZipArchiveMode.Create))
                {
                    foreach (var (item, fullPath) in resolved)
                    {
                        var cleanEntryName = DeduplicateEntryName(
                            SanitizeDisplayFileName(item.FileName, "artifact.bin"), usedNames);
                        archive.CreateEntryFromFile(fullPath, "files/" + cleanEntryName, CompressionLevel.Optimal);
                        bundleManifest.Items.Add(item with { StoredName = cleanEntryName });
                        var src = string.IsNullOrWhiteSpace(item.SourceAccountName) ? "-" : item.SourceAccountName;
                        handoffText.AppendLine($"- files/{cleanEntryName}  [{item.Kind}, {FormatByteSize(item.SizeBytes)}, from={src}]");
                        if (!string.IsNullOrWhiteSpace(item.Summary))
                            handoffText.AppendLine($"  Summary: {item.Summary}");
                    }

                    WriteTextEntry(archive, "manifest.json", JsonSerializer.Serialize(bundleManifest, JsonOptions));
                    WriteTextEntry(archive, "README_HANDOFF.txt", handoffText.ToString());
                }
                File.Move(tmpZip, zipPath, overwrite: true);
            }
            catch
            {
                try { if (File.Exists(tmpZip)) File.Delete(tmpZip); } catch { }
                throw;
            }

            var multiPrompt = BuildMultiFilePrompt(entry.Name, zipName, bundleManifest.Items, chinesePrompt);
            return new SharedFeedPayload(zipPath, zipName, true, bundleManifest.Items.Count, multiPrompt, bundleManifest.Items);
        }
    }

    /// <summary>导出跨端兼容的 .musespace.zip 归档（Windows 与 Android 通用）。</summary>
    public void ExportWorkspaceArchive(string workspaceId, string destinationZipPath)
    {
        if (string.IsNullOrWhiteSpace(destinationZipPath))
            throw new ArgumentException("导出路径不能为空", nameof(destinationZipPath));

        lock (gate)
        {
            var index = LoadIndexNoLock();
            var entry = FindWorkspaceNoLock(index, workspaceId);
            var manifest = LoadManifestNoLock(entry);

            var destFull = Path.GetFullPath(destinationZipPath);
            var parent = Path.GetDirectoryName(destFull);
            if (!string.IsNullOrWhiteSpace(parent)) Directory.CreateDirectory(parent);

            var tmpPath = destFull + ".tmp." + RandomHex(4);
            var exportedManifest = new SharedWorkspaceManifest
            {
                SchemaVersion = CurrentSchemaVersion,
                WorkspaceId = entry.Id,
                WorkspaceName = entry.Name,
                BoundAccountIds = new List<long>(entry.BoundAccountIds),
                BoundAccountNames = new List<string>(entry.BoundAccountNames),
                CreatedAtMs = entry.CreatedAtMs,
                UpdatedAtMs = manifest.UpdatedAtMs,
                Items = new List<SharedArtifactItem>(),
            };

            try
            {
                using (var archive = ZipFile.Open(tmpPath, ZipArchiveMode.Create))
                {
                    foreach (var item in manifest.Items)
                    {
                        if (!IsSafeSingleSegment(item.StoredName)) continue;
                        var src = Path.Combine(WorkspaceFilesDir(entry.Id), item.StoredName);
                        if (!File.Exists(src)) continue;
                        archive.CreateEntryFromFile(src, "files/" + item.StoredName, CompressionLevel.Optimal);
                        exportedManifest.Items.Add(item with { SizeBytes = new FileInfo(src).Length });
                    }
                    WriteTextEntry(archive, "manifest.json", JsonSerializer.Serialize(exportedManifest, JsonOptions));
                    var wfPath = Path.Combine(WorkspaceDir(entry.Id), "workflow.json");
                    if (File.Exists(wfPath))
                        archive.CreateEntryFromFile(wfPath, "workflow.json", CompressionLevel.Optimal);
                }
                File.Move(tmpPath, destFull, overwrite: true);
            }
            catch
            {
                try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
                throw;
            }
        }
    }

    /// <summary>
    /// 导入 .musespace.zip 归档（安全防护 Zip-Slip 与体积超限；始终追加为新项目，并按用户本次勾选的本机参与账号永久锁定）。
    /// </summary>
    public SharedWorkspaceInfo ImportWorkspaceArchive(
        string sourceZipPath,
        IReadOnlyCollection<long> boundAccountIds,
        IReadOnlyDictionary<long, string>? accountNames = null,
        string? overrideName = null)
    {
        if (string.IsNullOrWhiteSpace(sourceZipPath) || !File.Exists(sourceZipPath))
            throw new FileNotFoundException("待导入的共享区归档文件不存在", sourceZipPath);

        var (normalizedIds, normalizedNames) = NormalizeBoundAccounts(boundAccountIds, accountNames);

        lock (gate)
        {
            var newId = GenerateId("ws");
            var targetDir = WorkspaceDir(newId);
            var targetFilesDir = WorkspaceFilesDir(newId);
            Directory.CreateDirectory(targetFilesDir);

            try
            {
                using var archive = ZipFile.OpenRead(sourceZipPath);
                if (archive.Entries.Count == 0 || archive.Entries.Count > MaxArchiveEntries)
                    throw new InvalidDataException($"归档条目数不合法（上限 {MaxArchiveEntries}）");

                ZipArchiveEntry? manifestEntry = null;
                ZipArchiveEntry? workflowEntry = null;
                var fileEntries = new Dictionary<string, ZipArchiveEntry>(StringComparer.Ordinal);
                long declaredTotal = 0;

                foreach (var zEntry in archive.Entries)
                {
                    var normalized = NormalizeSafeZipEntryName(zEntry.FullName);
                    if (string.IsNullOrEmpty(normalized)) continue;
                    if (zEntry.Length > MaxSingleFileBytes)
                        throw new InvalidDataException("归档内包含超过单文件上限的条目");
                    declaredTotal = checked(declaredTotal + zEntry.Length);
                    if (declaredTotal > MaxTotalArchiveBytes)
                        throw new InvalidDataException("归档解压总大小超过安全上限");

                    if (string.Equals(normalized, "manifest.json", StringComparison.Ordinal))
                    {
                        manifestEntry = zEntry;
                    }
                    else if (string.Equals(normalized, "workflow.json", StringComparison.Ordinal))
                    {
                        workflowEntry = zEntry;
                    }
                    else if (normalized.StartsWith("files/", StringComparison.Ordinal))
                    {
                        var seg = normalized["files/".Length..];
                        if (!IsSafeSingleSegment(seg))
                            throw new InvalidDataException("归档内包含非法文件路径: " + zEntry.FullName);
                        fileEntries[seg] = zEntry;
                    }
                }

                if (manifestEntry == null)
                    throw new InvalidDataException("归档缺少 manifest.json，不是有效的 .musespace.zip 文件");

                SharedWorkspaceManifest? imported;
                using (var ms = new MemoryStream())
                {
                    CopyBounded(manifestEntry.Open(), ms, 8L * 1024 * 1024);
                    imported = JsonSerializer.Deserialize<SharedWorkspaceManifest>(ms.ToArray(), JsonOptions);
                }

                if (imported == null || imported.SchemaVersion != CurrentSchemaVersion)
                    throw new InvalidDataException("不支持的共享区清单版本");

                var now = NowMs();
                var wsName = SanitizeWorkspaceName(
                    !string.IsNullOrWhiteSpace(overrideName) ? overrideName : imported.WorkspaceName);

                var rebuiltItems = new List<SharedArtifactItem>();
                var itemIdMap = new Dictionary<string, string>(StringComparer.Ordinal);
                long totalCopied = 0;
                foreach (var item in imported.Items ?? new List<SharedArtifactItem>())
                {
                    if (item == null || string.IsNullOrWhiteSpace(item.StoredName)) continue;
                    if (!IsSafeSingleSegment(item.StoredName))
                        throw new InvalidDataException("清单包含不安全文件名: " + item.StoredName);
                    if (!fileEntries.TryGetValue(item.StoredName, out var fileEntry))
                        throw new InvalidDataException("归档缺少清单引用的文件: " + item.StoredName);

                    var newItemId = GenerateId("it");
                    if (!string.IsNullOrWhiteSpace(item.Id)) itemIdMap[item.Id] = newItemId;
                    var cleanDisplay = SanitizeDisplayFileName(item.FileName, item.StoredName);
                    var newStored = BuildSafeStoredName(newItemId, cleanDisplay);
                    var destPath = Path.Combine(targetFilesDir, newStored);

                    long written;
                    using (var srcStream = fileEntry.Open())
                    using (var dstStream = File.Create(destPath))
                    {
                        written = CopyBounded(srcStream, dstStream, MaxSingleFileBytes);
                    }
                    totalCopied = checked(totalCopied + written);
                    if (totalCopied > MaxTotalArchiveBytes)
                        throw new InvalidDataException("归档实际解压体积超过安全上限");

                    var mime = string.IsNullOrWhiteSpace(item.MimeType) ? GuessMimeType(cleanDisplay) : item.MimeType.Trim();
                    var kind = string.IsNullOrWhiteSpace(item.Kind) ? ClassifyKind(cleanDisplay, mime) : item.Kind.Trim();
                    rebuiltItems.Add(new SharedArtifactItem(
                        Id: newItemId,
                        FileName: cleanDisplay,
                        StoredName: newStored,
                        MimeType: mime,
                        Kind: kind,
                        SizeBytes: written,
                        SourceAccountId: Math.Max(0, item.SourceAccountId),
                        SourceAccountName: (item.SourceAccountName ?? "").Trim(),
                        Summary: SummarizeText(item.Summary ?? "", 100),
                        CreatedAtMs: item.CreatedAtMs > 0 ? item.CreatedAtMs : now));
                }

                var finalManifest = new SharedWorkspaceManifest
                {
                    SchemaVersion = CurrentSchemaVersion,
                    WorkspaceId = newId,
                    WorkspaceName = wsName,
                    BoundAccountIds = normalizedIds,
                    BoundAccountNames = normalizedNames,
                    CreatedAtMs = imported.CreatedAtMs > 0 ? imported.CreatedAtMs : now,
                    UpdatedAtMs = now,
                    Items = rebuiltItems,
                };
                SaveManifestNoLock(newId, finalManifest);
                if (workflowEntry != null)
                {
                    using var wfMs = new MemoryStream();
                    CopyBounded(workflowEntry.Open(), wfMs, 8L * 1024 * 1024);
                    var rewrittenWf = WorkflowEngine.RewriteImportedWorkflowJson(
                        Encoding.UTF8.GetString(wfMs.ToArray()), newId, normalizedIds, itemIdMap);
                    if (!string.IsNullOrWhiteSpace(rewrittenWf))
                        AtomicWriteBytes(Path.Combine(targetDir, "workflow.json"), Encoding.UTF8.GetBytes(rewrittenWf));
                }

                var index = LoadIndexNoLock();
                var entry = new WorkspaceIndexEntry
                {
                    Id = newId,
                    Name = wsName,
                    BoundAccountIds = normalizedIds,
                    BoundAccountNames = normalizedNames,
                    CreatedAtMs = finalManifest.CreatedAtMs,
                    UpdatedAtMs = now,
                };
                index.Workspaces.Add(entry);
                index.ActiveWorkspaceId = newId;
                SaveIndexNoLock(index);
                return BuildInfoNoLock(entry);
            }
            catch
            {
                try { if (Directory.Exists(targetDir)) Directory.Delete(targetDir, recursive: true); } catch { }
                throw;
            }
        }
    }

    // ===== 静态辅助方法 =====

    public static (List<long> Ids, List<string> Names) NormalizeBoundAccounts(
        IReadOnlyCollection<long>? accountIds,
        IReadOnlyDictionary<long, string>? accountNames = null)
    {
        if (accountIds == null || accountIds.Count == 0)
            throw new ArgumentException("新建共享项目必须至少选择 1 个参与账号", nameof(accountIds));

        var sortedIds = accountIds.Where(id => id > 0).Distinct().OrderBy(id => id).ToList();
        if (sortedIds.Count == 0)
            throw new ArgumentException("新建共享项目必须至少选择 1 个有效账号", nameof(accountIds));

        var names = new List<string>(sortedIds.Count);
        foreach (var id in sortedIds)
        {
            var resolved = accountNames != null && accountNames.TryGetValue(id, out var n) && !string.IsNullOrWhiteSpace(n)
                ? n.Trim()
                : "Muse " + id;
            names.Add(resolved);
        }
        return (sortedIds, names);
    }

    public static bool LooksLikeJson(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var t = raw.Trim();
        if (!((t.StartsWith('{') && t.EndsWith('}')) || (t.StartsWith('[') && t.EndsWith(']'))))
            return false;
        try
        {
            using var _ = JsonDocument.Parse(t);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public static string SanitizeWorkspaceName(string? raw)
    {
        var cleaned = CollapseWhitespace(raw ?? "");
        if (string.IsNullOrEmpty(cleaned)) return DefaultWorkspaceNameZh;
        return cleaned.Length > 40 ? cleaned[..40] : cleaned;
    }

    public static string SanitizeDisplayFileName(string? raw, string fallback)
    {
        var name = (raw ?? "").Trim();
        var slashIdx = Math.Max(name.LastIndexOf('/'), name.LastIndexOf('\\'));
        if (slashIdx >= 0) name = name[(slashIdx + 1)..];
        var sb = new StringBuilder(name.Length);
        foreach (var ch in name)
        {
            if (char.IsControl(ch) || ch is '/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|')
                sb.Append('_');
            else
                sb.Append(ch);
        }
        var result = sb.ToString().Trim().Trim('.');
        if (string.IsNullOrWhiteSpace(result) || result is "." or "..") return fallback;
        if (result.Length > 96)
        {
            var ext = Path.GetExtension(result);
            if (ext.Length > 16) ext = "";
            var stem = result[..Math.Max(1, 96 - ext.Length)];
            result = stem + ext;
        }
        return result;
    }

    public static string BuildSafeStoredName(string itemId, string displayFileName)
    {
        var ext = Path.GetExtension(displayFileName ?? "");
        if (ext.Length > 16 || !ext.All(c => char.IsLetterOrDigit(c) || c == '.')) ext = "";
        var stem = Path.GetFileNameWithoutExtension(displayFileName ?? "");
        var sb = new StringBuilder();
        foreach (var ch in stem)
        {
            if ((ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z') || (ch >= '0' && ch <= '9') || ch is '-' or '_')
                sb.Append(ch);
            else if (ch is ' ' or '.')
                sb.Append('_');
        }
        var safeStem = sb.ToString().Trim('_');
        if (safeStem.Length > 48) safeStem = safeStem[..48];
        if (string.IsNullOrEmpty(safeStem)) safeStem = "file";
        return $"{itemId}_{safeStem}{ext.ToLowerInvariant()}";
    }

    public static bool IsSafeSingleSegment(string? segment)
    {
        if (string.IsNullOrWhiteSpace(segment)) return false;
        if (segment is "." or "..") return false;
        if (segment.Contains('/') || segment.Contains('\\') || segment.Contains("..")) return false;
        if (segment.Any(char.IsControl)) return false;
        return segment.Length <= 140;
    }

    public static string ClassifyKind(string? fileName, string? mimeType)
    {
        var ext = Path.GetExtension(fileName ?? "").ToLowerInvariant();
        var mime = (mimeType ?? "").ToLowerInvariant();
        if (mime.StartsWith("image/") || ext is ".png" or ".jpg" or ".jpeg" or ".webp" or ".gif" or ".bmp" or ".svg" or ".heic" or ".avif")
            return "image";
        if (mime.StartsWith("video/") || ext is ".mp4" or ".mov" or ".webm" or ".mkv" or ".avi" or ".m4v")
            return "video";
        if (mime.StartsWith("audio/") || ext is ".mp3" or ".wav" or ".m4a" or ".ogg" or ".flac" or ".aac")
            return "audio";
        if (ext == ".json" || mime == "application/json")
            return "json";
        if (ext is ".md" or ".txt" or ".log")
            return "note";
        if (ext is ".cs" or ".java" or ".kt" or ".py" or ".js" or ".ts" or ".tsx" or ".jsx" or ".go" or ".rs" or ".cpp" or ".c" or ".h" or ".html" or ".css" or ".xml" or ".yaml" or ".yml" or ".sql" or ".sh" or ".ps1")
            return "code";
        if (ext is ".pdf" or ".doc" or ".docx" or ".xls" or ".xlsx" or ".ppt" or ".pptx" or ".csv")
            return "document";
        if (ext is ".zip" or ".tar" or ".gz" or ".7z" or ".rar")
            return "archive";
        return "file";
    }

    public static string GuessMimeType(string? fileName) => Path.GetExtension(fileName ?? "").ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".webp" => "image/webp",
        ".gif" => "image/gif",
        ".svg" => "image/svg+xml",
        ".bmp" => "image/bmp",
        ".mp4" or ".m4v" => "video/mp4",
        ".webm" => "video/webm",
        ".mov" => "video/quicktime",
        ".mp3" => "audio/mpeg",
        ".wav" => "audio/wav",
        ".json" => "application/json",
        ".md" => "text/markdown",
        ".txt" or ".log" => "text/plain",
        ".csv" => "text/csv",
        ".pdf" => "application/pdf",
        ".zip" => "application/zip",
        ".html" or ".htm" => "text/html",
        ".xml" => "application/xml",
        _ => "application/octet-stream",
    };

    public static string FormatByteSize(long bytes)
    {
        if (bytes < 1024) return bytes + " B";
        if (bytes < 1024L * 1024) return (bytes / 1024.0).ToString("0.#", CultureInfo.InvariantCulture) + " KB";
        if (bytes < 1024L * 1024 * 1024) return (bytes / (1024.0 * 1024.0)).ToString("0.##", CultureInfo.InvariantCulture) + " MB";
        return (bytes / (1024.0 * 1024.0 * 1024.0)).ToString("0.##", CultureInfo.InvariantCulture) + " GB";
    }

    public static string SummarizeText(string raw, int maxChars)
    {
        var clean = CollapseWhitespace(raw);
        if (clean.Length <= maxChars) return clean;
        return clean[..Math.Max(1, maxChars - 1)] + "…";
    }

    // ===== 内部实现 =====

    private static bool IsAccountBoundNoLock(WorkspaceIndexEntry entry, long accountId)
        => accountId > 0 && entry.BoundAccountIds != null && entry.BoundAccountIds.Contains(accountId);

    private static void EnsureAccountBoundNoLock(WorkspaceIndexEntry entry, long accountId)
    {
        if (!IsAccountBoundNoLock(entry, accountId))
            throw new UnauthorizedAccessException($"账号 #{accountId} 未绑定到项目「{entry.Name}」，项目创建后不可变更参与账号");
    }

    private string WorkspaceDir(string id) => Path.Combine(workspacesDir, id);
    private string WorkspaceFilesDir(string id) => Path.Combine(workspacesDir, id, "files");
    private string ManifestPath(string id) => Path.Combine(workspacesDir, id, "manifest.json");

    private void EnsureWorkspaceFilesNoLock(WorkspaceIndexEntry entry)
    {
        Directory.CreateDirectory(WorkspaceFilesDir(entry.Id));
        var mPath = ManifestPath(entry.Id);
        if (!File.Exists(mPath))
        {
            var manifest = new SharedWorkspaceManifest
            {
                SchemaVersion = CurrentSchemaVersion,
                WorkspaceId = entry.Id,
                WorkspaceName = entry.Name,
                BoundAccountIds = new List<long>(entry.BoundAccountIds),
                BoundAccountNames = new List<string>(entry.BoundAccountNames),
                CreatedAtMs = entry.CreatedAtMs,
                UpdatedAtMs = entry.UpdatedAtMs,
                Items = new List<SharedArtifactItem>(),
            };
            SaveManifestNoLock(entry.Id, manifest);
        }
    }

    private WorkspaceIndex LoadIndexNoLock()
    {
        if (!File.Exists(indexPath)) return new WorkspaceIndex();
        try
        {
            var json = File.ReadAllText(indexPath, Encoding.UTF8);
            var parsed = JsonSerializer.Deserialize<WorkspaceIndex>(json, JsonOptions);
            if (parsed != null)
            {
                parsed.Workspaces ??= new List<WorkspaceIndexEntry>();
                foreach (var w in parsed.Workspaces)
                {
                    w.BoundAccountIds ??= new List<long>();
                    w.BoundAccountNames ??= new List<string>();
                }
                return parsed;
            }
        }
        catch { }
        return new WorkspaceIndex();
    }

    private void SaveIndexNoLock(WorkspaceIndex index)
    {
        var json = JsonSerializer.Serialize(index, JsonOptions);
        AtomicWriteBytes(indexPath, Encoding.UTF8.GetBytes(json));
    }

    private static WorkspaceIndexEntry FindWorkspaceNoLock(WorkspaceIndex index, string workspaceId)
    {
        var found = index.Workspaces.FirstOrDefault(w => string.Equals(w.Id, workspaceId, StringComparison.Ordinal));
        if (found == null) throw new InvalidOperationException("共享项目不存在: " + workspaceId);
        return found;
    }

    private SharedWorkspaceManifest LoadManifestNoLock(WorkspaceIndexEntry entry)
    {
        EnsureWorkspaceFilesNoLock(entry);
        var path = ManifestPath(entry.Id);
        try
        {
            var json = File.ReadAllText(path, Encoding.UTF8);
            var parsed = JsonSerializer.Deserialize<SharedWorkspaceManifest>(json, JsonOptions);
            if (parsed != null)
            {
                parsed.Items ??= new List<SharedArtifactItem>();
                parsed.WorkspaceId = entry.Id;
                if (string.IsNullOrWhiteSpace(parsed.WorkspaceName)) parsed.WorkspaceName = entry.Name;
                // 绑定账号始终以索引中的不可变快照为准
                parsed.BoundAccountIds = new List<long>(entry.BoundAccountIds);
                parsed.BoundAccountNames = new List<string>(entry.BoundAccountNames);
                return parsed;
            }
        }
        catch { }
        return new SharedWorkspaceManifest
        {
            SchemaVersion = CurrentSchemaVersion,
            WorkspaceId = entry.Id,
            WorkspaceName = entry.Name,
            BoundAccountIds = new List<long>(entry.BoundAccountIds),
            BoundAccountNames = new List<string>(entry.BoundAccountNames),
            CreatedAtMs = entry.CreatedAtMs,
            UpdatedAtMs = entry.UpdatedAtMs,
            Items = new List<SharedArtifactItem>(),
        };
    }

    private void SaveManifestNoLock(string workspaceId, SharedWorkspaceManifest manifest)
    {
        Directory.CreateDirectory(WorkspaceDir(workspaceId));
        var json = JsonSerializer.Serialize(manifest, JsonOptions);
        AtomicWriteBytes(ManifestPath(workspaceId), Encoding.UTF8.GetBytes(json));
    }

    private SharedWorkspaceInfo BuildInfoNoLock(WorkspaceIndexEntry entry)
    {
        var manifest = LoadManifestNoLock(entry);
        long total = 0;
        foreach (var item in manifest.Items) total += Math.Max(0, item.SizeBytes);
        return new SharedWorkspaceInfo(
            entry.Id,
            entry.Name,
            entry.BoundAccountIds.ToArray(),
            entry.BoundAccountNames.ToArray(),
            entry.CreatedAtMs,
            Math.Max(entry.UpdatedAtMs, manifest.UpdatedAtMs),
            manifest.Items.Count,
            total);
    }

    private void PruneOldBundlesNoLock()
    {
        if (!Directory.Exists(bundlesDir)) return;
        var cutoff = DateTime.UtcNow.AddMilliseconds(-BundleRetentionMs);
        try
        {
            foreach (var file in Directory.EnumerateFiles(bundlesDir))
            {
                try { if (File.GetLastWriteTimeUtc(file) < cutoff) File.Delete(file); } catch { }
            }
            foreach (var dir in Directory.EnumerateDirectories(bundlesDir))
            {
                try { if (Directory.GetLastWriteTimeUtc(dir) < cutoff) Directory.Delete(dir, recursive: true); } catch { }
            }
        }
        catch { }
    }

    private static string BuildSingleFilePrompt(string workspaceName, SharedArtifactItem item, bool chinese)
    {
        var src = string.IsNullOrWhiteSpace(item.SourceAccountName) ? "" : item.SourceAccountName;
        if (chinese)
        {
            var fromPart = string.IsNullOrEmpty(src) ? "" : $"（来源：{src}）";
            return $"[共享区接力 · {workspaceName}] 已附上前置产物 `{item.FileName}`{fromPart}，请结合该附件继续完成后续任务。";
        }
        var fromEn = string.IsNullOrEmpty(src) ? "" : $" (from {src})";
        return $"[Shared Space · {workspaceName}] Attached upstream artifact `{item.FileName}`{fromEn}. Please inspect it and continue the task.";
    }

    private static string BuildMultiFilePrompt(string workspaceName, string zipName, IReadOnlyList<SharedArtifactItem> items, bool chinese)
    {
        var names = string.Join(", ", items.Take(5).Select(i => i.FileName));
        if (items.Count > 5) names += $" ... (+{items.Count - 5})";
        if (chinese)
            return $"[共享区接力 · {workspaceName}] 已附上打包产物 `{zipName}`（共 {items.Count} 个文件：{names}）。请先解压并阅读 `manifest.json` / `README_HANDOFF.txt`，然后基于这些前置产物继续执行任务。";
        return $"[Shared Space · {workspaceName}] Attached workspace bundle `{zipName}` ({items.Count} files: {names}). Please unzip it, read `manifest.json` / `README_HANDOFF.txt` first, and continue the task.";
    }

    private static string TryExtractFileSummary(string path, string kind)
    {
        if (kind is not ("note" or "json" or "code")) return "";
        try
        {
            using var reader = new StreamReader(path, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var buf = new char[240];
            var read = reader.Read(buf, 0, buf.Length);
            return read > 0 ? SummarizeText(new string(buf, 0, read), 90) : "";
        }
        catch
        {
            return "";
        }
    }

    private static string DeriveTitleFromText(string trimmed, string fallback)
    {
        var firstLine = trimmed.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
        firstLine = firstLine.Trim().TrimStart('#', '-', '*', '>', ' ');
        var cleaned = SanitizeSlug(firstLine, "");
        if (string.IsNullOrEmpty(cleaned))
            return $"{fallback}_{DateTime.Now:HHmmss}";
        return cleaned.Length > 28 ? cleaned[..28] : cleaned;
    }

    private static string SanitizeSlug(string raw, string fallback)
    {
        var sb = new StringBuilder();
        foreach (var ch in raw ?? "")
        {
            if (char.IsLetterOrDigit(ch) || ch is '-' or '_') sb.Append(ch);
            else if (char.IsWhiteSpace(ch) && sb.Length > 0 && sb[^1] != '_') sb.Append('_');
        }
        var s = sb.ToString().Trim('_');
        return string.IsNullOrEmpty(s) ? fallback : s;
    }

    private static string DeduplicateEntryName(string candidate, HashSet<string> used)
    {
        if (used.Add(candidate)) return candidate;
        var ext = Path.GetExtension(candidate);
        var stem = Path.GetFileNameWithoutExtension(candidate);
        for (var n = 2; n < 10000; n++)
        {
            var next = $"{stem}_{n}{ext}";
            if (used.Add(next)) return next;
        }
        var unique = $"{stem}_{RandomHex(4)}{ext}";
        used.Add(unique);
        return unique;
    }

    private static string NormalizeSafeZipEntryName(string raw)
    {
        if (string.IsNullOrEmpty(raw)) throw new InvalidDataException("归档存在空路径条目");
        if (raw.Contains('\\') || raw.StartsWith('/') || raw.Contains(':'))
            throw new InvalidDataException("归档包含非法路径分隔符或绝对路径: " + raw);
        var trimmed = raw.TrimEnd('/');
        if (string.IsNullOrEmpty(trimmed)) return "";
        if (raw.EndsWith('/')) return "";
        var segments = trimmed.Split('/');
        foreach (var seg in segments)
        {
            if (string.IsNullOrEmpty(seg) || seg is "." or ".." || seg.Any(char.IsControl))
                throw new InvalidDataException("归档包含路径穿越条目: " + raw);
        }
        return trimmed;
    }

    private static void WriteTextEntry(ZipArchive archive, string entryName, string content)
    {
        var entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
        using var stream = entry.Open();
        var bytes = Encoding.UTF8.GetBytes(content);
        stream.Write(bytes, 0, bytes.Length);
    }

    private static long CopyBounded(Stream src, Stream dst, long maxBytes)
    {
        var buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = src.Read(buffer, 0, buffer.Length)) > 0)
        {
            total += read;
            if (total > maxBytes)
                throw new InvalidDataException("归档条目解压体积超过允许上限");
            dst.Write(buffer, 0, read);
        }
        return total;
    }

    private static void AtomicWriteBytes(string path, byte[] bytes)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
        var tmp = path + ".tmp." + RandomHex(4);
        File.WriteAllBytes(tmp, bytes);
        File.Move(tmp, path, overwrite: true);
    }

    private static string CollapseWhitespace(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        var prevSpace = false;
        foreach (var ch in raw)
        {
            if (char.IsWhiteSpace(ch))
            {
                if (!prevSpace && sb.Length > 0) sb.Append(' ');
                prevSpace = true;
            }
            else
            {
                sb.Append(ch);
                prevSpace = false;
            }
        }
        return sb.ToString().Trim();
    }

    private static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private static string GenerateId(string prefix) => $"{prefix}_{NowMs()}_{RandomHex(4)}";

    private static string RandomHex(int byteCount) => Convert.ToHexString(RandomNumberGenerator.GetBytes(byteCount)).ToLowerInvariant();

    private sealed class WorkspaceIndex
    {
        [JsonPropertyName("schemaVersion")]
        public int SchemaVersion { get; set; } = CurrentSchemaVersion;

        [JsonPropertyName("activeWorkspaceId")]
        public string ActiveWorkspaceId { get; set; } = "";

        [JsonPropertyName("workspaces")]
        public List<WorkspaceIndexEntry> Workspaces { get; set; } = new();
    }

    private sealed class WorkspaceIndexEntry
    {
        [JsonPropertyName("id")]
        public string Id { get; set; } = "";

        [JsonPropertyName("name")]
        public string Name { get; set; } = "";

        [JsonPropertyName("boundAccountIds")]
        public List<long> BoundAccountIds { get; set; } = new();

        [JsonPropertyName("boundAccountNames")]
        public List<string> BoundAccountNames { get; set; } = new();

        [JsonPropertyName("createdAtMs")]
        public long CreatedAtMs { get; set; }

        [JsonPropertyName("updatedAtMs")]
        public long UpdatedAtMs { get; set; }
    }
}
