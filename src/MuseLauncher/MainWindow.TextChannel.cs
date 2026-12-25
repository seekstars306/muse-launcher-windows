using System.Text.Json;
using System.Windows;
using MuseLauncher.Core;

namespace MuseLauncher;

/// <summary>Muse 内部纯文字快速通道宿主协调（默认强制独立旁聊 /thread/new -> /thread/&lt;id&gt;）。</summary>
public partial class MainWindow
{
    private readonly MuseTextChannelRouter textChannelRouter = new();
    private readonly Dictionary<string, TextChannelCallback> textChannelCallbacks = new(StringComparer.Ordinal);
    private readonly Dictionary<long, AccountWebHost> textChannelHosts = new();
    private readonly Dictionary<long, Task<AccountWebHost?>> textChannelCreations = new();
    private readonly HashSet<long> pendingFuelNavAccounts = new();
    private readonly Dictionary<long, CancellationTokenSource> fuelNavWatchdogs = new();

    private sealed record TextChannelCallback(
        Action<string> OnChunk,
        Action<string?, string?, string?> Complete);

    private TextChannelHostBridge BuildTextChannelBridge(InstalledPlugin plugin)
    {
        var ownerTag = "plugin:" + plugin.Manifest.Id;
        var currentId = store.GetCurrentId();
        var currentAccount = store.FindById(currentId);
        var accountsJson = MuseFuelHelper.BuildTextChannelAccountsJson(store.All(), currentId, currentId);

        return new TextChannelHostBridge
        {
            AccountName = currentAccount?.Name ?? "",
            AccountLoggedIn = currentAccount?.Logged == true,
            AccountsJson = accountsJson,
            OnFuelTurn = (reqId, prompt, newChat, stopMarker, onChunk, done) =>
            {
                var targetId = store.GetCurrentId();
                var target = store.FindById(targetId);
                if (target == null)
                {
                    done(null, "No Muse account selected", "NOT_LOGGED_IN");
                    return;
                }
                EnqueueTextChannelRequest(reqId, target.Id, prompt, newChat, stopMarker, ownerTag, onChunk, done);
            },
            OnCancelTurn = () =>
            {
                var bulk = textChannelRouter.CancelOwner(ownerTag);
                FinishCancelledTextChannelRequests(bulk);
            },
            OnPeekAccountChat = accountId =>
            {
                var targetId = accountId > 0 ? accountId : store.GetCurrentId();
                if (store.FindById(targetId) == null) return;
                Dispatcher.BeginInvoke(new Action(async () =>
                {
                    Activate();
                    await SwitchTo(targetId, animate: true);
                }));
            },
            OnWarmUp = (accountIds, done) =>
            {
                var validIds = accountIds.Where(id => store.FindById(id) != null).Distinct().ToArray();
                textChannelRouter.PinAccounts(ownerTag, validIds);
                foreach (var id in validIds)
                    _ = EnsureTextChannelHostAsync(id);
                done(true, validIds.Length);
            },
            OnSendTextChannel = (reqId, accountId, prompt, newChat, stopMarker, onChunk, done) =>
                EnqueueTextChannelRequest(reqId, accountId, prompt, newChat, stopMarker, ownerTag, onChunk, done),
            OnCancelRequest = reqId =>
            {
                var target = textChannelRouter.FindRequest(reqId);
                if (target == null || !string.Equals(target.OwnerTag, ownerTag, StringComparison.Ordinal)) return;
                var res = textChannelRouter.CancelRequest(reqId);
                if (res.WasActive && res.Cancelled != null) StopFuelOnAccount(res.Cancelled.AccountId);
                if (res.Cancelled != null && textChannelCallbacks.Remove(res.Cancelled.RequestId, out var cb))
                    cb.Complete(null, "Cancelled", "CANCELLED");
                if (res.NextToStart != null) _ = StartTextChannelRequestAsync(res.NextToStart);
            },
            OnCancelAccount = accountId =>
            {
                var active = textChannelRouter.GetActiveRequest(accountId);
                if (active == null || !string.Equals(active.OwnerTag, ownerTag, StringComparison.Ordinal)) return;
                var res = textChannelRouter.CancelRequest(active.RequestId);
                if (res.WasActive) StopFuelOnAccount(accountId);
                if (res.Cancelled != null && textChannelCallbacks.Remove(res.Cancelled.RequestId, out var cb))
                    cb.Complete(null, "Cancelled", "CANCELLED");
                if (res.NextToStart != null) _ = StartTextChannelRequestAsync(res.NextToStart);
            },
            OnRelease = () =>
            {
                var bulk = textChannelRouter.CancelOwner(ownerTag);
                FinishCancelledTextChannelRequests(bulk);
            },
        };
    }

