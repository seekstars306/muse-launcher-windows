using System.IO;
using System.Text.Json;
using System.Windows;
using Microsoft.Web.WebView2.Core;
using MuseLauncher.Core;

namespace MuseLauncher;

/// <summary>宿主机向插件窗口提供的纯文字快速通道回调（默认强制旁聊 /thread/...）。</summary>
public sealed class TextChannelHostBridge
{
    public required string AccountName { get; init; }
    public required bool AccountLoggedIn { get; init; }
    public required string AccountsJson { get; init; }
    public required Action<string, string, bool, string, Action<string>, Action<string?, string?, string?>> OnFuelTurn { get; init; }
    public required Action OnCancelTurn { get; init; }
    public required Action<long> OnPeekAccountChat { get; init; }
    public required Action<IReadOnlyList<long>, Action<bool, int>> OnWarmUp { get; init; }
    public required Action<string, long, string, bool, string, Action<string>, Action<string?, string?, string?>> OnSendTextChannel { get; init; }
    public required Action<string> OnCancelRequest { get; init; }
    public required Action<long> OnCancelAccount { get; init; }
    public required Action OnRelease { get; init; }
}

/// <summary>独立沙箱 WebView2 插件运行窗口（Bridge v1 + MuseTextChannel 多账号旁聊协议）。</summary>
public partial class PluginHostWindow : Window
{
    private readonly InstalledPlugin plugin;
    private readonly PluginStorage storage;
    private readonly string webViewUserDataDir;
    private readonly TextChannelHostBridge? bridge;
    private bool released;

    public PluginHostWindow(
        InstalledPlugin plugin,
        PluginManager manager,
        string appDataDir,
        TextChannelHostBridge? bridge = null)
    {
        InitializeComponent();
        this.plugin = plugin;
        this.storage = manager.OpenStorage(plugin.Manifest.Id);
        this.webViewUserDataDir = Path.Combine(appDataDir, "PluginWebView", plugin.Manifest.Id);
        this.bridge = bridge;

        Title = $"{plugin.Manifest.DisplayName(Strings.IsChinese)}  ·  v{plugin.Manifest.Version}";
        if (plugin.Manifest.Platform == "mobile")
        {
            Width = 440;
            Height = 820;
        }
        Loaded += async (_, _) => await InitWebViewAsync();
        Closed += (_, _) => ReleaseBridgeOnce();
    }

    private void ReleaseBridgeOnce()
    {
        if (released) return;
        released = true;
        try { bridge?.OnRelease(); } catch { }
    }

