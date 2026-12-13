using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MuseLauncher.Core;

/// <summary>
/// Windows 轻量升级包（patch zip）的构建、安全解压、SHA-256 校验及热替换脚本生成（纯逻辑层，跨平台可单测）。
/// </summary>
public static class UpdatePackageHelper
{
    public const string ManifestFileName = "update-manifest.json";
    public const int SupportedSchemaVersion = 1;
    public const string DefaultEntryExecutable = "MuseLauncher.exe";
    public const string CurrentRuntimeFramework = "net8.0";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public sealed record UpdateFileEntry(
        string Path,
        string Sha256,
        long Size);

    public sealed record UpdateManifest(
        int SchemaVersion,
        string Kind,
        string Version,
        string RuntimeFramework,
        string EntryExecutable,
        IReadOnlyList<UpdateFileEntry> Files,
        IReadOnlyList<string>? RemoveFiles = null);

    public enum StageStatus
    {
        Ok,
        InvalidArchive,
        InvalidManifest,
        IncompatibleRuntime,
        IntegrityCheckFailed,
        MissingEntryExecutable,
    }

    public sealed record StagedUpdateResult(
        StageStatus Status,
        string ErrorMessage,
        string PayloadDir,
        bool IsPatch,
        string Version,
        string EntryExecutable,
        int FileCount,
        IReadOnlyList<string> RemoveFiles);

    /// <summary>
    /// 严格校验并归一化升级包内的相对路径，阻断 zip-slip、绝对路径、盘符及控制字符。
    /// </summary>
    public static bool TryNormalizeRelativePath(string? raw, out string normalized)
    {
        normalized = "";
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var s = raw.Replace('\\', '/');
        if (s.StartsWith('/') || s.EndsWith('/')) return false;
        if (s.Contains('\0') || s.Contains(':')) return false;

        var segments = s.Split('/');
        foreach (var seg in segments)
        {
            if (string.IsNullOrWhiteSpace(seg) || seg == "." || seg == "..")
                return false;
            foreach (var ch in seg)
            {
                if (char.IsControl(ch)) return false;
            }
        }

        normalized = string.Join('/', segments);
        return true;
    }

