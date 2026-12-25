using MuseLauncher.Core;
using Xunit;

namespace MuseLauncher.Core.Tests;

public sealed class MuseTextChannelRouterTest
{
    [Fact]
    public void SideChatUrlClassification_MatchesOnlyThreadPaths()
    {
        Assert.True(MuseTextChannelRouter.IsSideChatUrl("https://muse.ai/thread/new"));
        Assert.True(MuseTextChannelRouter.IsSideChatUrl("https://muse.ai/thread/abc123"));
        Assert.True(MuseTextChannelRouter.IsSideChatUrl("https://www.muse.ai/thread/xyz-9?foo=1"));
        Assert.False(MuseTextChannelRouter.IsSideChatUrl("https://muse.ai/"));
        Assert.False(MuseTextChannelRouter.IsSideChatUrl("https://muse.ai/thread/"));
        Assert.False(MuseTextChannelRouter.IsSideChatUrl("https://example.com/thread/new"));

        Assert.True(MuseTextChannelRouter.IsNewSideChatDraftUrl("https://muse.ai/thread/new"));
        Assert.True(MuseTextChannelRouter.IsNewSideChatDraftUrl("https://muse.ai/thread/new/"));
        Assert.False(MuseTextChannelRouter.IsNewSideChatDraftUrl("https://muse.ai/thread/abc123"));
        Assert.False(MuseTextChannelRouter.IsNewSideChatDraftUrl("https://muse.ai/"));
    }

    [Fact]
    public void EnqueueAndComplete_ParallelAcrossAccounts_FifoPerAccount()
    {
        var router = new MuseTextChannelRouter();
        var r1a = new MuseTextChannelRouter.Request("r1a", 1, "p1", true, ownerTag: "plugin:tavern");
        var r2a = new MuseTextChannelRouter.Request("r2a", 2, "p2", true, ownerTag: "plugin:tavern");
        var r1b = new MuseTextChannelRouter.Request("r1b", 1, "p3", false, ownerTag: "plugin:tavern");

        Assert.True(r1a.SideChatOnly);

        var e1a = router.Enqueue(r1a);
        var e2a = router.Enqueue(r2a);
        var e1b = router.Enqueue(r1b);

        Assert.True(e1a.Accepted && e1a.StartNow);
        Assert.True(e2a.Accepted && e2a.StartNow);
        Assert.True(e1b.Accepted && !e1b.StartNow);
        Assert.Equal(1, e1b.QueueDepth);
        Assert.Equal(3, router.TotalInFlightCount);

        Assert.False(router.Enqueue(r1a).Accepted);
        Assert.Null(router.Complete(1, "r1b").Finished);

        var done1a = router.Complete(1, "r1a");
        Assert.Equal("r1a", done1a.Finished?.RequestId);
        Assert.Equal("r1b", done1a.NextToStart?.RequestId);
        Assert.True(router.IsActiveRequest(1, "r1b"));
        Assert.True(router.IsActiveRequest(2, "r2a"));
    }

    [Fact]
    public void CancelOwner_PromotesOtherOwnerAndReleasesPins()
    {
        var router = new MuseTextChannelRouter();
        router.PinAccounts("plugin:a", new long[] { 1, 2 });
        router.PinAccounts("plugin:b", new long[] { 2, 3 });
        Assert.Equal(new long[] { 1, 2, 3 }.ToHashSet(), router.GetProtectedAccountIds());

        router.Enqueue(new MuseTextChannelRouter.Request("a1", 1, "hi", true, ownerTag: "plugin:a"));
        router.Enqueue(new MuseTextChannelRouter.Request("b1", 1, "yo", true, ownerTag: "plugin:b"));

        var res = router.CancelOwner("plugin:a");
        Assert.Single(res.CancelledRequests);
        Assert.Equal("a1", res.CancelledRequests[0].RequestId);
        Assert.Contains(1L, res.StoppedActiveAccounts);
        Assert.Single(res.NextToStart);
        Assert.Equal("b1", res.NextToStart[0].RequestId);
        Assert.True(router.IsActiveRequest(1, "b1"));
        Assert.True(router.IsProtected(1));
        Assert.True(router.IsProtected(2));
        Assert.True(router.IsProtected(3));

        router.ReleasePins("plugin:b");
        Assert.True(router.IsProtected(1));
        Assert.False(router.IsProtected(2));
        Assert.False(router.IsProtected(3));
    }

    [Fact]
    public void PluginManifestAndWindowsShim_ExposeTextChannel()
    {
        const string json = """
        {
          "id": "liars-tavern",
          "name": "奇幻酒馆",
          "version": "1.0.0",
          "bridgeVersion": 1,
          "platform": "multi",
          "entry": "index.html",
          "permissions": ["muse.fuel", "muse.fuel.multi", "storage"]
        }
        """;
        var mf = PluginManifest.Parse(json);
        Assert.True(mf.HasPermission("muse.fuel.multi"));

        var accountsJson = MuseFuelHelper.BuildTextChannelAccountsJson(
            new[]
            {
                new Account(1, "Main") { Avatar = "M", Logged = true },
                new Account(2, "Sub") { Avatar = "S", Logged = true },
            },
            currentId: 1);

        var shim = PluginManager.BuildWindowsHostShimScript(
            mf,
            new Dictionary<string, string>(),
            fuelMode: "live",
            accountName: "Main",
            accountLoggedIn: true,
            textChannelSupported: true,
            textChannelAccountsJson: accountsJson);

        Assert.Contains("host.textChannel", shim);
        Assert.Contains("listAccounts", shim);
        Assert.Contains("warmUp", shim);
        Assert.Contains("\"name\":\"Sub\"", shim);

        var bridge = MuseFuelHelper.BuildFuelBridgeScript();
        Assert.Contains("NOT_IN_SIDE_CHAT", bridge);
        Assert.Contains("__museFuel", bridge);
    }
}