    private async Task InitWebViewAsync()
    {
        try
        {
            Directory.CreateDirectory(webViewUserDataDir);
            var env = await CoreWebView2Environment.CreateAsync(userDataFolder: webViewUserDataDir);
            await PluginWebView.EnsureCoreWebView2Async(env);

            var core = PluginWebView.CoreWebView2;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.AreDefaultContextMenusEnabled = false;

            var hostName = $"plugin-{plugin.Manifest.Id}.muse.local";
            core.SetVirtualHostNameToFolderMapping(
                hostName,
                plugin.InstallDir,
                CoreWebView2HostResourceAccessKind.DenyCors);

            var shim = PluginManager.BuildWindowsHostShimScript(
                plugin.Manifest,
                storage.Snapshot(),
                fuelMode: bridge?.AccountLoggedIn == true ? "live" : "demo",
                accountName: bridge?.AccountName ?? "",
                accountLoggedIn: bridge?.AccountLoggedIn == true,
                textChannelSupported: bridge != null,
                textChannelAccountsJson: bridge?.AccountsJson ?? "[]");
            await core.AddScriptToExecuteOnDocumentCreatedAsync(shim);

            core.WebMessageReceived += (_, args) => HandleWebMessage(args.WebMessageAsJson);

            core.NavigationStarting += (_, args) =>
            {
                if (!Uri.TryCreate(args.Uri, UriKind.Absolute, out var uri)) return;
                if (!string.Equals(uri.Host, hostName, StringComparison.OrdinalIgnoreCase)
                    && uri.Scheme != "about" && uri.Scheme != "blob" && uri.Scheme != "data")
                {
                    args.Cancel = true;
                }
            };

            core.Navigate($"https://{hostName}/{plugin.Manifest.Entry}");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, Title, MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void DispatchToPlugin(object payload)
    {
        var json = JsonSerializer.Serialize(payload);
        Dispatcher.BeginInvoke(new Action(() =>
        {
            try
            {
                _ = PluginWebView.CoreWebView2?.ExecuteScriptAsync(
                    $"window.__musePluginDispatch && window.__musePluginDispatch({json});");
            }
            catch { }
        }));
    }

    private void HandleWebMessage(string rawJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            var root = doc.RootElement;
            if (!root.TryGetProperty("action", out var actEl)) return;
            var action = actEl.GetString() ?? "";
            var hasPayload = root.TryGetProperty("payload", out var payload);

            switch (action)
            {
                case "storage.set":
                    if (hasPayload)
                    {
                        var k = payload.TryGetProperty("key", out var ke) ? ke.GetString() ?? "" : "";
                        var v = payload.TryGetProperty("value", out var ve) ? ve.GetString() ?? "" : "";
                        storage.Set(k, v);
                    }
                    break;
                case "storage.remove":
                    if (hasPayload)
                    {
                        var k = payload.TryGetProperty("key", out var ke) ? ke.GetString() ?? "" : "";
                        storage.Remove(k);
                    }
                    break;
                case "storage.clear":
                    storage.Clear();
                    break;
                case "fuel.sendTurn":
                    if (!plugin.Manifest.HasPermission("muse.fuel") || !hasPayload) break;
                    {
                        var reqId = payload.TryGetProperty("reqId", out var re) ? re.GetString() ?? "" : "";
                        var prompt = payload.TryGetProperty("prompt", out var pe) ? pe.GetString() ?? "" : "";
                        var newChat = payload.TryGetProperty("newChat", out var ne) && ne.ValueKind == JsonValueKind.True;
                        var stopMarker = payload.TryGetProperty("stopMarker", out var se) ? se.GetString() ?? "" : "";
                        if (bridge == null)
                        {
                            DispatchToPlugin(new
                            {
                                type = "fuelDone",
                                reqId,
                                error = "No fuel account available",
                                code = "DEMO_MODE",
                            });
                            break;
                        }
                        bridge.OnFuelTurn(
                            reqId,
                            prompt,
                            newChat,
                            stopMarker,
                            chunk => DispatchToPlugin(new { type = "fuelChunk", reqId, text = chunk }),
                            (text, error, code) =>
                            {
                                if (error != null) DispatchToPlugin(new { type = "fuelDone", reqId, error, code = code ?? "FUEL_ERROR" });
                                else DispatchToPlugin(new { type = "fuelDone", reqId, text = text ?? "" });
                            });
                    }
                    break;
                case "fuel.cancel":
                    bridge?.OnCancelTurn();
                    break;
                case "fuel.peek":
                    bridge?.OnPeekAccountChat(-1);
                    break;
                case "tc.warmUp":
                    if (!plugin.Manifest.HasPermission("muse.fuel.multi") || !hasPayload) break;
                    {
                        var reqId = payload.TryGetProperty("reqId", out var re) ? re.GetString() ?? "" : "";
                        var ids = new List<long>();
                        if (payload.TryGetProperty("accountIds", out var arr) && arr.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var el in arr.EnumerateArray())
                            {
                                if (el.TryGetInt64(out var id) && id > 0) ids.Add(id);
                            }
                        }
                        if (bridge == null)
                        {
                            DispatchToPlugin(new { type = "tcWarmUpDone", reqId, ok = false, count = 0 });
                            break;
                        }
                        bridge.OnWarmUp(ids, (ok, count) => DispatchToPlugin(new { type = "tcWarmUpDone", reqId, ok, count }));
                    }
                    break;
                case "tc.send":
                    if (!plugin.Manifest.HasPermission("muse.fuel.multi") || !hasPayload) break;
                    {
                        var reqId = payload.TryGetProperty("reqId", out var re) ? re.GetString() ?? "" : "";
                        var accId = payload.TryGetProperty("accountId", out var ae) && ae.TryGetInt64(out var parsedId) ? parsedId : 0L;
                        var prompt = payload.TryGetProperty("prompt", out var pe) ? pe.GetString() ?? "" : "";
                        var newChat = payload.TryGetProperty("newChat", out var ne) && ne.ValueKind == JsonValueKind.True;
                        var stopMarker = payload.TryGetProperty("stopMarker", out var se) ? se.GetString() ?? "" : "";
                        if (bridge == null || accId <= 0)
                        {
                            DispatchToPlugin(new
                            {
                                type = "fuelDone",
                                reqId,
                                error = "Multi-account text channel unavailable",
                                code = "UNAVAILABLE",
                            });
                            break;
                        }
                        bridge.OnSendTextChannel(
                            reqId,
                            accId,
                            prompt,
                            newChat,
                            stopMarker,
                            chunk => DispatchToPlugin(new { type = "fuelChunk", reqId, text = chunk }),
                            (text, error, code) =>
                            {
                                if (error != null) DispatchToPlugin(new { type = "fuelDone", reqId, error, code = code ?? "FUEL_ERROR" });
                                else DispatchToPlugin(new { type = "fuelDone", reqId, text = text ?? "" });
                            });
                    }
                    break;
                case "tc.cancel":
                    if (!plugin.Manifest.HasPermission("muse.fuel.multi") || !hasPayload) break;
                    {
                        var reqId = payload.TryGetProperty("reqId", out var re) ? re.GetString() ?? "" : "";
                        if (!string.IsNullOrEmpty(reqId)) bridge?.OnCancelRequest(reqId);
                    }
                    break;
                case "tc.cancelAccount":
                    if (!plugin.Manifest.HasPermission("muse.fuel.multi") || !hasPayload) break;
                    {
                        var accId = payload.TryGetProperty("accountId", out var ae) && ae.TryGetInt64(out var parsedId) ? parsedId : 0L;
                        if (accId > 0) bridge?.OnCancelAccount(accId);
                    }
                    break;
                case "tc.release":
                    if (!plugin.Manifest.HasPermission("muse.fuel.multi")) break;
                    bridge?.OnRelease();
                    break;
                case "tc.peek":
                    if (!plugin.Manifest.HasPermission("muse.fuel.multi") || !hasPayload) break;
                    {
                        var accId = payload.TryGetProperty("accountId", out var ae) && ae.TryGetInt64(out var parsedId) ? parsedId : 0L;
                        if (accId > 0) bridge?.OnPeekAccountChat(accId);
                    }
                    break;
            }
        }
        catch
        {
            // Ignore malformed messages from sandbox
        }
    }
}
