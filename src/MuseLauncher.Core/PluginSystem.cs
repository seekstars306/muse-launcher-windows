using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MuseLauncher.Core;

/// <summary>
/// 跨平台扩展插件清单（manifest.json），与 Android / iOS 及 muse-launcher-plugins 规范完全一致。
/// </summary>
public sealed class PluginManifest
{
    public const int SupportedBridgeVersion = 1;
    private static readonly Regex IdPattern = new("^[a-z0-9][a-z0-9-]{1,31}$", RegexOptions.Compiled);
    private static readonly HashSet<string> KnownPermissions = new(StringComparer.OrdinalIgnoreCase)
    {
        "muse.fuel", "muse.fuel.multi", "storage", "tts", "stt"
    };

    public string Id { get; }
    public string Name { get; }
    public string NameEn { get; }
    public string Version { get; }
    public int BridgeVersion { get; }
    public string Platform { get; }
    public string Entry { get; }
    public string Thumbnail { get; }
    public string Description { get; }
    public string DescriptionEn { get; }
    public string Author { get; }
    public IReadOnlyList<string> Permissions { get; }

    public PluginManifest(
        string id,
        string name,
        string nameEn,
        string version,
        int bridgeVersion,
        string platform,
        string entry,
        string thumbnail,
        string description,
        string descriptionEn,
        string author,
        IReadOnlyList<string> permissions)
    {
        Id = id;
        Name = name;
        NameEn = string.IsNullOrWhiteSpace(nameEn) ? name : nameEn;
        Version = version;
        BridgeVersion = bridgeVersion;
        Platform = NormalizePlatform(platform);
        Entry = entry;
        Thumbnail = thumbnail ?? "";
        Description = description ?? "";
        DescriptionEn = string.IsNullOrWhiteSpace(descriptionEn) ? Description : descriptionEn;
        Author = author ?? "";
        Permissions = permissions;
    }

    public static bool IsValidId(string? id) =>
        !string.IsNullOrWhiteSpace(id) && IdPattern.IsMatch(id.Trim());

    public static string NormalizePlatform(string? raw)
    {
        var p = (raw ?? "multi").Trim().ToLowerInvariant();
        return p is "mobile" or "desktop" or "multi" ? p : "multi";
    }

    public static string FormatPlatformLabel(string? platform, bool zh) => NormalizePlatform(platform) switch
    {
        "mobile" => zh ? "仅手机" : "Mobile Only",
        "desktop" => zh ? "仅 PC" : "PC Only",
        _ => zh ? "PC / 手机" : "PC · Mobile",
    };

    public bool IsDesktopCompatible => Platform != "mobile";
    public bool IsMobileCompatible => Platform != "desktop";

    public string DisplayName(bool zh) => zh ? Name : NameEn;
    public string DisplayDescription(bool zh) => zh ? Description : DescriptionEn;
    public string DisplayPlatformLabel(bool zh) => FormatPlatformLabel(Platform, zh);
    public bool HasPermission(string perm) =>
        !string.IsNullOrWhiteSpace(perm) && Permissions.Any(p => string.Equals(p, perm, StringComparison.OrdinalIgnoreCase));

