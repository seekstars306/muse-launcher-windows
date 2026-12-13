using System.IO;
using System.Text.Json;
using System.Windows;
using Microsoft.Web.WebView2.Core;
using MuseLauncher.Core;

namespace MuseLauncher;

/// <summary>独立沙箱 WebView2 插件运行窗口（Bridge v1 协议）。</summary>
public partial class PluginHostWindow : Window
{
    private readonly InstalledPlugin plugin;
    private readonly PluginStorage storage;
    private readonly string webViewUserDataDir;

    public PluginHostWindow(InstalledPlugin plugin, PluginManager manager, string appDataDir)
    {
        InitializeComponent();
        this.plugin = plugin;
        this.storage = manager.OpenStorage(plugin.Manifest.Id);
        this.webViewUserDataDir = Path.Combine(appDataDir, "PluginWebView", plugin.Manifest.Id);

        Title = $"{plugin.Manifest.DisplayName(Strings.IsChinese)}  ·  v{plugin.Manifest.Version}";
        if (plugin.Manifest.Platform == "mobile")
        {
            Width = 440;
            Height = 820;
        }
        Loaded += async (_, _) => await InitWebViewAsync();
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
                fuelMode: "demo",
                accountName: "",
                accountLoggedIn: false);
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
                    if (hasPayload)
                    {
                        var reqId = payload.TryGetProperty("reqId", out var re) ? re.GetString() ?? "" : "";
                        var ev = JsonSerializer.Serialize(new
                        {
                            type = "fuelDone",
                            reqId,
                            error = "Offline mode on desktop host",
                            code = "DEMO_MODE",
                        });
                        _ = PluginWebView.CoreWebView2?.ExecuteScriptAsync($"window.__musePluginDispatch && window.__musePluginDispatch({ev});");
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