    private void EnqueueTextChannelRequest(
        string requestId,
        long accountId,
        string prompt,
        bool newChat,
        string stopMarker,
        string ownerTag,
        Action<string> onChunk,
        Action<string?, string?, string?> done)
    {
        if (store.FindById(accountId) == null)
        {
            done(null, "Account not found", "ACCOUNT_NOT_FOUND");
            return;
        }
        var req = new MuseTextChannelRouter.Request(
            requestId,
            accountId,
            prompt,
            newChat,
            stopMarker: stopMarker,
            ownerTag: ownerTag,
            sideChatOnly: true);
        var enq = textChannelRouter.Enqueue(req);
        if (!enq.Accepted)
        {
            done(null, "Failed to enqueue text-channel request", "ENQUEUE_FAILED");
            return;
        }
        textChannelCallbacks[req.RequestId] = new TextChannelCallback(onChunk, done);
        if (enq.StartNow) _ = StartTextChannelRequestAsync(req);
    }

    private async Task<AccountWebHost?> EnsureTextChannelHostAsync(long accountId)
    {
        if (closing) return null;
        if (sessions.Snapshot().TryGetValue(accountId, out var uiHost) && !uiHost.IsDisposed)
            return uiHost;
        if (textChannelHosts.TryGetValue(accountId, out var bgHost) && !bgHost.IsDisposed)
            return bgHost;
        if (textChannelCreations.TryGetValue(accountId, out var pending))
            return await pending;

        var account = store.FindById(accountId);
        if (account == null) return null;

        var task = CreateHeadlessTextChannelHostAsync(account);
        textChannelCreations[accountId] = task;
        try { return await task; }
        finally { textChannelCreations.Remove(accountId); }
    }

    private async Task<AccountWebHost?> CreateHeadlessTextChannelHostAsync(Account account)
    {
        try
        {
            var host = await AccountWebHost.CreateAsync(
                account.Id,
                new BrowserSessionConfiguration(account.Proxy, account.ForceProxy, ProfilePath(account.Id)),
                control => WebContainer.Children.Add(control),
                lifetime.Token,
                isDarkTheme: isDarkTheme,
                downloadDirectory: store.GetDownloadDirectory(),
                autoApproveLevel: autoApproveLevel,
                taskBoardEnabled: false);
            host.NavigationCompleted += OnTextChannelNavigationCompleted;
            host.FuelEventReceived += OnTextChannelFuelEvent;
            textChannelHosts[account.Id] = host;
            host.Navigate(MuseTextChannelRouter.SideChatNewUrl);
            return host;
        }
        catch (Exception ex)
        {
            Log.I("MuseTextChannel", $"create headless host failed id={account.Id} type={ex.GetType().Name}");
            return null;
        }
    }

    /// <summary>在主窗口切换账号前释放同 profile 的后台纯文字宿主，避免 WebView2 目录独占冲突。</summary>
    private async Task ReleaseTextChannelHostForUiAsync(long accountId)
    {
        if (textChannelCreations.TryGetValue(accountId, out var creating))
        {
            try { await creating; } catch { }
        }
        if (!textChannelHosts.Remove(accountId, out var bgHost)) return;
        StopFuelOnAccount(accountId);
        var bulk = textChannelRouter.CancelAccount(accountId);
        FinishCancelledTextChannelRequests(bulk);
        try { await bgHost.DisposeAsync(); } catch { }
    }