    public static bool IsSafeRelativePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var p = path.Trim();
        if (p.Length == 0 || p.Length > 240) return false;
        if (p.StartsWith('/') || p.StartsWith('\\') || p.Contains('\\') || p.Contains(':')) return false;
        foreach (var c in p)
        {
            if (c < 0x20 || c == 0x7F) return false;
        }
        var segments = p.Split('/');
        if (segments.Length == 0) return false;
        foreach (var seg in segments)
        {
            if (string.IsNullOrEmpty(seg) || seg == "." || seg == "..") return false;
        }
        return true;
    }

    public static bool IsSafeThumbnailPath(string? path)
    {
        if (!IsSafeRelativePath(path)) return false;
        var lower = path!.Trim().ToLowerInvariant();
        return lower.EndsWith(".png") || lower.EndsWith(".jpg")
            || lower.EndsWith(".jpeg") || lower.EndsWith(".webp");
    }

    public static PluginManifest Parse(string rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson))
            throw new ArgumentException("manifest.json is empty");

        using var doc = JsonDocument.Parse(rawJson);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("manifest.json root must be an object");

        var id = GetString(root, "id");
        if (!IsValidId(id))
            throw new ArgumentException($"Invalid plugin id: {id}");

        var name = GetString(root, "name");
        if (string.IsNullOrEmpty(name))
            throw new ArgumentException("Missing plugin name");

        var nameEn = GetString(root, "nameEn");
        var version = GetString(root, "version");
        if (string.IsNullOrEmpty(version) || version.Length > 32)
            throw new ArgumentException("Invalid plugin version");

        var bridgeVersion = root.TryGetProperty("bridgeVersion", out var bvEl) && bvEl.ValueKind == JsonValueKind.Number
            ? bvEl.GetInt32()
            : 1;
        if (bridgeVersion < 1 || bridgeVersion > SupportedBridgeVersion)
            throw new ArgumentException($"Unsupported bridgeVersion: {bridgeVersion}");

        var entry = GetString(root, "entry");
        if (string.IsNullOrEmpty(entry)) entry = "index.html";
        if (!IsSafeRelativePath(entry) || !entry.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"Invalid plugin entry: {entry}");

        var platform = NormalizePlatform(GetString(root, "platform"));
        var rawThumb = GetString(root, "thumbnail");
        var thumbnail = IsSafeThumbnailPath(rawThumb) ? rawThumb : "";
        var description = GetString(root, "description");
        var descriptionEn = GetString(root, "descriptionEn");
        var author = GetString(root, "author");

        var perms = new List<string>();
        if (root.TryGetProperty("permissions", out var permEl) && permEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in permEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String) continue;
                var p = (item.GetString() ?? "").Trim().ToLowerInvariant();
                if (KnownPermissions.Contains(p) && !perms.Contains(p))
                    perms.Add(p);
            }
        }

        return new PluginManifest(
            id, name, nameEn, version, bridgeVersion, platform, entry, thumbnail,
            description, descriptionEn, author, perms);
    }

    internal static string GetString(JsonElement obj, string prop)
    {
        if (obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String)
            return (el.GetString() ?? "").Trim();
        return "";
    }
}

public sealed class PluginCatalogEntry
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string NameEn { get; init; } = "";
    public string Version { get; init; } = "";
    public int BridgeVersion { get; init; } = 1;
    public string Platform { get; init; } = "multi";
    public string Author { get; init; } = "";
    public string Description { get; init; } = "";
    public string DescriptionEn { get; init; } = "";
    public string DownloadUrl { get; init; } = "";
    public string ThumbnailUrl { get; init; } = "";
    public string Sha256 { get; init; } = "";
    public long SizeBytes { get; init; }

    public string DisplayName(bool zh) => zh ? Name : (string.IsNullOrEmpty(NameEn) ? Name : NameEn);
    public string DisplayDescription(bool zh) => zh ? Description : (string.IsNullOrEmpty(DescriptionEn) ? Description : DescriptionEn);
    public string DisplayPlatformLabel(bool zh) => PluginManifest.FormatPlatformLabel(Platform, zh);
    public bool IsDesktopCompatible => Platform != "mobile";
    public bool IsMobileCompatible => Platform != "desktop";

    public string FormattedSize => FormatBytes(SizeBytes);

    public static string FormatBytes(long bytes)
    {
        if (bytes <= 0) return "";
        if (bytes >= 1024 * 1024) return $"{bytes / 1048576.0:F1} MB";
        if (bytes >= 1024) return $"{bytes / 1024.0:F0} KB";
        return $"{bytes} B";
    }
}

public sealed class InstalledPlugin
{
    public PluginManifest Manifest { get; }
    public string InstallDir { get; }
    public long InstalledBytes { get; }
    public long SaveDataBytes { get; }
    public DateTime InstalledAtUtc { get; }

    public InstalledPlugin(PluginManifest manifest, string installDir, long installedBytes, long saveDataBytes, DateTime installedAtUtc)
    {
        Manifest = manifest;
        InstallDir = installDir;
        InstalledBytes = installedBytes;
        SaveDataBytes = saveDataBytes;
        InstalledAtUtc = installedAtUtc;
    }
}