    public static string ComputeFileSha256Hex(string filePath)
    {
        using var stream = File.OpenRead(filePath);
        var hash = SHA256.HashData(stream);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public static UpdateManifest? ParseManifest(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            return JsonSerializer.Deserialize<UpdateManifest>(json, JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static string SerializeManifest(UpdateManifest manifest)
        => JsonSerializer.Serialize(manifest, JsonOptions);

    /// <summary>
    /// 从 MuseLauncher.deps.json 中提取应用本体与非 runtimepack 的 NuGet 依赖文件名（跳过 .NET 运行时 DLL）。
    /// </summary>
    public static IReadOnlyList<string> SelectPatchFileNamesFromDepsJson(string? depsJson)
    {
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "MuseLauncher.exe",
            "MuseLauncher.dll",
            "MuseLauncher.Core.dll",
            "MuseLauncher.deps.json",
            "MuseLauncher.runtimeconfig.json",
            "MuseLauncher.pdb",
            "MuseLauncher.Core.pdb",
        };

        if (string.IsNullOrWhiteSpace(depsJson))
            return files.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();

        try
        {
            using var doc = JsonDocument.Parse(depsJson);
            var root = doc.RootElement;
            if (!root.TryGetProperty("targets", out var targets) || targets.ValueKind != JsonValueKind.Object)
                return files.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();

            foreach (var target in targets.EnumerateObject())
            {
                if (target.Value.ValueKind != JsonValueKind.Object) continue;
                foreach (var pkg in target.Value.EnumerateObject())
                {
                    if (pkg.Name.StartsWith("runtimepack.", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (pkg.Value.ValueKind != JsonValueKind.Object) continue;

                    CollectAssetFileNames(pkg.Value, "runtime", files);
                    CollectAssetFileNames(pkg.Value, "native", files);
                }
            }
        }
        catch (JsonException)
        {
            // 回退到基础应用文件集
        }

        return files.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static void CollectAssetFileNames(JsonElement pkgObj, string propertyName, HashSet<string> sink)
    {
        if (!pkgObj.TryGetProperty(propertyName, out var section) || section.ValueKind != JsonValueKind.Object)
            return;
        foreach (var entry in section.EnumerateObject())
        {
            var fileName = Path.GetFileName(entry.Name.Replace('\\', '/'));
            if (!string.IsNullOrWhiteSpace(fileName))
                sink.Add(fileName);
        }
    }

    /// <summary>
    /// 从自包含发布目录生成轻量升级包（包含应用文件、非运行时依赖及带 SHA-256 校验的 update-manifest.json）。
    /// </summary>
    public static UpdateManifest CreatePatchPackage(
        string publishDir,
        string outputZipPath,
        string version,
        string runtimeFramework = CurrentRuntimeFramework,
        IReadOnlyList<string>? removeFiles = null)
    {
        if (!Directory.Exists(publishDir))
            throw new DirectoryNotFoundException("Publish directory not found: " + publishDir);

        var depsPath = Path.Combine(publishDir, "MuseLauncher.deps.json");
        var depsJson = File.Exists(depsPath) ? File.ReadAllText(depsPath) : null;
        var candidateNames = SelectPatchFileNamesFromDepsJson(depsJson);

        var entries = new List<UpdateFileEntry>();
        var filesToPack = new List<(string RelPath, string FullPath)>();

        foreach (var name in candidateNames)
        {
            var fullPath = Path.Combine(publishDir, name);
            if (!File.Exists(fullPath)) continue;
            if (!TryNormalizeRelativePath(name, out var relPath)) continue;
            var info = new FileInfo(fullPath);
            entries.Add(new UpdateFileEntry(relPath, ComputeFileSha256Hex(fullPath), info.Length));
            filesToPack.Add((relPath, fullPath));
        }

        if (entries.Count == 0)
            throw new InvalidOperationException("No patch payload files found in: " + publishDir);

        var normalizedRemoves = new List<string>();
        if (removeFiles != null)
        {
            foreach (var rf in removeFiles)
            {
                if (TryNormalizeRelativePath(rf, out var nr))
                    normalizedRemoves.Add(nr);
            }
        }

        var manifest = new UpdateManifest(
            SchemaVersion: SupportedSchemaVersion,
            Kind: "patch",
            Version: AppUpdateHelper.NormalizeVersion(version),
            RuntimeFramework: runtimeFramework,
            EntryExecutable: DefaultEntryExecutable,
            Files: entries,
            RemoveFiles: normalizedRemoves.Count > 0 ? normalizedRemoves : null);

        var parentDir = Path.GetDirectoryName(outputZipPath);
        if (!string.IsNullOrEmpty(parentDir))
            Directory.CreateDirectory(parentDir);
        if (File.Exists(outputZipPath))
            File.Delete(outputZipPath);

        using var archive = ZipFile.Open(outputZipPath, ZipArchiveMode.Create);
        foreach (var (relPath, fullPath) in filesToPack)
        {
            archive.CreateEntryFromFile(fullPath, relPath, CompressionLevel.Optimal);
        }

        var manifestEntry = archive.CreateEntry(ManifestFileName, CompressionLevel.Optimal);
        using (var writer = new StreamWriter(manifestEntry.Open(), new UTF8Encoding(false)))
        {
            writer.Write(SerializeManifest(manifest));
        }

        return manifest;
    }

    /// <summary>
    /// 安全解压并校验下载的升级包（同时支持带 update-manifest.json 的轻量升级包与传统完整 zip）。
    /// </summary>
    public static StagedUpdateResult VerifyAndStagePackage(
        string zipPath,
        string stagingDir,
        string currentRuntimeFramework = CurrentRuntimeFramework)
    {
        if (!File.Exists(zipPath))
            return Fail(StageStatus.InvalidArchive, "Update package file not found.");

        try
        {
            if (Directory.Exists(stagingDir))
                Directory.Delete(stagingDir, recursive: true);
            Directory.CreateDirectory(stagingDir);

            var fullStagingRoot = Path.GetFullPath(stagingDir);
            if (!fullStagingRoot.EndsWith(Path.DirectorySeparatorChar))
                fullStagingRoot += Path.DirectorySeparatorChar;

            using var archive = ZipFile.OpenRead(zipPath);
            var extractedFiles = 0;
            foreach (var entry in archive.Entries)
            {
                // 跳过目录项
                if (string.IsNullOrEmpty(entry.Name) && (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\')))
                    continue;

                if (!TryNormalizeRelativePath(entry.FullName, out var safeRel))
                    return Fail(StageStatus.InvalidArchive, "Archive contains unsafe entry path: " + entry.FullName);

                var destPath = Path.GetFullPath(Path.Combine(fullStagingRoot, safeRel.Replace('/', Path.DirectorySeparatorChar)));
                if (!destPath.StartsWith(fullStagingRoot, StringComparison.OrdinalIgnoreCase))
                    return Fail(StageStatus.InvalidArchive, "Archive entry escapes staging directory: " + entry.FullName);

                var destDir = Path.GetDirectoryName(destPath);
                if (!string.IsNullOrEmpty(destDir))
                    Directory.CreateDirectory(destDir);

                entry.ExtractToFile(destPath, overwrite: true);
                extractedFiles++;
            }

            if (extractedFiles == 0)
                return Fail(StageStatus.InvalidArchive, "Archive is empty.");
        }
        catch (InvalidDataException ex)
        {
            return Fail(StageStatus.InvalidArchive, "Corrupt update archive: " + ex.Message);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Fail(StageStatus.InvalidArchive, "Failed to extract update archive: " + ex.Message);
        }

        var payloadDir = ResolvePayloadRoot(stagingDir);
        var manifestPath = Path.Combine(payloadDir, ManifestFileName);

        if (File.Exists(manifestPath))
        {
            var manifest = ParseManifest(File.ReadAllText(manifestPath, Encoding.UTF8));
            if (manifest == null || manifest.SchemaVersion != SupportedSchemaVersion)
                return Fail(StageStatus.InvalidManifest, "Unsupported or malformed update manifest.");

            if (manifest.Files == null || manifest.Files.Count == 0)
                return Fail(StageStatus.InvalidManifest, "Update manifest contains no files.");

            if (!string.IsNullOrWhiteSpace(manifest.RuntimeFramework) &&
                !string.Equals(manifest.RuntimeFramework.Trim(), currentRuntimeFramework, StringComparison.OrdinalIgnoreCase))
            {
                return Fail(
                    StageStatus.IncompatibleRuntime,
                    $"Patch requires runtime {manifest.RuntimeFramework}, current is {currentRuntimeFramework}.");
            }

            var entryExe = string.IsNullOrWhiteSpace(manifest.EntryExecutable)
                ? DefaultEntryExecutable
                : manifest.EntryExecutable;
            if (!TryNormalizeRelativePath(entryExe, out var safeExe))
                return Fail(StageStatus.InvalidManifest, "Invalid entryExecutable in manifest.");

            var safeRemoves = new List<string>();
            if (manifest.RemoveFiles != null)
            {
                foreach (var rf in manifest.RemoveFiles)
                {
                    if (!TryNormalizeRelativePath(rf, out var safeRemove))
                        return Fail(StageStatus.InvalidManifest, "Invalid removeFiles entry: " + rf);
                    safeRemoves.Add(safeRemove);
                }
            }

            foreach (var fileEntry in manifest.Files)
            {
                if (!TryNormalizeRelativePath(fileEntry.Path, out var safeRel))
                    return Fail(StageStatus.InvalidManifest, "Invalid file path in manifest: " + fileEntry.Path);

                var diskPath = Path.Combine(payloadDir, safeRel.Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(diskPath))
                    return Fail(StageStatus.IntegrityCheckFailed, "Missing file in patch: " + safeRel);

                var info = new FileInfo(diskPath);
                if (fileEntry.Size >= 0 && info.Length != fileEntry.Size)
                    return Fail(StageStatus.IntegrityCheckFailed, $"File size mismatch for {safeRel}.");

                if (!string.IsNullOrWhiteSpace(fileEntry.Sha256))
                {
                    var actualHash = ComputeFileSha256Hex(diskPath);
                    if (!string.Equals(actualHash, fileEntry.Sha256.Trim(), StringComparison.OrdinalIgnoreCase))
                        return Fail(StageStatus.IntegrityCheckFailed, $"SHA-256 mismatch for {safeRel}.");
                }
            }

            var isPatch = !string.Equals(manifest.Kind, "full", StringComparison.OrdinalIgnoreCase);
            if (!isPatch && !File.Exists(Path.Combine(payloadDir, safeExe.Replace('/', Path.DirectorySeparatorChar))))
                return Fail(StageStatus.MissingEntryExecutable, "Entry executable missing in full package.");

            return new StagedUpdateResult(
                StageStatus.Ok,
                "",
                payloadDir,
                isPatch,
                AppUpdateHelper.NormalizeVersion(manifest.Version),
                safeExe,
                manifest.Files.Count,
                safeRemoves);
        }

        // 无 manifest 时按传统完整包校验（须包含 MuseLauncher.exe 与 MuseLauncher.dll）
        var exePath = Path.Combine(payloadDir, DefaultEntryExecutable);
        var dllPath = Path.Combine(payloadDir, "MuseLauncher.dll");
        if (!File.Exists(exePath) || !File.Exists(dllPath))
            return Fail(StageStatus.MissingEntryExecutable, "Update archive does not contain MuseLauncher.exe / MuseLauncher.dll.");

        var count = Directory.EnumerateFiles(payloadDir, "*", SearchOption.AllDirectories).Count();
        return new StagedUpdateResult(
            StageStatus.Ok,
            "",
            payloadDir,
            IsPatch: false,
            Version: "",
            EntryExecutable: DefaultEntryExecutable,
            FileCount: count,
            RemoveFiles: Array.Empty<string>());
    }

    private static string ResolvePayloadRoot(string stagingDir)
    {
        if (File.Exists(Path.Combine(stagingDir, ManifestFileName)) ||
            File.Exists(Path.Combine(stagingDir, DefaultEntryExecutable)))
            return stagingDir;

        var topFiles = Directory.GetFiles(stagingDir);
        var topDirs = Directory.GetDirectories(stagingDir);
        if (topFiles.Length == 0 && topDirs.Length == 1)
            return topDirs[0];

        return stagingDir;
    }

    /// <summary>
    /// 生成 Windows PowerShell 升级脚本：等待主进程退出 → 备份旧文件 → 覆盖新文件（带锁重试）→ 失败自动回滚 → 重启应用并清理临时目录。
    /// </summary>
    public static string BuildWindowsUpdaterScript(
        int targetPid,
        string installDir,
        string payloadDir,
        string stagingDir,
        string backupDir,
        string entryExecutable,
        string errorLogPath,
        IReadOnlyList<string>? removeFiles = null)
    {
        var removeList = new StringBuilder();
        if (removeFiles != null && removeFiles.Count > 0)
        {
            foreach (var rf in removeFiles)
            {
                if (!TryNormalizeRelativePath(rf, out var safe)) continue;
                removeList.Append("    '").Append(EscapePs(safe.Replace('/', '\\'))).AppendLine("'");
            }
        }

        var sb = new StringBuilder();
        sb.AppendLine("$ErrorActionPreference = 'Stop'");
        sb.AppendLine($"$TargetPid = {targetPid}");
        sb.AppendLine($"$InstallDir = '{EscapePs(installDir.TrimEnd('\\', '/'))}'");
        sb.AppendLine($"$PayloadDir = '{EscapePs(payloadDir.TrimEnd('\\', '/'))}'");
        sb.AppendLine($"$StagingDir = '{EscapePs(stagingDir.TrimEnd('\\', '/'))}'");
        sb.AppendLine($"$BackupDir = '{EscapePs(backupDir.TrimEnd('\\', '/'))}'");
        sb.AppendLine($"$EntryExe = '{EscapePs(entryExecutable.Replace('/', '\\'))}'");
        sb.AppendLine($"$ErrorLog = '{EscapePs(errorLogPath)}'");
        sb.AppendLine($"$ManifestName = '{ManifestFileName}'");
        sb.AppendLine("$RemoveFiles = @(");
        if (removeList.Length > 0) sb.Append(removeList);
        sb.AppendLine(")");
        sb.AppendLine();
        sb.AppendLine("# 1. Wait for current MuseLauncher process to exit cleanly");
        sb.AppendLine("$deadline = (Get-Date).AddSeconds(30)");
        sb.AppendLine("while ((Get-Date) -lt $deadline) {");
        sb.AppendLine("    $proc = Get-Process -Id $TargetPid -ErrorAction SilentlyContinue");
        sb.AppendLine("    if (-not $proc) { break }");
        sb.AppendLine("    Start-Sleep -Milliseconds 250");
        sb.AppendLine("}");
        sb.AppendLine("Start-Sleep -Milliseconds 400");
        sb.AppendLine();
        sb.AppendLine("$backedUp = New-Object System.Collections.Generic.List[string]");
        sb.AppendLine("$addedFiles = New-Object System.Collections.Generic.List[string]");
        sb.AppendLine();
        sb.AppendLine("function Copy-WithRetry([string]$Src, [string]$Dst) {");
        sb.AppendLine("    $dstDir = Split-Path -Parent $Dst");
        sb.AppendLine("    if ($dstDir -and -not (Test-Path -LiteralPath $dstDir)) {");
        sb.AppendLine("        New-Item -ItemType Directory -Path $dstDir -Force | Out-Null");
        sb.AppendLine("    }");
        sb.AppendLine("    for ($i = 0; $i -lt 12; $i++) {");
        sb.AppendLine("        try {");
        sb.AppendLine("            Copy-Item -LiteralPath $Src -Destination $Dst -Force");
        sb.AppendLine("            return");
        sb.AppendLine("        } catch {");
        sb.AppendLine("            if ($i -eq 11) { throw }");
        sb.AppendLine("            Start-Sleep -Milliseconds 350");
        sb.AppendLine("        }");
        sb.AppendLine("    }");
        sb.AppendLine("}");
        sb.AppendLine();
        sb.AppendLine("try {");
        sb.AppendLine("    New-Item -ItemType Directory -Path $BackupDir -Force | Out-Null");
        sb.AppendLine("    $payloadPrefix = $PayloadDir.TrimEnd('\\') + '\\'");
        sb.AppendLine("    $files = Get-ChildItem -LiteralPath $PayloadDir -File -Recurse");
        sb.AppendLine("    foreach ($f in $files) {");
        sb.AppendLine("        $rel = $f.FullName.Substring($payloadPrefix.Length)");
        sb.AppendLine("        if ($rel -ieq $ManifestName) { continue }");
        sb.AppendLine("        $targetPath = Join-Path $InstallDir $rel");
        sb.AppendLine("        if (Test-Path -LiteralPath $targetPath) {");
        sb.AppendLine("            $bakPath = Join-Path $BackupDir $rel");
        sb.AppendLine("            Copy-WithRetry -Src $targetPath -Dst $bakPath");
        sb.AppendLine("            $backedUp.Add($rel)");
        sb.AppendLine("        } else {");
        sb.AppendLine("            $addedFiles.Add($rel)");
        sb.AppendLine("        }");
        sb.AppendLine("        Copy-WithRetry -Src $f.FullName -Dst $targetPath");
        sb.AppendLine("    }");
        sb.AppendLine("    foreach ($rel in $RemoveFiles) {");
        sb.AppendLine("        $targetPath = Join-Path $InstallDir $rel");
        sb.AppendLine("        if (Test-Path -LiteralPath $targetPath) {");
        sb.AppendLine("            if (-not $backedUp.Contains($rel)) {");
        sb.AppendLine("                $bakPath = Join-Path $BackupDir $rel");
        sb.AppendLine("                Copy-WithRetry -Src $targetPath -Dst $bakPath");
        sb.AppendLine("                $backedUp.Add($rel)");
        sb.AppendLine("            }");
        sb.AppendLine("            Remove-Item -LiteralPath $targetPath -Force");
        sb.AppendLine("        }");
        sb.AppendLine("    }");
        sb.AppendLine("    Remove-Item -LiteralPath $BackupDir -Recurse -Force -ErrorAction SilentlyContinue");
        sb.AppendLine("    Remove-Item -LiteralPath $StagingDir -Recurse -Force -ErrorAction SilentlyContinue");
        sb.AppendLine("} catch {");
        sb.AppendLine("    $errText = \"[$(Get-Date -Format 's')] Update failed: $($_.Exception.Message)\"");
        sb.AppendLine("    try { Add-Content -LiteralPath $ErrorLog -Value $errText -Encoding UTF8 } catch {}");
        sb.AppendLine("    # Roll back overwritten/removed files and remove newly added files");
        sb.AppendLine("    foreach ($rel in $backedUp) {");
        sb.AppendLine("        try {");
        sb.AppendLine("            $bakPath = Join-Path $BackupDir $rel");
        sb.AppendLine("            $targetPath = Join-Path $InstallDir $rel");
        sb.AppendLine("            if (Test-Path -LiteralPath $bakPath) { Copy-WithRetry -Src $bakPath -Dst $targetPath }");
        sb.AppendLine("        } catch {}");
        sb.AppendLine("    }");
        sb.AppendLine("    foreach ($rel in $addedFiles) {");
        sb.AppendLine("        try {");
        sb.AppendLine("            $targetPath = Join-Path $InstallDir $rel");
        sb.AppendLine("            if (Test-Path -LiteralPath $targetPath) { Remove-Item -LiteralPath $targetPath -Force }");
        sb.AppendLine("        } catch {}");
        sb.AppendLine("    }");
        sb.AppendLine("}");
        sb.AppendLine();
        sb.AppendLine("# 2. Relaunch MuseLauncher");
        sb.AppendLine("$launchPath = Join-Path $InstallDir $EntryExe");
        sb.AppendLine("if (Test-Path -LiteralPath $launchPath) {");
        sb.AppendLine("    Start-Process -FilePath $launchPath -WorkingDirectory $InstallDir");
        sb.AppendLine("}");
        sb.AppendLine("# 3. Self-delete updater script");
        sb.AppendLine("try { Remove-Item -LiteralPath $PSCommandPath -Force -ErrorAction SilentlyContinue } catch {}");
        return sb.ToString();
    }

    private static string EscapePs(string value) => value.Replace("'", "''");

    private static StagedUpdateResult Fail(StageStatus status, string message)
        => new(status, message, "", false, "", DefaultEntryExecutable, 0, Array.Empty<string>());
}