    private async Task DisposeAllTextChannelHostsAsync()
    {
        foreach (var cts in fuelNavWatchdogs.Values)
        {
            try { cts.Cancel(); cts.Dispose(); } catch { }
        }
        fuelNavWatchdogs.Clear();
        pendingFuelNavAccounts.Clear();

        var hosts = textChannelHosts.Values.ToArray();
        textChannelHosts.Clear();
        foreach (var host in hosts)
        {
            try { await host.DisposeAsync(); } catch { }
        }
    }

    private async Task StartTextChannelRequestAsync(MuseTextChannelRouter.Request req)
    {
        var host = await EnsureTextChannelHostAsync(req.AccountId);
        if (!textChannelRouter.IsActiveRequest(req.AccountId, req.RequestId)) return;
        if (host == null || host.IsDisposed)
        {
            CompleteTextChannelError(req.AccountId, req.RequestId, "Unable to open Muse session for account", "HOST_UNAVAILABLE");
            return;
        }

        host.ResumeIfSuspended();
        var currentUrl = host.CurrentUrl;
        var needsSideNav = req.SideChatOnly && !MuseTextChannelRouter.IsSideChatUrl(currentUrl);
        if (host.IsNavigating || string.IsNullOrEmpty(currentUrl))
        {
            BeginFuelNavigationWait(req.AccountId, req.RequestId);
            return;
        }
        if (needsSideNav)
        {
            BeginFuelNavigationWait(req.AccountId, req.RequestId);
            host.Navigate(MuseTextChannelRouter.SideChatNewUrl);
            return;
        }
        if (req.NewChat)
        {
            try
            {
                await host.EvaluateScriptRawAsync(MuseFuelHelper.BuildFuelBridgeScript());
                var raw = await host.EvaluateScriptRawAsync(MuseFuelHelper.BuildStartNewSideChatScript());
                if (!textChannelRouter.IsActiveRequest(req.AccountId, req.RequestId)) return;
                var action = string.IsNullOrWhiteSpace(raw) ? "" : JsonSerializer.Deserialize<string>(raw) ?? "";
                if (action == "stay")
                    await InjectAndSendFuelAsync(req, host);
                else
                    BeginFuelNavigationWait(req.AccountId, req.RequestId);
            }
            catch
            {
                BeginFuelNavigationWait(req.AccountId, req.RequestId);
                host.Navigate(MuseTextChannelRouter.SideChatNewUrl);
            }
            return;
        }
        await InjectAndSendFuelAsync(req, host);
    }