/// <summary>插件独立隔离键值存档（plugin_data/&lt;id&gt;/kv.json，上限 512 KB）。</summary>
public sealed class PluginStorage
{
    public const int MaxStoreBytes = 512 * 1024;
    public const int MaxKeyLength = 128;

    private readonly string storeFile;
    private readonly Dictionary<string, string> map = new(StringComparer.Ordinal);
    private readonly object sync = new();

    public PluginStorage(string pluginDataDir)
    {
        storeFile = Path.Combine(pluginDataDir, "kv.json");
        Load();
    }

    public string? Get(string key)
    {
        lock (sync)
        {
            return map.TryGetValue(key, out var val) ? val : null;
        }
    }

    public Dictionary<string, string> Snapshot()
    {
        lock (sync)
        {
            return new Dictionary<string, string>(map, StringComparer.Ordinal);
        }
    }

    public bool Set(string key, string? value)
    {
        if (string.IsNullOrEmpty(key) || key.Length > MaxKeyLength) return false;
        if (value == null) return Remove(key);
        lock (sync)
        {
            var next = new Dictionary<string, string>(map, StringComparer.Ordinal) { [key] = value };
            var bytes = JsonSerializer.SerializeToUtf8Bytes(next);
            if (bytes.Length > MaxStoreBytes) return false;
            var dir = Path.GetDirectoryName(storeFile);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var tmp = storeFile + ".tmp";
            File.WriteAllBytes(tmp, bytes);
            File.Move(tmp, storeFile, overwrite: true);
            map[key] = value;
            return true;
        }
    }

    public bool Remove(string key)
    {
        lock (sync)
        {
            if (!map.Remove(key)) return true;
            var bytes = JsonSerializer.SerializeToUtf8Bytes(map);
            var dir = Path.GetDirectoryName(storeFile);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllBytes(storeFile, bytes);
            return true;
        }
    }

    public void Clear()
    {
        lock (sync)
        {
            map.Clear();
            if (File.Exists(storeFile)) File.Delete(storeFile);
        }
    }

    private void Load()
    {
        if (!File.Exists(storeFile)) return;
        try
        {
            var raw = File.ReadAllBytes(storeFile);
            if (raw.Length > MaxStoreBytes + 4096) return;
            var loaded = JsonSerializer.Deserialize<Dictionary<string, string>>(raw);
            if (loaded != null)
            {
                foreach (var kv in loaded) map[kv.Key] = kv.Value;
            }
        }
        catch
        {
            map.Clear();
        }
    }
}

/// <summary>管理已安装插件、ZIP 安全解包与官方在线插件市场清单解析。</summary>
public sealed class PluginManager
{
    public const string DefaultCatalogUrl = "https://raw.githubusercontent.com/seekstars306/muse-launcher-plugins/main/index.json";
    public const long MaxDownloadZipBytes = 20 * 1024 * 1024;
    public const long MaxUncompressedBytes = 64 * 1024 * 1024;
    public const long MaxThumbnailBytes = 512 * 1024;

    public string PluginsRoot { get; }
    public string PluginDataRoot { get; }

    public PluginManager(string baseDataDir)
    {
        PluginsRoot = Path.Combine(baseDataDir, "plugins");
        PluginDataRoot = Path.Combine(baseDataDir, "plugin_data");
    }

    public PluginStorage OpenStorage(string pluginId)
    {
        if (!PluginManifest.IsValidId(pluginId))
            throw new ArgumentException($"Invalid plugin id: {pluginId}");
        return new PluginStorage(Path.Combine(PluginDataRoot, pluginId));
    }

