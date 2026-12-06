using System.Text;
using MuseLauncher.Core;
using Xunit;

namespace MuseLauncher.Core.Tests;

public sealed class WorkflowEngineTests : IDisposable
{
    private readonly string tempDir;
    private readonly SharedSpaceStore shared;
    private readonly WorkflowEngine engine;

    public WorkflowEngineTests()
    {
        tempDir = Path.Combine(Path.GetTempPath(), "muse_wf_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        shared = new SharedSpaceStore(tempDir);
        engine = new WorkflowEngine(shared);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
    }

    [Fact]
    public void CompileDag_ExtractsFencedJson_DetectsCycles_AndUnlocksRoots()
    {
        var ws = shared.CreateWorkspace("调研工作流", new long[] { 1, 2, 3 },
            new Dictionary<long, string> { [1] = "Planner号", [2] = "生图号", [3] = "盲审号" });
        engine.InitWorkflow(ws.Id, "做竞品调研和视觉对比", 1);

        // Cyclic DAG must be rejected
        var cyclic = """
            ```json
            {"nodes":[
              {"node_id":"N-01","title":"A","deps":["N-02"]},
              {"node_id":"N-02","title":"B","deps":["N-01"]}
            ]}
            ```
            """;
        Assert.Throws<InvalidDataException>(() => engine.CompileDagFromJson(ws.Id, cyclic));

        // Valid DAG embedded in assistant prose
        var validReply = """
            好的，这是我编译的工作流 DAG：
            ```json
            {
              "nodes": [
                {
                  "node_id": "N-01",
                  "title": "竞品检索",
                  "deps": [],
                  "required_caps": ["browser", "research"],
                  "instructions": "抓取三家竞品定价",
                  "required_fields": ["summary", "competitors"],
                  "min_artifacts": 0,
                  "critic_required": false
                },
                {
                  "node_id": "N-02",
                  "title": "视觉概念图",
                  "deps": ["N-01"],
                  "required_caps": ["image_gen"],
                  "instructions": "生成 2 张概念图",
                  "required_fields": ["summary"],
                  "min_artifacts": 2,
                  "critic_required": true
                }
              ]
            }
            ```
            """;
        var state = engine.CompileDagFromJson(ws.Id, validReply);
        Assert.Equal(2, state.Nodes.Count);
        Assert.Equal(WorkflowNodeStatus.Ready, state.Nodes[0].Status);
        Assert.Equal(WorkflowNodeStatus.Pending, state.Nodes[1].Status);
    }

    [Fact]
    public void EndToEnd_Dispatch_L1Gate_AutoUnlock_BlindCritic_AndSubDagHotPatch()
    {
        var names = new Dictionary<long, string> { [1] = "主力号", [2] = "生图号", [3] = "审查号" };
        var ws = shared.CreateWorkspace("全闭环测试", new long[] { 1, 2, 3 }, names);
        engine.InitWorkflow(ws.Id, "产出调研与概念图", 1, new Dictionary<long, IReadOnlyCollection<string>>
        {
            [1] = new[] { "research", "browser", "writing" },
            [2] = new[] { "image_gen", "writing" },
            [3] = new[] { "research", "writing" },
        });

        engine.CompileDagFromJson(ws.Id, """
            {
              "nodes": [
                {"node_id":"N-01","title":"竞品采集","deps":[],"required_caps":["browser"],"required_fields":["summary"],"min_artifacts":0,"critic_required":false},
                {"node_id":"N-02","title":"概念图生成","deps":["N-01"],"required_caps":["image_gen"],"required_fields":["summary"],"acceptance_criteria":["至少 1 张清晰图"],"min_artifacts":1,"critic_required":true}
              ]
            }
            """);

        // 1. Recommend & dispatch N-01 -> must pick account 1 (only browser-capable account)
        var rec1 = engine.RecommendAccountForNode(ws.Id, "N-01");
        Assert.True(rec1.AllCapsSatisfied);
        Assert.Equal(1, rec1.AccountId);
        var pkg1 = engine.ClaimAndBuildDispatch(ws.Id, "N-01", 1);
        Assert.Contains("N-01", pkg1.Prompt);

        // 2. L1 rejects missing required field -> inline correction prompt
        var badL1 = engine.SubmitNodeOutput(ws.Id, "N-01", "{\"other\":\"x\"}", 1, "主力号");
        Assert.False(badL1.Passed);
        Assert.Equal(WorkflowNodeStatus.Running, badL1.NewStatus);
        Assert.Contains("summary", badL1.CorrectionPrompt);

        // 3. L1 passes -> N-01 COMMITTED and N-02 automatically unlocked to READY!
        var okL1 = engine.SubmitNodeOutput(ws.Id, "N-01", "{\"summary\":\"竞品 A/B/C 定价差异分析完毕\"}", 1, "主力号");
        Assert.True(okL1.Passed);
        Assert.Equal(WorkflowNodeStatus.Committed, okL1.NewStatus);
        Assert.Contains("N-02", okL1.UnlockedNodeIds);

        // 4. Recommend N-02 -> picks account 2 (image_gen) and attaches N-01 upstream artifact!
        var rec2 = engine.RecommendAccountForNode(ws.Id, "N-02");
        Assert.Equal(2, rec2.AccountId);
        var pkg2 = engine.ClaimAndBuildDispatch(ws.Id, "N-02", 2);
        Assert.NotNull(pkg2.Attachment);

        // Add image artifact from account 2 and submit -> enters VERIFYING
        var img = Path.Combine(tempDir, "hero.png");
        File.WriteAllBytes(img, new byte[] { 0x89, 0x50, 0x4E, 0x47, 1, 2, 3 });
        shared.AddFile(ws.Id, img, 2, "生图号");
        var sub2 = engine.SubmitNodeOutput(ws.Id, "N-02", "{\"summary\":\"生成主视觉概念图\"}", 2, "生图号");
        Assert.True(sub2.Passed);
        Assert.Equal(WorkflowNodeStatus.Verifying, sub2.NewStatus);

        // 5. Blind Critic must recommend an account DIFFERENT from producer #2!
        var recCritic = engine.RecommendAccountForNode(ws.Id, "N-02", forCritic: true);
        Assert.NotEqual(2, recCritic.AccountId);
        var criticPkg = engine.BuildCriticDispatch(ws.Id, "N-02", recCritic.AccountId);
        Assert.True(criticPkg.IsCritic);
        Assert.NotNull(criticPkg.Attachment);

        // 6. Critic votes REPLAN -> triggers Sub-DAG hot-patch preserving N-01 COMMITTED!
        var replanRes = engine.SubmitCriticVerdict(ws.Id, "N-02",
            "{\"verdict\":\"REPLAN\",\"issues\":[\"需拆分线稿与上色两步\"],\"suggestions\":\"拆成 N-02A 和 N-02B\"}");
        Assert.Equal("REPLAN", replanRes.Verdict);
        Assert.Contains("N-01", replanRes.ReplanPrompt);

        var patched = engine.HotPatchSubDag(ws.Id, """
            {"nodes":[
              {"node_id":"N-02A","title":"线稿","deps":["N-01"],"required_caps":["image_gen"],"required_fields":["summary"]},
              {"node_id":"N-02B","title":"精修","deps":["N-02A"],"required_caps":["image_gen"],"required_fields":["summary"]}
            ]}
            """);
        Assert.Equal(2, patched.GraphVersion);
        Assert.Equal(WorkflowNodeStatus.Committed, patched.Nodes.Single(n => n.NodeId == "N-01").Status);
        Assert.Equal(WorkflowNodeStatus.Ready, patched.Nodes.Single(n => n.NodeId == "N-02A").Status);
        Assert.Equal(WorkflowNodeStatus.Pending, patched.Nodes.Single(n => n.NodeId == "N-02B").Status);
    }

    [Fact]
    public void CapabilityCircuitBreaker_CoolsDownSingleAccount_AndStopsPoisonPillCascade()
    {
        var ws = shared.CreateWorkspace("熔断测试", new long[] { 1, 2, 3 });
        engine.InitWorkflow(ws.Id, "批量生图", 1, new Dictionary<long, IReadOnlyCollection<string>>
        {
            [1] = new[] { "image_gen", "writing" },
            [2] = new[] { "image_gen", "writing" },
            [3] = new[] { "image_gen", "writing" },
        });
        engine.CompileDagFromJson(ws.Id, """
            {"nodes":[{"node_id":"N-01","title":"生图任务","deps":[],"required_caps":["image_gen"],"required_fields":["summary"]}]}
            """);

        engine.ClaimAndBuildDispatch(ws.Id, "N-01", 1);
        var trip1 = engine.TripCapabilityCircuitBreaker(ws.Id, "N-01", 1, "image_gen");
        Assert.False(trip1.PoisonPillDetected);
        Assert.Equal(WorkflowNodeStatus.Ready, trip1.NewStatus);
        Assert.NotEqual(1, trip1.RecommendedNextAccountId);

        // Second distinct account also fails same node + same capability -> Poison Pill detected!
        engine.ClaimAndBuildDispatch(ws.Id, "N-01", trip1.RecommendedNextAccountId);
        var trip2 = engine.TripCapabilityCircuitBreaker(ws.Id, "N-01", trip1.RecommendedNextAccountId, "image_gen");
        Assert.True(trip2.PoisonPillDetected);
        Assert.Equal(WorkflowNodeStatus.Rework, trip2.NewStatus);

        // Account #3 must NOT be cooled down
        var state = engine.GetWorkflow(ws.Id)!;
        var p3 = state.AccountProfiles.Single(p => p.AccountId == 3);
        Assert.Empty(p3.CapabilityCooldowns);
    }

    [Fact]
    public void ExportImportArchive_PreservesWorkflowStateAndRemapsArtifacts()
    {
        var ws = shared.CreateWorkspace("跨端工作流", new long[] { 1, 2 });
        engine.InitWorkflow(ws.Id, "跨端执行目标", 1);
        engine.CompileDagFromJson(ws.Id, """
            {"nodes":[
              {"node_id":"N-01","title":"步骤一","deps":[],"required_fields":["summary"]},
              {"node_id":"N-02","title":"步骤二","deps":["N-01"],"required_fields":["summary"]}
            ]}
            """);
        engine.ClaimAndBuildDispatch(ws.Id, "N-01", 1);
        engine.SubmitNodeOutput(ws.Id, "N-01", "{\"summary\":\"步骤一完成\"}", 1, "Muse 1");

        var zipPath = Path.Combine(tempDir, "wf.musespace.zip");
        shared.ExportWorkspaceArchive(ws.Id, zipPath);

        var store2 = new SharedSpaceStore(Path.Combine(tempDir, "target"));
        var engine2 = new WorkflowEngine(store2);
        var imported = store2.ImportWorkspaceArchive(zipPath, new long[] { 8, 9 });
        var wf2 = engine2.GetWorkflow(imported.Id);
        Assert.NotNull(wf2);
        Assert.Equal("跨端执行目标", wf2!.Goal);
        Assert.Equal(WorkflowNodeStatus.Committed, wf2.Nodes[0].Status);
        Assert.Equal(WorkflowNodeStatus.Ready, wf2.Nodes[1].Status);
        Assert.Single(wf2.Nodes[0].ArtifactItemIds);
        Assert.NotNull(store2.GetArtifactFilePath(imported.Id, wf2.Nodes[0].ArtifactItemIds[0]));
    }
}