    private void BeginFuelNavigationWait(long accountId, string requestId)
    {
        pendingFuelNavAccounts.Add(accountId);
        if (fuelNavWatchdogs.Remove(accountId, out var old))
        {
            try { old.Cancel(); old.Dispose(); } catch { }
        }
        var cts = new CancellationTokenSource();
        fuelNavWatchdogs[accountId] = cts;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(18), cts.Token);
                _ = Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (!pendingFuelNavAccounts.Remove(accountId)) return;
                    if (!textChannelRouter.IsActiveRequest(accountId, requestId)) return;
                    CompleteTextChannelError(accountId, requestId, "Timed out loading Muse side chat", "NAV_TIMEOUT");
                }));
            }
            catch (OperationCanceledException) { }
        });
    }

    private async Task InjectAndSendFuelAsync(MuseTextChannelRouter.Request req, AccountWebHost host)
    {
        pendingFuelNavAccounts.Remove(req.AccountId);
        if (fuelNavWatchdogs.Remove(req.AccountId, out var cts))
        {
            try { cts.Cancel(); cts.Dispose(); } catch { }
        }
        try
        {
            await host.EvaluateScriptRawAsync(MuseFuelHelper.BuildFuelBridgeScript());
            await host.EvaluateScriptRawAsync(MuseFuelHelper.BuildSendPromptScript(
                req.RequestId, req.Prompt, req.StopMarker, req.SideChatOnly));
        }
        catch (Exception ex)
        {
            CompleteTextChannelError(req.AccountId, req.RequestId, ex.Message, "INJECT_FAILED");
        }
    }

    private void OnTextChannelNavigationCompleted(AccountWebHost host, bool success, string? error)
        => HandleTextChannelNavigationCompleted(host, host.CurrentUrl);

    private void HandleTextChannelNavigationCompleted(AccountWebHost host, string? url)
    {
        if (!pendingFuelNavAccounts.Contains(host.AccountId)) return;
        var req = textChannelRouter.GetActiveRequest(host.AccountId);
        if (req == null) return;
        if (req.SideChatOnly && !MuseTextChannelRouter.IsSideChatUrl(url))
        {
            if (MuseUrlHelper.IsMusePage(url))
                host.Navigate(MuseTextChannelRouter.SideChatNewUrl);
            return;
        }
        _ = InjectAndSendFuelAsync(req, host);
    }

    private void OnTextChannelFuelEvent(AccountWebHost host, string rawJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            if (!doc.RootElement.TryGetProperty("event", out var ev)) return;
            var type = ev.TryGetProperty("type", out var te) ? te.GetString() ?? "" : "";
            var requestId = ev.TryGetProperty("requestId", out var re) ? re.GetString() ?? "" : "";
            if (!textChannelRouter.IsActiveRequest(host.AccountId, requestId)) return;

            switch (type)
            {
                case "delta":
                    var delta = ev.TryGetProperty("text", out var de) ? de.GetString() ?? "" : "";
                    if (textChannelCallbacks.TryGetValue(requestId, out var dcb))
                        dcb.OnChunk(delta);
                    break;
                case "done":
                    var text = ev.TryGetProperty("text", out var xe) ? xe.GetString() ?? "" : "";
                    var done = textChannelRouter.Complete(host.AccountId, requestId);
                    if (done.Finished != null)
                    {
                        if (textChannelCallbacks.Remove(requestId, out var cb))
                            cb.Complete(text, null, null);
                        if (done.NextToStart != null) _ = StartTextChannelRequestAsync(done.NextToStart);
                    }
                    break;
                case "error":
                    var msg = ev.TryGetProperty("message", out var me) ? me.GetString() ?? "Muse request failed" : "Muse request failed";
                    var code = ev.TryGetProperty("code", out var ce) ? ce.GetString() ?? "FUEL_ERROR" : "FUEL_ERROR";
                    CompleteTextChannelError(host.AccountId, requestId, msg, code);
                    break;
            }
        }
        catch { }
    }

    private void StopFuelOnAccount(long accountId)
    {
        pendingFuelNavAccounts.Remove(accountId);
        if (fuelNavWatchdogs.Remove(accountId, out var cts))
        {
            try { cts.Cancel(); cts.Dispose(); } catch { }
        }
        AccountWebHost? host = null;
        if (sessions.Snapshot().TryGetValue(accountId, out var uiHost) && !uiHost.IsDisposed) host = uiHost;
        else if (textChannelHosts.TryGetValue(accountId, out var bgHost) && !bgHost.IsDisposed) host = bgHost;
        if (host != null) _ = host.EvaluateScriptRawAsync(MuseFuelHelper.BuildFuelStopScript());
    }

    private void FinishCancelledTextChannelRequests(MuseTextChannelRouter.BulkCancelResult bulk)
    {
        foreach (var accId in bulk.StoppedActiveAccounts) StopFuelOnAccount(accId);
        foreach (var req in bulk.CancelledRequests)
        {
            if (textChannelCallbacks.Remove(req.RequestId, out var cb))
                cb.Complete(null, "Cancelled", "CANCELLED");
        }
        foreach (var next in bulk.NextToStart) _ = StartTextChannelRequestAsync(next);
    }

    private void CompleteTextChannelError(long accountId, string requestId, string message, string code)
    {
        var done = textChannelRouter.Complete(accountId, requestId);
        if (done.Finished == null) return;
        pendingFuelNavAccounts.Remove(accountId);
        if (fuelNavWatchdogs.Remove(accountId, out var cts))
        {
            try { cts.Cancel(); cts.Dispose(); } catch { }
        }
        if (textChannelCallbacks.Remove(requestId, out var cb))
            cb.Complete(null, message, code);
        if (done.NextToStart != null) _ = StartTextChannelRequestAsync(done.NextToStart);
    }
}