    public List<InstalledPlugin> ListInstalled()
    {
        if (!Directory.Exists(PluginsRoot)) return new List<InstalledPlugin>();
        var result = new List<InstalledPlugin>();
        foreach (var dir in Directory.GetDirectories(PluginsRoot))
        {
            var folderName = Path.GetFileName(dir);
            if (string.IsNullOrEmpty(folderName) || folderName.StartsWith('.')) continue;
            var mfPath = Path.Combine(dir, "manifest.json");
            if (!File.Exists(mfPath)) continue;
            try
            {
                var manifest = PluginManifest.Parse(File.ReadAllText(mfPath, Encoding.UTF8));
                if (!string.Equals(manifest.Id, folderName, StringComparison.Ordinal)) continue;
                var dataDir = Path.Combine(PluginDataRoot, manifest.Id);
                result.Add(new InstalledPlugin(
                    manifest,
                    dir,
                    DirectorySize(dir),
                    DirectorySize(dataDir),
                    File.GetLastWriteTimeUtc(mfPath)));
            }
            catch
            {
                // Skip corrupted plugin folders
            }
        }
        result.Sort((a, b) => string.CompareOrdinal(a.Manifest.Id, b.Manifest.Id));
        return result;
    }

    public InstalledPlugin? GetInstalled(string pluginId) =>
        ListInstalled().FirstOrDefault(p => string.Equals(p.Manifest.Id, pluginId, StringComparison.Ordinal));

    public string? GetInstalledThumbnailPath(InstalledPlugin plugin)
    {
        if (string.IsNullOrEmpty(plugin.Manifest.Thumbnail)) return null;
        if (!PluginManifest.IsSafeThumbnailPath(plugin.Manifest.Thumbnail)) return null;
        var full = Path.Combine(plugin.InstallDir, plugin.Manifest.Thumbnail.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(full)) return null;
        var info = new FileInfo(full);
        return info.Length > 0 && info.Length <= MaxThumbnailBytes ? full : null;
    }

    public InstalledPlugin InstallFromZipData(byte[] zipData, string? expectedSha256 = null)
    {
        if (zipData == null || zipData.Length < 4 || zipData[0] != (byte)'P' || zipData[1] != (byte)'K')
            throw new IOException("Invalid ZIP archive");
        if (zipData.Length > MaxDownloadZipBytes)
            throw new IOException("Plugin ZIP exceeds size limit");

        if (!string.IsNullOrWhiteSpace(expectedSha256))
        {
            var actualSha = Convert.ToHexString(SHA256.HashData(zipData)).ToLowerInvariant();
            if (!string.Equals(actualSha, expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
                throw new IOException("Plugin SHA-256 mismatch");
        }

        Directory.CreateDirectory(PluginsRoot);
        var staging = Path.Combine(PluginsRoot, ".staging-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(staging);
            var stagingFull = Path.GetFullPath(staging) + Path.DirectorySeparatorChar;
            long totalUncompressed = 0;

            using (var ms = new MemoryStream(zipData, writable: false))
            using (var archive = new ZipArchive(ms, ZipArchiveMode.Read))
            {
                foreach (var entry in archive.Entries)
                {
                    var rawName = entry.FullName.Replace('\\', '/');
                    if (string.IsNullOrEmpty(rawName) || rawName.EndsWith('/')) continue;
                    if (!PluginManifest.IsSafeRelativePath(rawName))
                        throw new IOException($"Unsafe path in ZIP (Zip Slip blocked): {rawName}");

                    var destPath = Path.GetFullPath(Path.Combine(staging, rawName.Replace('/', Path.DirectorySeparatorChar)));
                    if (!destPath.StartsWith(stagingFull, StringComparison.OrdinalIgnoreCase))
                        throw new IOException($"Unsafe target path in ZIP: {rawName}");

                    var destDir = Path.GetDirectoryName(destPath);
                    if (!string.IsNullOrEmpty(destDir)) Directory.CreateDirectory(destDir);

                    using var inStream = entry.Open();
                    using var outStream = File.Create(destPath);
                    var buf = new byte[32768];
                    int read;
                    while ((read = inStream.Read(buf, 0, buf.Length)) > 0)
                    {
                        totalUncompressed += read;
                        if (totalUncompressed > MaxUncompressedBytes)
                            throw new IOException("Uncompressed plugin exceeds 64 MB limit");
                        outStream.Write(buf, 0, read);
                    }
                }
            }

            var payloadRoot = LocatePayloadRoot(staging);
            var manifestPath = Path.Combine(payloadRoot, "manifest.json");
            if (!File.Exists(manifestPath))
                throw new IOException("Missing manifest.json in plugin ZIP");

            var manifest = PluginManifest.Parse(File.ReadAllText(manifestPath, Encoding.UTF8));
            var entryPath = Path.Combine(payloadRoot, manifest.Entry.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(entryPath))
                throw new IOException($"Missing plugin entry file: {manifest.Entry}");

            var targetDir = Path.Combine(PluginsRoot, manifest.Id);
            if (Directory.Exists(targetDir)) Directory.Delete(targetDir, recursive: true);
            Directory.Move(payloadRoot, targetDir);

            var dataDir = Path.Combine(PluginDataRoot, manifest.Id);
            return new InstalledPlugin(
                manifest,
                targetDir,
                DirectorySize(targetDir),
                DirectorySize(dataDir),
                DateTime.UtcNow);
        }
        finally
        {
            if (Directory.Exists(staging))
            {
                try { Directory.Delete(staging, recursive: true); } catch { }
            }
        }
    }

    public void Uninstall(string pluginId, bool deleteSaveData)
    {
        if (!PluginManifest.IsValidId(pluginId)) return;
        var dir = Path.Combine(PluginsRoot, pluginId);
        if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        if (deleteSaveData)
        {
            var dataDir = Path.Combine(PluginDataRoot, pluginId);
            if (Directory.Exists(dataDir)) Directory.Delete(dataDir, recursive: true);
        }
    }

    public static List<PluginCatalogEntry> ParseCatalogJson(string? rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson)) return new List<PluginCatalogEntry>();
        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            if (!doc.RootElement.TryGetProperty("plugins", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return new List<PluginCatalogEntry>();

            var list = new List<PluginCatalogEntry>();
            foreach (var item in arr.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var id = PluginManifest.GetString(item, "id");
                var name = PluginManifest.GetString(item, "name");
                var version = PluginManifest.GetString(item, "version");
                var downloadUrl = PluginManifest.GetString(item, "downloadUrl");
                var bridgeVer = item.TryGetProperty("bridgeVersion", out var bv) && bv.ValueKind == JsonValueKind.Number
                    ? bv.GetInt32() : 1;

                if (!PluginManifest.IsValidId(id) || string.IsNullOrEmpty(name) || string.IsNullOrEmpty(version))
                    continue;
                if (!downloadUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (bridgeVer < 1 || bridgeVer > PluginManifest.SupportedBridgeVersion)
                    continue;

                var nameEn = PluginManifest.GetString(item, "nameEn");
                var desc = PluginManifest.GetString(item, "description");
                var descEn = PluginManifest.GetString(item, "descriptionEn");
                var rawThumb = PluginManifest.GetString(item, "thumbnailUrl");
                var thumbUrl = rawThumb.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? rawThumb : "";
                var sha = PluginManifest.GetString(item, "sha256");
                var size = item.TryGetProperty("sizeBytes", out var sz) && sz.ValueKind == JsonValueKind.Number
                    ? Math.Max(0L, sz.GetInt64()) : 0L;

                list.Add(new PluginCatalogEntry
                {
                    Id = id,
                    Name = name,
                    NameEn = string.IsNullOrEmpty(nameEn) ? name : nameEn,
                    Version = version,
                    BridgeVersion = bridgeVer,
                    Platform = PluginManifest.NormalizePlatform(PluginManifest.GetString(item, "platform")),
                    Author = PluginManifest.GetString(item, "author"),
                    Description = desc,
                    DescriptionEn = string.IsNullOrEmpty(descEn) ? desc : descEn,
                    DownloadUrl = downloadUrl,
                    ThumbnailUrl = thumbUrl,
                    Sha256 = sha,
                    SizeBytes = size,
                });
            }
            return list;
        }
        catch
        {
            return new List<PluginCatalogEntry>();
        }
    }

    public static string BuildWindowsHostShimScript(
        PluginManifest manifest,
        Dictionary<string, string> initialStorage,
        string fuelMode,
        string accountName,
        bool accountLoggedIn,
        bool textChannelSupported = false,
        string textChannelAccountsJson = "[]")
    {
        var storageJson = JsonSerializer.Serialize(initialStorage);
        var ctxJson = JsonSerializer.Serialize(new
        {
            fuelMode,
            accountName,
            accountLoggedIn,
            platform = "desktop"
        });
        var allowFuel = manifest.HasPermission("muse.fuel") ? "true" : "false";
        var allowMulti = (manifest.HasPermission("muse.fuel.multi") && textChannelSupported) ? "true" : "false";
        var allowStorage = manifest.HasPermission("storage") ? "true" : "false";
        var safeAccountsJson = string.IsNullOrWhiteSpace(textChannelAccountsJson) ? "[]" : textChannelAccountsJson;

        return $$"""
        (function(){
          'use strict';
          var _storage = {{storageJson}};
          var _ctx = {{ctxJson}};
          var _tcAccounts = {{safeAccountsJson}};
          var _listeners = {};
          var _pending = {};
          var _pendingWarm = {};
          var _seq = 1;

          function post(action, payload) {
            try {
              if (window.chrome && window.chrome.webview) {
                window.chrome.webview.postMessage({ action: action, payload: payload || {} });
              }
            } catch (e) {}
          }

          window.__musePluginDispatch = function(ev) {
            if (!ev || !ev.type) return;
            if (ev.type === 'contextChanged' && ev.context) {
              _ctx = ev.context;
              (_listeners['contextChanged'] || []).forEach(function(fn){ try{ fn(_ctx); }catch(e){} });
            } else if (ev.type === 'textChannelAccountsChanged' && Array.isArray(ev.accounts)) {
              _tcAccounts = ev.accounts;
            } else if (ev.type === 'tcWarmUpDone' && _pendingWarm[ev.reqId]) {
              var w = _pendingWarm[ev.reqId];
              delete _pendingWarm[ev.reqId];
              w.resolve({ ok: !!ev.ok, count: Number(ev.count) || 0 });
            } else if (ev.type === 'fuelChunk' && _pending[ev.reqId]) {
              var h = _pending[ev.reqId];
              if (h.onChunk) try { h.onChunk(ev.text || ''); } catch (e) {}
            } else if (ev.type === 'fuelDone' && _pending[ev.reqId]) {
              var h2 = _pending[ev.reqId];
              delete _pending[ev.reqId];
              if (ev.error) {
                var err = new Error(ev.error);
                if (ev.code) err.code = ev.code;
                h2.reject(err);
              } else {
                h2.resolve({ text: ev.text || '' });
              }
            }
          };

          var host = {
            bridgeVersion: 1,
            getContext: function() { return Object.assign({}, _ctx); },
            on: function(eventName, fn) {
              if (!eventName || typeof fn !== 'function') return;
              if (!_listeners[eventName]) _listeners[eventName] = [];
              _listeners[eventName].push(fn);
            },
            off: function(eventName, fn) {
              var list = _listeners[eventName]; if (!list) return;
              _listeners[eventName] = list.filter(function(x){ return x !== fn; });
            },
            peekMuseChat: function() { post('fuel.peek', {}); }
          };

          if ({{allowStorage}}) {
            host.storage = {
              get: function(k) { return Object.prototype.hasOwnProperty.call(_storage, k) ? _storage[k] : null; },
              set: function(k, v) { _storage[k] = String(v); post('storage.set', { key: String(k), value: String(v) }); return true; },
              remove: function(k) { delete _storage[k]; post('storage.remove', { key: String(k) }); return true; },
              clear: function() { _storage = {}; post('storage.clear', {}); return true; },
              keys: function() { return Object.keys(_storage); }
            };
          }

          if ({{allowMulti}}) {
            host.textChannel = {
              isSupported: function() { return true; },
              listAccounts: function() { return Array.isArray(_tcAccounts) ? _tcAccounts.slice() : []; },
              warmUp: function(accountIds) {
                var list = Array.isArray(accountIds) ? accountIds.map(Number).filter(function(x){ return x > 0; }) : [];
                var wId = 'warm_' + (_seq++) + '_' + Date.now();
                return new Promise(function(resolve) {
                  _pendingWarm[wId] = { resolve: resolve };
                  post('tc.warmUp', { reqId: wId, accountIds: list });
                });
              },
              send: function(accountId, prompt, opts) {
                opts = opts || {};
                var accId = Number(accountId);
                if (!(accId > 0)) return Promise.reject(new Error('Invalid accountId'));
                var reqId = 'tc_' + accId + '_' + (_seq++) + '_' + Date.now();
                var prom = new Promise(function(resolve, reject) {
                  _pending[reqId] = { resolve: resolve, reject: reject, onChunk: opts.onChunk || null, accountId: accId };
                  post('tc.send', {
                    reqId: reqId,
                    accountId: accId,
                    prompt: String(prompt || ''),
                    newChat: !!opts.newChat,
                    stopMarker: String(opts.stopMarker || '')
                  });
                });
                prom.requestId = reqId;
                return prom;
              },
              cancel: function(requestId) {
                if (requestId) post('tc.cancel', { reqId: String(requestId) });
                var p = requestId ? _pending[requestId] : null;
                if (p) {
                  delete _pending[requestId];
                  var err = new Error('Cancelled'); err.code = 'CANCELLED'; p.reject(err);
                }
              },
              cancelAccount: function(accountId) {
                var accId = Number(accountId);
                if (accId > 0) post('tc.cancelAccount', { accountId: accId });
                Object.keys(_pending).forEach(function(k) {
                  var p = _pending[k];
                  if (p && p.accountId === accId) {
                    delete _pending[k];
                    var err = new Error('Cancelled'); err.code = 'CANCELLED'; p.reject(err);
                  }
                });
              },
              release: function() { post('tc.release', {}); },
              peek: function(accountId) {
                var accId = Number(accountId);
                if (accId > 0) post('tc.peek', { accountId: accId });
              }
            };
          }

          if ({{allowFuel}}) {
            host.sendTurn = function(prompt, opts) {
              opts = opts || {};
              if (opts.accountId && Number(opts.accountId) > 0 && host.textChannel && host.textChannel.isSupported()) {
                return host.textChannel.send(Number(opts.accountId), prompt, opts);
              }
              var reqId = 'req_' + (_seq++) + '_' + Date.now();
              var prom = new Promise(function(resolve, reject) {
                _pending[reqId] = { resolve: resolve, reject: reject, onChunk: opts.onChunk || null, accountId: -1 };
                post('fuel.sendTurn', {
                  reqId: reqId,
                  prompt: String(prompt || ''),
                  newChat: !!opts.newChat,
                  stopMarker: String(opts.stopMarker || '')
                });
              });
              prom.requestId = reqId;
              return prom;
            };
            host.cancelTurn = function() {
              post('fuel.cancel', {});
              Object.keys(_pending).forEach(function(k) {
                var p = _pending[k]; delete _pending[k];
                var err = new Error('Cancelled'); err.code = 'CANCELLED'; p.reject(err);
              });
            };
          }

          host.stt = { isAvailable: function() { return false; }, start: function(){ return false; }, stop: function(){} };
          host.tts = { isAvailable: function() { return false; }, speak: function(){}, stop: function(){} };

          window.MusePluginHost = host;
          try { window.dispatchEvent(new CustomEvent('muse-plugin-host-ready', { detail: _ctx })); } catch (e) {}
        })();
        """;
    }

    private static string LocatePayloadRoot(string stagingDir)
    {
        if (File.Exists(Path.Combine(stagingDir, "manifest.json"))) return stagingDir;
        var subDirs = Directory.GetDirectories(stagingDir);
        if (subDirs.Length == 1 && File.Exists(Path.Combine(subDirs[0], "manifest.json")))
            return subDirs[0];
        return stagingDir;
    }

    private static long DirectorySize(string dir)
    {
        if (!Directory.Exists(dir)) return 0;
        long total = 0;
        foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
        {
            try { total += new FileInfo(file).Length; } catch { }
        }
        return total;
    }
}
