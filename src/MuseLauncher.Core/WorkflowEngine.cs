using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MuseLauncher.Core;

public static class WorkflowNodeStatus
{
    public const string Pending = "PENDING";
    public const string Ready = "READY";
    public const string Running = "RUNNING";
    public const string Verifying = "VERIFYING";
    public const string Rework = "REWORK";
    public const string Committed = "COMMITTED";
    public const string Failed = "FAILED";
}

public sealed class AccountCapabilityProfile
{
    [JsonPropertyName("accountId")]
    public long AccountId { get; set; }

    [JsonPropertyName("capabilities")]
    public List<string> Capabilities { get; set; } = new();

    [JsonPropertyName("capabilityCooldowns")]
    public Dictionary<string, long> CapabilityCooldowns { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class WorkflowNode
{
    [JsonPropertyName("nodeId")]
    public string NodeId { get; set; } = "";

    [JsonPropertyName("title")]
    public string Title { get; set; } = "";

    [JsonPropertyName("deps")]
    public List<string> Deps { get; set; } = new();

    [JsonPropertyName("requiredCaps")]
    public List<string> RequiredCaps { get; set; } = new();

    [JsonPropertyName("instructions")]
    public string Instructions { get; set; } = "";

    [JsonPropertyName("requiredFields")]
    public List<string> RequiredFields { get; set; } = new();

    [JsonPropertyName("acceptanceCriteria")]
    public List<string> AcceptanceCriteria { get; set; } = new();

    [JsonPropertyName("minArtifacts")]
    public int MinArtifacts { get; set; }

    [JsonPropertyName("criticRequired")]
    public bool CriticRequired { get; set; }

    [JsonPropertyName("status")]
    public string Status { get; set; } = WorkflowNodeStatus.Pending;

    [JsonPropertyName("assignedAccountId")]
    public long AssignedAccountId { get; set; }

    [JsonPropertyName("criticAccountId")]
    public long CriticAccountId { get; set; }

    [JsonPropertyName("attempt")]
    public int Attempt { get; set; }

    [JsonPropertyName("l1Retries")]
    public int L1Retries { get; set; }

    [JsonPropertyName("reworkCount")]
    public int ReworkCount { get; set; }

    [JsonPropertyName("maxReworks")]
    public int MaxReworks { get; set; } = 3;

    [JsonPropertyName("claimedAtMs")]
    public long ClaimedAtMs { get; set; }

    [JsonPropertyName("leaseExpireAtMs")]
    public long LeaseExpireAtMs { get; set; }

    [JsonPropertyName("graphVersion")]
    public int GraphVersion { get; set; } = 1;

    [JsonPropertyName("outputJson")]
    public string OutputJson { get; set; } = "";

    [JsonPropertyName("outputSummary")]
    public string OutputSummary { get; set; } = "";

    [JsonPropertyName("artifactItemIds")]
    public List<string> ArtifactItemIds { get; set; } = new();

    [JsonPropertyName("reworkFeedback")]
    public string ReworkFeedback { get; set; } = "";

    [JsonPropertyName("trippedAccountsByCap")]
    public Dictionary<string, List<long>> TrippedAccountsByCap { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class WorkflowState
{
    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion { get; set; } = WorkflowEngine.CurrentSchemaVersion;

    [JsonPropertyName("workspaceId")]
    public string WorkspaceId { get; set; } = "";

    [JsonPropertyName("goal")]
    public string Goal { get; set; } = "";

    [JsonPropertyName("plannerAccountId")]
    public long PlannerAccountId { get; set; }

    [JsonPropertyName("graphVersion")]
    public int GraphVersion { get; set; } = 1;

    [JsonPropertyName("replanCount")]
    public int ReplanCount { get; set; }

    [JsonPropertyName("maxReplans")]
    public int MaxReplans { get; set; } = 3;

    [JsonPropertyName("pendingReplanReason")]
    public string PendingReplanReason { get; set; } = "";

    [JsonPropertyName("createdAtMs")]
    public long CreatedAtMs { get; set; }

    [JsonPropertyName("updatedAtMs")]
    public long UpdatedAtMs { get; set; }

    [JsonPropertyName("accountProfiles")]
    public List<AccountCapabilityProfile> AccountProfiles { get; set; } = new();

    [JsonPropertyName("nodes")]
    public List<WorkflowNode> Nodes { get; set; } = new();
}

public sealed record AccountRecommendation(long AccountId, bool AllCapsSatisfied, string Reason);

public sealed record WorkflowDispatchPackage(
    string WorkspaceId,
    string NodeId,
    long TargetAccountId,
    bool IsCritic,
    string Prompt,
    SharedFeedPayload? Attachment);

public sealed record L1SubmitResult(
    bool Passed,
    string NewStatus,
    IReadOnlyList<string> Errors,
    string CorrectionPrompt,
    IReadOnlyList<string> UnlockedNodeIds);

public sealed record CriticSubmitResult(
    string Verdict,
    string NewStatus,
    IReadOnlyList<string> Issues,
    IReadOnlyList<string> UnlockedNodeIds,
    string ReplanPrompt);

public sealed record CircuitBreakerResult(
    bool PoisonPillDetected,
    string NewStatus,
    string Message,
    long RecommendedNextAccountId);

/// <summary>
/// 本地确定性多账号联合工作流引擎（DAG 编译与无环校验、拓扑推进、能力过滤与防毒丸熔断器、L1 契约门控、异号盲审 Critic、Sub-DAG 热修补）。
/// 与 Android 端 WorkflowEngine.java 共享完全一致的 workflow.json v1 协议。
/// </summary>
public sealed class WorkflowEngine
{
    public const int CurrentSchemaVersion = 1;
    public const int MaxNodesPerDag = 30;
    public const int MaxL1InlineRetries = 2;
    public const long DefaultLeaseMs = 30L * 60 * 1000;
    public const long DefaultCooldownMs = 12L * 60 * 60 * 1000;

    public static readonly string[] KnownCapabilities =
    {
        "research", "browser", "writing", "code", "image_gen", "video_gen"
    };

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
    };

    private readonly object gate = new();
    private readonly SharedSpaceStore sharedSpace;

    public WorkflowEngine(SharedSpaceStore sharedSpaceStore)
    {
        sharedSpace = sharedSpaceStore ?? throw new ArgumentNullException(nameof(sharedSpaceStore));
    }

    public WorkflowState? GetWorkflow(string workspaceId)
    {
        if (string.IsNullOrWhiteSpace(workspaceId)) return null;
        lock (gate)
        {
            var path = TryWorkflowPathNoLock(workspaceId);
            if (path == null || !File.Exists(path)) return null;
            return LoadStateNoLock(workspaceId, path);
        }
    }

    public WorkflowState InitWorkflow(
        string workspaceId,
        string goal,
        long plannerAccountId,
        IReadOnlyDictionary<long, IReadOnlyCollection<string>>? accountCapabilities = null)
    {
        if (string.IsNullOrWhiteSpace(goal))
            throw new ArgumentException("工作流总目标不能为空", nameof(goal));

        var wsInfo = sharedSpace.GetWorkspaceInfo(workspaceId)
            ?? throw new InvalidOperationException("共享项目不存在");
        sharedSpace.EnsureAccountBound(workspaceId, plannerAccountId);

        lock (gate)
        {
            var now = NowMs();
            var profiles = new List<AccountCapabilityProfile>(wsInfo.BoundAccountIds.Count);
            foreach (var acctId in wsInfo.BoundAccountIds)
            {
                List<string> caps;
                if (accountCapabilities != null && accountCapabilities.TryGetValue(acctId, out var rawCaps) && rawCaps != null && rawCaps.Count > 0)
                {
                    caps = rawCaps.Select(NormalizeCapability).Where(c => !string.IsNullOrEmpty(c)).Distinct(StringComparer.Ordinal).ToList();
                }
                else
                {
                    caps = new List<string> { "research", "browser", "writing", "code" };
                }
                if (caps.Count == 0) caps.Add("writing");
                profiles.Add(new AccountCapabilityProfile
                {
                    AccountId = acctId,
                    Capabilities = caps,
                });
            }

            var state = new WorkflowState
            {
                SchemaVersion = CurrentSchemaVersion,
                WorkspaceId = workspaceId,
                Goal = goal.Trim(),
                PlannerAccountId = plannerAccountId,
                GraphVersion = 1,
                ReplanCount = 0,
                MaxReplans = 3,
                PendingReplanReason = "",
                CreatedAtMs = now,
                UpdatedAtMs = now,
                AccountProfiles = profiles,
                Nodes = new List<WorkflowNode>(),
            };
            SaveStateNoLock(workspaceId, state);
            return state;
        }
    }

    public string BuildPlannerPrompt(string workspaceId, bool chinese = true)
    {
        var state = GetWorkflow(workspaceId) ?? throw new InvalidOperationException("尚未初始化工作流");
        var wsInfo = sharedSpace.GetWorkspaceInfo(workspaceId) ?? throw new InvalidOperationException("项目不存在");
        var capsList = string.Join(", ", KnownCapabilities);
        var poolDesc = new StringBuilder();
        for (var i = 0; i < wsInfo.BoundAccountIds.Count; i++)
        {
            var id = wsInfo.BoundAccountIds[i];
            var name = i < wsInfo.BoundAccountNames.Count ? wsInfo.BoundAccountNames[i] : ("Muse " + id);
            var prof = state.AccountProfiles.FirstOrDefault(p => p.AccountId == id);
            var caps = prof != null ? string.Join(",", prof.Capabilities) : "writing";
            poolDesc.AppendLine($"- {name} (id={id}): [{caps}]");
        }

        if (chinese)
        {
            return $$"""
                [多账号联合工作流 · Planner 编译阶段]
                项目名称：{{wsInfo.Name}}
                业务总目标：{{state.Goal}}

                可用参与账号与能力池：
                {{poolDesc}}
                请将上述业务总目标拆解为一个可执行的有向无环图（DAG，建议 2~8 个节点，最多 {{MaxNodesPerDag}} 个节点），**只输出一个标准 JSON 代码块**，格式严格如下：
                ```json
                {
                  "nodes": [
                    {
                      "node_id": "N-01",
                      "title": "节点简短标题",
                      "deps": [],
                      "required_caps": ["research", "browser"],
                      "instructions": "给执行账号的明确任务说明与交付要求",
                      "required_fields": ["summary", "key_findings"],
                      "acceptance_criteria": ["列出至少 3 项可核验要点"],
                      "min_artifacts": 0,
                      "critic_required": false
                    }
                  ]
                }
                ```
                硬性约束：
                1. `required_caps` 只能从以下枚举选择：{{capsList}}；
                2. `deps` 只能引用已定义的上游 `node_id`，严禁循环依赖；
                3. 需要生成图片/视频/文档文件并下载归档的节点，将 `min_artifacts` 设为所需最少文件数；
                4. 关键里程碑或最终交付节点建议将 `critic_required` 设为 `true`（将自动派发给另一个账号盲审）。
                """;
        }

        return $$"""
            [Multi-Account Workflow · Planner Compilation]
            Project: {{wsInfo.Name}}
            Goal: {{state.Goal}}

            Bound Account Pool & Capabilities:
            {{poolDesc}}
            Decompose this goal into an executable DAG (2-8 nodes recommended, max {{MaxNodesPerDag}}). Output **one strict JSON code block** with this exact structure:
            ```json
            {
              "nodes": [
                {
                  "node_id": "N-01",
                  "title": "Short node title",
                  "deps": [],
                  "required_caps": ["research", "browser"],
                  "instructions": "Clear task instructions and deliverables for the worker account",
                  "required_fields": ["summary", "key_findings"],
                  "acceptance_criteria": ["At least 3 verifiable points"],
                  "min_artifacts": 0,
                  "critic_required": false
                }
              ]
            }
            ```
            Rules:
            1. `required_caps` must be chosen from: {{capsList}};
            2. `deps` must only reference valid upstream `node_id` values with zero cycles;
            3. Set `min_artifacts` > 0 for nodes that must produce downloadable files/images;
            4. Set `critic_required: true` for critical milestones to trigger cross-account blind review.
            """;
    }

    public WorkflowState CompileDagFromJson(string workspaceId, string rawTextOrJson)
    {
        lock (gate)
        {
            var state = RequireStateNoLock(workspaceId);
            var parsedNodes = ParseDagNodes(rawTextOrJson, state.GraphVersion);
            ValidateDagAcyclicAndRefs(parsedNodes, preservedCommittedIds: null);

            state.Nodes = parsedNodes;
            state.PendingReplanReason = "";
            UnlockReadyNodesNoLock(state);
            state.UpdatedAtMs = NowMs();
            SaveStateNoLock(workspaceId, state);
            return state;
        }
    }

    /// <summary>
    /// Sub-DAG 局部热修补：保留所有已 COMMITTED 节点及产物，仅替换未完成子图并递增 graphVersion。
    /// </summary>
    public WorkflowState HotPatchSubDag(string workspaceId, string rawTextOrJson)
    {
        lock (gate)
        {
            var state = RequireStateNoLock(workspaceId);
            if (state.ReplanCount >= state.MaxReplans)
                throw new InvalidOperationException($"已达到最大局部重规划次数上限 ({state.MaxReplans})");

            var committed = state.Nodes
                .Where(n => string.Equals(n.Status, WorkflowNodeStatus.Committed, StringComparison.Ordinal))
                .ToList();
            var committedIds = committed.Select(n => n.NodeId).ToHashSet(StringComparer.Ordinal);

            var nextVersion = state.GraphVersion + 1;
            var incoming = ParseDagNodes(rawTextOrJson, nextVersion)
                .Where(n => !committedIds.Contains(n.NodeId))
                .ToList();
            if (incoming.Count == 0)
                throw new InvalidDataException("修补子图未包含任何新的未完成节点");
            if (committed.Count + incoming.Count > MaxNodesPerDag)
                throw new InvalidDataException($"合并后节点总数超过上限 ({MaxNodesPerDag})");

            ValidateDagAcyclicAndRefs(incoming, committedIds);

            state.GraphVersion = nextVersion;
            state.ReplanCount++;
            state.PendingReplanReason = "";
            state.Nodes = committed.Concat(incoming).ToList();
            UnlockReadyNodesNoLock(state);
            state.UpdatedAtMs = NowMs();
            SaveStateNoLock(workspaceId, state);
            return state;
        }
    }

    public string BuildReplanPrompt(string workspaceId, string? reason = null, bool chinese = true)
    {
        var state = GetWorkflow(workspaceId) ?? throw new InvalidOperationException("工作流不存在");
        var committedText = new StringBuilder();
        foreach (var n in state.Nodes.Where(x => x.Status == WorkflowNodeStatus.Committed))
        {
            committedText.AppendLine($"- {n.NodeId} ({n.Title}): {SharedSpaceStore.SummarizeText(n.OutputSummary, 100)} [artifacts={n.ArtifactItemIds.Count}]");
        }
        if (committedText.Length == 0) committedText.AppendLine("- (暂无已完成节点)");

        var failedText = new StringBuilder();
        foreach (var n in state.Nodes.Where(x => x.Status != WorkflowNodeStatus.Committed))
        {
            failedText.AppendLine($"- {n.NodeId} ({n.Title}) [{n.Status}]: {n.ReworkFeedback}");
        }

        var why = !string.IsNullOrWhiteSpace(reason) ? reason : state.PendingReplanReason;
        if (chinese)
        {
            return $$"""
                [多账号联合工作流 · Sub-DAG 局部热修补]
                业务总目标：{{state.Goal}}
                触发重规划原因：{{why}}

                已验收固化（COMMITTED，请直接复用其 node_id 作为上游 deps，不要重写）：
                {{committedText}}
                原未完成/受阻子图：
                {{failedText}}
                请仅对剩余未完成工作输出修补后的子图 JSON（同标准 `{"nodes":[...]}` 格式，允许引用已固化的上游 `node_id`）。
                """;
        }
        return $$"""
            [Multi-Account Workflow · Sub-DAG Hot-Patch]
            Goal: {{state.Goal}}
            Replan Reason: {{why}}

            Preserved COMMITTED nodes (reuse their node_id in `deps`, do not recreate):
            {{committedText}}
            Unfinished / Blocked nodes:
            {{failedText}}
            Output a patched Sub-DAG JSON (`{"nodes":[...]}`) covering only the remaining work.
            """;
    }

    public AccountRecommendation RecommendAccountForNode(string workspaceId, string nodeId, bool forCritic = false)
    {
        lock (gate)
        {
            var state = RequireStateNoLock(workspaceId);
            var wsInfo = sharedSpace.GetWorkspaceInfo(workspaceId)
                ?? throw new InvalidOperationException("共享项目不存在");
            var node = RequireNodeNoLock(state, nodeId);
            var now = NowMs();

            var boundIds = wsInfo.BoundAccountIds;
            if (boundIds.Count == 0) return new AccountRecommendation(0, false, "无绑定账号");

            var candidates = boundIds.ToList();
            if (forCritic && candidates.Count > 1 && node.AssignedAccountId > 0)
            {
                candidates = candidates.Where(id => id != node.AssignedAccountId).ToList();
            }

            var reqCaps = forCritic ? new List<string>() : node.RequiredCaps;
            var eligible = new List<long>();
            foreach (var acctId in candidates)
            {
                var prof = state.AccountProfiles.FirstOrDefault(p => p.AccountId == acctId);
                if (reqCaps.Count == 0 || AccountSupportsCaps(prof, reqCaps, now))
                    eligible.Add(acctId);
            }

            bool satisfied = eligible.Count > 0;
            var pool = satisfied ? eligible : candidates;

            var chosen = pool
                .OrderBy(id => CountActiveLoadNoLock(state, id))
                .ThenBy(id => CountActiveCooldownsNoLock(state, id, now))
                .ThenBy(id => id)
                .First();

            var reason = forCritic
                ? (chosen != node.AssignedAccountId ? "异号盲审推荐" : "单账号项目复核")
                : (satisfied ? "能力匹配且负载最低" : "所有绑定账号对应能力冷却中，已回退最低负载号");
            return new AccountRecommendation(chosen, satisfied, reason);
        }
    }

    public WorkflowDispatchPackage ClaimAndBuildDispatch(
        string workspaceId, string nodeId, long targetAccountId, bool chinese = true)
    {
        sharedSpace.EnsureAccountBound(workspaceId, targetAccountId);
        lock (gate)
        {
            var state = RequireStateNoLock(workspaceId);
            var node = RequireNodeNoLock(state, nodeId);
            if (node.Status is not (WorkflowNodeStatus.Ready or WorkflowNodeStatus.Rework or WorkflowNodeStatus.Running))
                throw new InvalidOperationException($"节点 {nodeId} 当前状态为 {node.Status}，不可派发");

            var now = NowMs();
            if (node.Status != WorkflowNodeStatus.Running || node.AssignedAccountId != targetAccountId)
            {
                node.Attempt++;
                node.L1Retries = 0;
            }
            node.AssignedAccountId = targetAccountId;
            node.Status = WorkflowNodeStatus.Running;
            node.ClaimedAtMs = now;
            node.LeaseExpireAtMs = now + DefaultLeaseMs;
            state.UpdatedAtMs = now;
            SaveStateNoLock(workspaceId, state);

            // 收集所有上游 deps 已提交产物
            var upstreamArtifactIds = new List<string>();
            var upstreamBrief = new StringBuilder();
            foreach (var depId in node.Deps)
            {
                var dep = state.Nodes.FirstOrDefault(n => string.Equals(n.NodeId, depId, StringComparison.Ordinal));
                if (dep == null) continue;
                upstreamArtifactIds.AddRange(dep.ArtifactItemIds);
                upstreamBrief.AppendLine($"- {dep.NodeId} ({dep.Title}): {dep.OutputSummary}");
            }

            SharedFeedPayload? attachment = null;
            var distinctUpstream = upstreamArtifactIds.Distinct(StringComparer.Ordinal).ToList();
            if (distinctUpstream.Count > 0)
            {
                try
                {
                    attachment = sharedSpace.PrepareFeedPayload(workspaceId, targetAccountId, distinctUpstream, chinese);
                }
                catch
                {
                    attachment = null;
                }
            }

            var prompt = BuildExecutionEnvelopePrompt(state, node, upstreamBrief.ToString(), attachment, chinese);
            return new WorkflowDispatchPackage(workspaceId, node.NodeId, targetAccountId, false, prompt, attachment);
        }
    }

    public L1SubmitResult SubmitNodeOutput(
        string workspaceId,
        string nodeId,
        string rawJsonOrText,
        long submittingAccountId,
        string? submittingAccountName = null,
        IReadOnlyCollection<string>? explicitArtifactIds = null,
        bool chinese = true)
    {
        sharedSpace.EnsureAccountBound(workspaceId, submittingAccountId);
        lock (gate)
        {
            var state = RequireStateNoLock(workspaceId);
            var node = RequireNodeNoLock(state, nodeId);
            if (node.Status is not (WorkflowNodeStatus.Running or WorkflowNodeStatus.Rework or WorkflowNodeStatus.Ready))
                throw new InvalidOperationException($"节点 {nodeId} 当前状态为 {node.Status}，无法提交");

            var errors = new List<string>();
            var extractedJson = ExtractJsonObject(rawJsonOrText);
            JsonDocument? doc = null;
            if (extractedJson == null)
            {
                errors.Add(chinese ? "未检测到合法 JSON 输出块" : "No valid JSON object found in output");
            }
            else
            {
                try
                {
                    doc = JsonDocument.Parse(extractedJson);
                    if (doc.RootElement.ValueKind != JsonValueKind.Object)
                        errors.Add(chinese ? "JSON 根节点必须是对象 `{...}`" : "JSON root must be an object");
                }
                catch (JsonException ex)
                {
                    errors.Add((chinese ? "JSON 语法错误: " : "JSON parse error: ") + ex.Message);
                }
            }

            using (doc)
            {
                if (doc != null && doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (var reqField in node.RequiredFields)
                    {
                        if (string.IsNullOrWhiteSpace(reqField)) continue;
                        if (!TryGetPropertyCaseInsensitive(doc.RootElement, reqField, out var prop) || IsEmptyJsonValue(prop))
                        {
                            errors.Add(chinese
                                ? $"缺少必填字段或内容为空：`{reqField}`"
                                : $"Missing or empty required field: `{reqField}`");
                        }
                    }
                }

                // 自动汇集本次认领之后该账号落入共享区的产物 + 显式指定的产物
                var manifest = sharedSpace.GetManifest(workspaceId);
                var artifactIds = new HashSet<string>(StringComparer.Ordinal);
                if (explicitArtifactIds != null)
                {
                    foreach (var id in explicitArtifactIds)
                    {
                        if (!string.IsNullOrWhiteSpace(id)) artifactIds.Add(id);
                    }
                }
                foreach (var item in manifest.Items)
                {
                    if (item.SourceAccountId == submittingAccountId
                        && item.CreatedAtMs >= Math.Max(0, node.ClaimedAtMs - 2000)
                        && !item.FileName.StartsWith(node.NodeId + "_output", StringComparison.OrdinalIgnoreCase))
                    {
                        artifactIds.Add(item.Id);
                    }
                }

                // 校验产物真实存在且体积非空
                var validArtifactIds = new List<string>();
                foreach (var aid in artifactIds)
                {
                    var p = sharedSpace.GetArtifactFilePath(workspaceId, aid);
                    if (p != null && new FileInfo(p).Length > 0)
                        validArtifactIds.Add(aid);
                }
                if (validArtifactIds.Count < node.MinArtifacts)
                {
                    errors.Add(chinese
                        ? $"产物文件数不足：需要至少 {node.MinArtifacts} 个有效文件，当前已收录 {validArtifactIds.Count} 个（请先下载或加入共享区）"
                        : $"Insufficient artifacts: requires >= {node.MinArtifacts}, found {validArtifactIds.Count}");
                }

                var now = NowMs();
                if (errors.Count > 0)
                {
                    node.L1Retries++;
                    if (node.L1Retries > MaxL1InlineRetries)
                    {
                        node.ReworkCount++;
                        node.ReworkFeedback = string.Join("; ", errors);
                        node.Status = node.ReworkCount > node.MaxReworks
                            ? WorkflowNodeStatus.Failed
                            : WorkflowNodeStatus.Rework;
                    }
                    state.UpdatedAtMs = now;
                    SaveStateNoLock(workspaceId, state);
                    var correction = BuildL1CorrectionPrompt(node, errors, chinese);
                    return new L1SubmitResult(false, node.Status, errors, correction, Array.Empty<string>());
                }

                // L1 通过：把结构化 JSON 输出自动归档为共享区产物
                var prettyJson = JsonSerializer.Serialize(doc!.RootElement, JsonOptions);
                var savedOutput = sharedSpace.AddNoteText(
                    workspaceId,
                    prettyJson,
                    submittingAccountId,
                    $"{node.NodeId}_output",
                    submittingAccountName);
                validArtifactIds.Insert(0, savedOutput.Id);

                node.AssignedAccountId = submittingAccountId;
                node.OutputJson = prettyJson;
                node.OutputSummary = ExtractOutputSummary(doc.RootElement, node.Title);
                node.ArtifactItemIds = validArtifactIds;
                node.L1Retries = 0;
                node.ReworkFeedback = "";
                node.LeaseExpireAtMs = 0;

                var unlocked = new List<string>();
                if (node.CriticRequired)
                {
                    node.Status = WorkflowNodeStatus.Verifying;
                }
                else
                {
                    node.Status = WorkflowNodeStatus.Committed;
                    unlocked.AddRange(UnlockReadyNodesNoLock(state));
                }

                state.UpdatedAtMs = now;
                SaveStateNoLock(workspaceId, state);
                return new L1SubmitResult(true, node.Status, Array.Empty<string>(), "", unlocked);
            }
        }
    }

    public WorkflowDispatchPackage BuildCriticDispatch(
        string workspaceId, string nodeId, long criticAccountId, bool chinese = true)
    {
        sharedSpace.EnsureAccountBound(workspaceId, criticAccountId);
        lock (gate)
        {
            var state = RequireStateNoLock(workspaceId);
            var node = RequireNodeNoLock(state, nodeId);
            if (!string.Equals(node.Status, WorkflowNodeStatus.Verifying, StringComparison.Ordinal))
                throw new InvalidOperationException($"节点 {nodeId} 当前状态为 {node.Status}，不在待盲审状态");

            node.CriticAccountId = criticAccountId;
            state.UpdatedAtMs = NowMs();
            SaveStateNoLock(workspaceId, state);

            SharedFeedPayload? attachment = null;
            if (node.ArtifactItemIds.Count > 0)
            {
                try
                {
                    attachment = sharedSpace.PrepareFeedPayload(workspaceId, criticAccountId, node.ArtifactItemIds, chinese);
                }
                catch
                {
                    attachment = null;
                }
            }

            var criteria = node.AcceptanceCriteria.Count > 0
                ? string.Join("\n", node.AcceptanceCriteria.Select((c, i) => $"{i + 1}. {c}"))
                : (chinese ? "1. 产出与节点指令一致、逻辑自洽且可直接交付" : "1. Output matches instructions, is coherent, and deliverable");

            string prompt;
            var attachLineZh = attachment != null ? $"（另已附上该节点全部产物附件 `{attachment.DisplayFileName}`，如为 ZIP 请先解压检查。）\n" : "";
            var attachLineEn = attachment != null ? $"(Attached artifacts: `{attachment.DisplayFileName}` — unzip if bundled.)\n" : "";
            if (chinese)
            {
                prompt = $$"""
                    [多账号联合工作流 · L3 异号盲审 Critic]
                    项目总目标：{{state.Goal}}
                    待审节点：{{node.NodeId}} · {{node.Title}}

                    验收标准（请逐条严格核对，严禁脑补未提供的信息）：
                    {{criteria}}

                    生产者提交的结构化结果（已剥离其推理过程）：
                    ```json
                    {{node.OutputJson}}
                    ```
                    {{attachLineZh}}请输出**唯一一个标准 JSON 裁决块**：
                    ```json
                    {
                      "verdict": "PASS | REWORK | REPLAN",
                      "issues": ["若不通过，列出具体缺口或错误"],
                      "suggestions": "给执行者的修改建议或给 Planner 的重规划建议"
                    }
                    ```
                    裁决口径：全部达标选 `PASS`；执行缺漏可返工选 `REWORK`；前提/路径行不通需修改工作流选 `REPLAN`。
                    """;
            }
            else
            {
                prompt = $$"""
                    [Multi-Account Workflow · L3 Blind Critic Review]
                    Goal: {{state.Goal}}
                    Node: {{node.NodeId}} · {{node.Title}}

                    Acceptance Criteria:
                    {{criteria}}

                    Producer Output (reasoning stripped):
                    ```json
                    {{node.OutputJson}}
                    ```
                    {{attachLineEn}}Output **one strict JSON verdict block**:
                    ```json
                    {
                      "verdict": "PASS | REWORK | REPLAN",
                      "issues": ["Specific defects if not PASS"],
                      "suggestions": "Actionable rework or replan guidance"
                    }
                    ```
                    """;
            }

            return new WorkflowDispatchPackage(workspaceId, node.NodeId, criticAccountId, true, prompt, attachment);
        }
    }

    public CriticSubmitResult SubmitCriticVerdict(
        string workspaceId, string nodeId, string rawJsonOrText, bool chinese = true)
    {
        lock (gate)
        {
            var state = RequireStateNoLock(workspaceId);
            var node = RequireNodeNoLock(state, nodeId);
            if (!string.Equals(node.Status, WorkflowNodeStatus.Verifying, StringComparison.Ordinal))
                throw new InvalidOperationException($"节点 {nodeId} 不在待盲审状态");

            var json = ExtractJsonObject(rawJsonOrText)
                ?? throw new InvalidDataException("未解析到盲审裁决 JSON（需包含 verdict 字段）");
            using var doc = JsonDocument.Parse(json);
            if (!TryGetPropertyCaseInsensitive(doc.RootElement, "verdict", out var vEl) || vEl.ValueKind != JsonValueKind.String)
                throw new InvalidDataException("裁决 JSON 缺少 verdict 字段（PASS / REWORK / REPLAN）");

            var verdict = (vEl.GetString() ?? "").Trim().ToUpperInvariant();
            if (verdict is not ("PASS" or "REWORK" or "REPLAN"))
                throw new InvalidDataException("无效的 verdict 值（仅支持 PASS / REWORK / REPLAN）: " + verdict);

            var issues = new List<string>();
            if (TryGetPropertyCaseInsensitive(doc.RootElement, "issues", out var issuesEl) && issuesEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var it in issuesEl.EnumerateArray())
                {
                    var s = it.ValueKind == JsonValueKind.String ? it.GetString() : it.ToString();
                    if (!string.IsNullOrWhiteSpace(s)) issues.Add(s.Trim());
                }
            }
            var suggestion = TryGetPropertyCaseInsensitive(doc.RootElement, "suggestions", out var sugEl) && sugEl.ValueKind == JsonValueKind.String
                ? (sugEl.GetString() ?? "").Trim()
                : "";

            var unlocked = new List<string>();
            var replanPrompt = "";
            var now = NowMs();

            if (verdict == "PASS")
            {
                node.Status = WorkflowNodeStatus.Committed;
                node.ReworkFeedback = "";
                unlocked.AddRange(UnlockReadyNodesNoLock(state));
            }
            else if (verdict == "REWORK")
            {
                node.ReworkCount++;
                var feedback = string.Join("; ", issues);
                if (!string.IsNullOrWhiteSpace(suggestion))
                    feedback = string.IsNullOrEmpty(feedback) ? suggestion : feedback + " | " + suggestion;
                node.ReworkFeedback = feedback;
                node.Status = node.ReworkCount > node.MaxReworks
                    ? WorkflowNodeStatus.Failed
                    : WorkflowNodeStatus.Rework;
            }
            else // REPLAN
            {
                var reason = string.Join("; ", issues);
                if (!string.IsNullOrWhiteSpace(suggestion))
                    reason = string.IsNullOrEmpty(reason) ? suggestion : reason + " | " + suggestion;
                node.ReworkFeedback = reason;
                node.Status = WorkflowNodeStatus.Rework;
                state.PendingReplanReason = $"{node.NodeId}: {reason}";
                state.UpdatedAtMs = now;
                SaveStateNoLock(workspaceId, state);
                replanPrompt = BuildReplanPrompt(workspaceId, state.PendingReplanReason, chinese);
                return new CriticSubmitResult(verdict, node.Status, issues, unlocked, replanPrompt);
            }

            state.UpdatedAtMs = now;
            SaveStateNoLock(workspaceId, state);
            return new CriticSubmitResult(verdict, node.Status, issues, unlocked, replanPrompt);
        }
    }

    /// <summary>
    /// 能力级熔断 + 毒丸防级联保护：
    /// 仅将该账号的受限能力置入冷却并零惩罚重排节点；若同一节点在同一能力上被 2 个不同账号连续触发，判定节点本身为毒丸，停止连坐其余账号。
    /// </summary>
    public CircuitBreakerResult TripCapabilityCircuitBreaker(
        string workspaceId, string nodeId, long accountId, string? capability = null, long cooldownMs = DefaultCooldownMs)
    {
        sharedSpace.EnsureAccountBound(workspaceId, accountId);
        lock (gate)
        {
            var state = RequireStateNoLock(workspaceId);
            var node = RequireNodeNoLock(state, nodeId);
            var cap = NormalizeCapability(!string.IsNullOrWhiteSpace(capability)
                ? capability
                : (node.RequiredCaps.FirstOrDefault() ?? "writing"));
            if (string.IsNullOrEmpty(cap)) cap = "writing";

            if (!node.TrippedAccountsByCap.TryGetValue(cap, out var trippedList))
            {
                trippedList = new List<long>();
                node.TrippedAccountsByCap[cap] = trippedList;
            }
            if (!trippedList.Contains(accountId)) trippedList.Add(accountId);

            var now = NowMs();
            node.LeaseExpireAtMs = 0;

            if (trippedList.Count >= 2)
            {
                node.Status = WorkflowNodeStatus.Rework;
                node.ReworkFeedback = $"毒丸保护：已有 {trippedList.Count} 个账号在能力 [{cap}] 上连续失败或拒答，停止级联熔断，请调整节点提示词或触发重规划";
                state.PendingReplanReason = $"{node.NodeId}: {node.ReworkFeedback}";
                state.UpdatedAtMs = now;
                SaveStateNoLock(workspaceId, state);
                return new CircuitBreakerResult(true, node.Status, node.ReworkFeedback, 0);
            }

            var profile = state.AccountProfiles.FirstOrDefault(p => p.AccountId == accountId);
            if (profile == null)
            {
                profile = new AccountCapabilityProfile { AccountId = accountId };
                state.AccountProfiles.Add(profile);
            }
            profile.CapabilityCooldowns[cap] = now + Math.Max(60_000L, cooldownMs);

            node.AssignedAccountId = 0;
            node.Status = WorkflowNodeStatus.Ready;
            state.UpdatedAtMs = now;
            SaveStateNoLock(workspaceId, state);

            var nextRec = RecommendAccountForNode(workspaceId, nodeId, forCritic: false);
            var msg = $"已将账号 #{accountId} 的 [{cap}] 能力熔断冷却，节点 {nodeId} 已退回就绪队列";
            return new CircuitBreakerResult(false, node.Status, msg, nextRec.AccountId);
        }
    }

    public int RecoverExpiredLeases(string workspaceId)
    {
        lock (gate)
        {
            var path = TryWorkflowPathNoLock(workspaceId);
            if (path == null || !File.Exists(path)) return 0;
            var state = LoadStateNoLock(workspaceId, path);
            var now = NowMs();
            var reclaimed = 0;
            foreach (var n in state.Nodes)
            {
                if (n.Status == WorkflowNodeStatus.Running && n.LeaseExpireAtMs > 0 && now > n.LeaseExpireAtMs)
                {
                    n.Status = WorkflowNodeStatus.Ready;
                    n.AssignedAccountId = 0;
                    n.LeaseExpireAtMs = 0;
                    reclaimed++;
                }
            }
            if (reclaimed > 0)
            {
                state.UpdatedAtMs = now;
                SaveStateNoLock(workspaceId, state);
            }
            return reclaimed;
        }
    }

    /// <summary>供 SharedSpaceStore 导入 .musespace.zip 时同步重映射 workspaceId、绑定账号与产物 ID。</summary>
    public static string? RewriteImportedWorkflowJson(
        string rawWorkflowJson,
        string newWorkspaceId,
        IReadOnlyList<long> newBoundAccountIds,
        IReadOnlyDictionary<string, string> itemIdMap)
    {
        if (string.IsNullOrWhiteSpace(rawWorkflowJson)) return null;
        try
        {
            var cleanJson = rawWorkflowJson.TrimStart('\uFEFF');
            var state = JsonSerializer.Deserialize<WorkflowState>(cleanJson, JsonOptions);
            if (state == null || state.SchemaVersion != CurrentSchemaVersion) return null;

            state.WorkspaceId = newWorkspaceId;
            state.PlannerAccountId = newBoundAccountIds.Count > 0 ? newBoundAccountIds[0] : 0;
            state.AccountProfiles = newBoundAccountIds.Select(id => new AccountCapabilityProfile
            {
                AccountId = id,
                Capabilities = new List<string> { "research", "browser", "writing", "code", "image_gen" },
            }).ToList();

            foreach (var node in state.Nodes ?? new List<WorkflowNode>())
            {
                node.AssignedAccountId = 0;
                node.CriticAccountId = 0;
                node.LeaseExpireAtMs = 0;
                node.TrippedAccountsByCap = new Dictionary<string, List<long>>(StringComparer.OrdinalIgnoreCase);
                if (node.Status == WorkflowNodeStatus.Running) node.Status = WorkflowNodeStatus.Ready;
                node.ArtifactItemIds = (node.ArtifactItemIds ?? new List<string>())
                    .Select(oldId => itemIdMap.TryGetValue(oldId, out var mapped) ? mapped : "")
                    .Where(x => !string.IsNullOrEmpty(x))
                    .ToList();
            }
            state.UpdatedAtMs = NowMs();
            return JsonSerializer.Serialize(state, JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    public static string NormalizeCapability(string? raw)
    {
        var t = (raw ?? "").Trim().ToLowerInvariant().Replace('-', '_').Replace(' ', '_');
        return t switch
        {
            "research" or "deep_research" or "analysis" => "research",
            "browser" or "web" or "search" or "browse" or "scrape" => "browser",
            "writing" or "write" or "text" or "doc" or "summary" or "plan" => "writing",
            "code" or "coding" or "dev" or "python" or "script" => "code",
            "image_gen" or "image" or "img" or "img_gen" or "visual" or "draw" => "image_gen",
            "video_gen" or "video" or "vid" or "vid_gen" => "video_gen",
            "" => "",
            _ => t,
        };
    }

    /// <summary>从原始文本或 Markdown ```json 代码块中提取最后一个合法 JSON 对象。</summary>
    public static string? ExtractJsonObject(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var trimmed = raw.Trim();
        if (trimmed.StartsWith('{') && trimmed.EndsWith('}'))
        {
            try { using var _ = JsonDocument.Parse(trimmed); return trimmed; } catch { }
        }

        // 优先查找所有 ```json ... ``` 或 ``` ... ``` 代码块，取最后一个合法 JSON 对象
        string? lastValid = null;
        var idx = 0;
        while (idx < raw.Length)
        {
            var startFence = raw.IndexOf("```", idx, StringComparison.Ordinal);
            if (startFence < 0) break;
            var lineEnd = raw.IndexOf('\n', startFence + 3);
            if (lineEnd < 0) break;
            var endFence = raw.IndexOf("```", lineEnd + 1, StringComparison.Ordinal);
            if (endFence < 0) break;
            var block = raw[(lineEnd + 1)..endFence].Trim();
            if (block.StartsWith('{') && block.EndsWith('}'))
            {
                try { using var _ = JsonDocument.Parse(block); lastValid = block; } catch { }
            }
            idx = endFence + 3;
        }
        if (lastValid != null) return lastValid;

        // 兜底：从后往前扫描最外层平衡大括号
        for (var end = raw.Length - 1; end >= 0; end--)
        {
            if (raw[end] != '}') continue;
            var depth = 0;
            var inStr = false;
            var escaped = false;
            for (var start = end; start >= 0; start--)
            {
                var ch = raw[start];
                if (inStr)
                {
                    if (ch == '"' && !IsEscapedBackwards(raw, start)) inStr = false;
                    continue;
                }
                if (ch == '"') { inStr = true; continue; }
                if (ch == '}') depth++;
                else if (ch == '{')
                {
                    depth--;
                    if (depth == 0)
                    {
                        var candidate = raw[start..(end + 1)];
                        try { using var _ = JsonDocument.Parse(candidate); return candidate; } catch { }
                        break;
                    }
                }
                _ = escaped;
            }
        }
        return null;
    }

    // ===== 内部实现 =====

    private static bool IsEscapedBackwards(string s, int quoteIdx)
    {
        var count = 0;
        for (var i = quoteIdx - 1; i >= 0 && s[i] == '\\'; i--) count++;
        return (count % 2) == 1;
    }

    private static List<WorkflowNode> ParseDagNodes(string rawTextOrJson, int graphVersion)
    {
        var json = ExtractJsonObject(rawTextOrJson)
            ?? throw new InvalidDataException("未检测到合法 DAG JSON（需包含 nodes 数组）");

        using var doc = JsonDocument.Parse(json);
        if (!TryGetPropertyCaseInsensitive(doc.RootElement, "nodes", out var nodesEl) || nodesEl.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("DAG JSON 缺少 `nodes` 数组");

        var list = new List<WorkflowNode>();
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var el in nodesEl.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.Object) continue;
            var nodeId = ReadStringProp(el, "node_id", "nodeId", "id");
            var title = ReadStringProp(el, "title", "name");
            if (string.IsNullOrWhiteSpace(nodeId))
                throw new InvalidDataException("存在缺少 `node_id` 的节点");
            nodeId = nodeId.Trim();
            if (!seenIds.Add(nodeId))
                throw new InvalidDataException($"存在重复节点 ID: {nodeId}");

            var deps = ReadStringArrayProp(el, "deps", "dependencies");
            var caps = ReadStringArrayProp(el, "required_caps", "requiredCaps", "caps")
                .Select(NormalizeCapability)
                .Where(c => !string.IsNullOrEmpty(c))
                .Distinct(StringComparer.Ordinal)
                .ToList();
            var reqFields = ReadStringArrayProp(el, "required_fields", "requiredFields");
            if (reqFields.Count == 0 && TryGetPropertyCaseInsensitive(el, "output_schema", out var schemaEl)
                && schemaEl.ValueKind == JsonValueKind.Object)
            {
                reqFields = ReadStringArrayProp(schemaEl, "required");
            }
            var criteria = ReadStringArrayProp(el, "acceptance_criteria", "acceptanceCriteria", "rubric");
            var instructions = ReadStringProp(el, "instructions", "description", "prompt");
            var minArtifacts = ReadIntProp(el, 0, "min_artifacts", "minArtifacts");
            var criticRequired = ReadBoolProp(el, false, "critic_required", "criticRequired");

            list.Add(new WorkflowNode
            {
                NodeId = nodeId,
                Title = string.IsNullOrWhiteSpace(title) ? nodeId : title.Trim(),
                Deps = deps,
                RequiredCaps = caps,
                Instructions = string.IsNullOrWhiteSpace(instructions) ? (title ?? nodeId) : instructions.Trim(),
                RequiredFields = reqFields,
                AcceptanceCriteria = criteria,
                MinArtifacts = Math.Max(0, minArtifacts),
                CriticRequired = criticRequired,
                Status = WorkflowNodeStatus.Pending,
                GraphVersion = graphVersion,
            });
        }

        if (list.Count == 0)
            throw new InvalidDataException("DAG 至少需要包含 1 个有效节点");
        if (list.Count > MaxNodesPerDag)
            throw new InvalidDataException($"节点数量超过上限 ({MaxNodesPerDag})");
        return list;
    }

    private static void ValidateDagAcyclicAndRefs(List<WorkflowNode> nodes, HashSet<string>? preservedCommittedIds)
    {
        var allIds = nodes.Select(n => n.NodeId).ToHashSet(StringComparer.Ordinal);
        if (preservedCommittedIds != null)
            foreach (var id in preservedCommittedIds) allIds.Add(id);

        var nodeMap = nodes.ToDictionary(n => n.NodeId, StringComparer.Ordinal);
        foreach (var n in nodes)
        {
            foreach (var dep in n.Deps)
            {
                if (string.Equals(dep, n.NodeId, StringComparison.Ordinal))
                    throw new InvalidDataException($"节点 {n.NodeId} 存在自依赖");
                if (!allIds.Contains(dep))
                    throw new InvalidDataException($"节点 {n.NodeId} 引用了不存在的上游依赖 `{dep}`");
            }
        }

        // 3-color DFS 判环
        var color = new Dictionary<string, int>(StringComparer.Ordinal); // 0=unvisited, 1=visiting, 2=done
        bool HasCycle(string id)
        {
            if (!nodeMap.TryGetValue(id, out var cur)) return false; // 已固化上游节点无环
            var st = color.GetValueOrDefault(id, 0);
            if (st == 1) return true;
            if (st == 2) return false;
            color[id] = 1;
            foreach (var dep in cur.Deps)
            {
                if (HasCycle(dep)) return true;
            }
            color[id] = 2;
            return false;
        }

        foreach (var n in nodes)
        {
            if (HasCycle(n.NodeId))
                throw new InvalidDataException($"DAG 存在循环依赖（涉及节点 `{n.NodeId}`）");
        }
    }

    private static List<string> UnlockReadyNodesNoLock(WorkflowState state)
    {
        var committed = state.Nodes
            .Where(n => string.Equals(n.Status, WorkflowNodeStatus.Committed, StringComparison.Ordinal))
            .Select(n => n.NodeId)
            .ToHashSet(StringComparer.Ordinal);

        var unlocked = new List<string>();
        foreach (var n in state.Nodes)
        {
            if (!string.Equals(n.Status, WorkflowNodeStatus.Pending, StringComparison.Ordinal)) continue;
            if (n.Deps.All(d => committed.Contains(d)))
            {
                n.Status = WorkflowNodeStatus.Ready;
                unlocked.Add(n.NodeId);
            }
        }
        return unlocked;
    }

    private static bool AccountSupportsCaps(AccountCapabilityProfile? prof, List<string> requiredCaps, long nowMs)
    {
        if (requiredCaps.Count == 0) return true;
        if (prof == null) return false;
        foreach (var cap in requiredCaps)
        {
            if (!prof.Capabilities.Any(c => string.Equals(c, cap, StringComparison.OrdinalIgnoreCase)))
                return false;
            if (prof.CapabilityCooldowns.TryGetValue(cap, out var until) && until > nowMs)
                return false;
        }
        return true;
    }

    private static int CountActiveLoadNoLock(WorkflowState state, long accountId)
        => state.Nodes.Count(n =>
            (n.Status == WorkflowNodeStatus.Running && n.AssignedAccountId == accountId)
            || (n.Status == WorkflowNodeStatus.Verifying && n.CriticAccountId == accountId));

    private static int CountActiveCooldownsNoLock(WorkflowState state, long accountId, long nowMs)
    {
        var prof = state.AccountProfiles.FirstOrDefault(p => p.AccountId == accountId);
        if (prof == null) return 0;
        return prof.CapabilityCooldowns.Values.Count(until => until > nowMs);
    }

    private static string BuildExecutionEnvelopePrompt(
        WorkflowState state,
        WorkflowNode node,
        string upstreamBrief,
        SharedFeedPayload? attachment,
        bool chinese)
    {
        var reqFieldsJson = node.RequiredFields.Count > 0
            ? string.Join(",\n  ", node.RequiredFields.Select(f => $"\"{f}\": \"...\""))
            : "\"summary\": \"...\"";

        if (chinese)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"[BB_TASK] node_id={node.NodeId}; attempt={node.Attempt}; graph_v={state.GraphVersion}");
            sb.AppendLine($"项目总目标：{state.Goal}");
            sb.AppendLine($"当前节点：{node.NodeId} · {node.Title}");
            sb.AppendLine($"任务指令：{node.Instructions}");
            if (!string.IsNullOrWhiteSpace(upstreamBrief))
            {
                sb.AppendLine();
                sb.AppendLine("上游已固化成果摘要：");
                sb.Append(upstreamBrief);
            }
            if (attachment != null)
            {
                sb.AppendLine($"已附上游产物附件 `{attachment.DisplayFileName}`" + (attachment.IsBundleZip ? "（请先解压并阅读 manifest.json / README_HANDOFF.txt）。" : "。"));
            }
            if (!string.IsNullOrWhiteSpace(node.ReworkFeedback))
            {
                sb.AppendLine();
                sb.AppendLine($"⚠ 上一轮验收打回意见（本次必须逐项修复）：{node.ReworkFeedback}");
            }
            if (node.MinArtifacts > 0)
            {
                sb.AppendLine($"产物要求：本节点至少产出并可供下载 {node.MinArtifacts} 个文件（图片/文档/代码等）。");
            }
            if (node.AcceptanceCriteria.Count > 0)
            {
                sb.AppendLine("验收标准：");
                foreach (var c in node.AcceptanceCriteria) sb.AppendLine("- " + c);
            }
            sb.AppendLine();
            sb.AppendLine("完成后请在回复末尾输出**唯一一个标准 JSON 交付块**：");
            sb.AppendLine("```json");
            sb.AppendLine("{");
            sb.AppendLine($"  \"node_id\": \"{node.NodeId}\",");
            sb.AppendLine($"  {reqFieldsJson}");
            sb.AppendLine("}");
            sb.AppendLine("```");
            return sb.ToString();
        }

        var en = new StringBuilder();
        en.AppendLine($"[BB_TASK] node_id={node.NodeId}; attempt={node.Attempt}; graph_v={state.GraphVersion}");
        en.AppendLine($"Goal: {state.Goal}");
        en.AppendLine($"Node: {node.NodeId} · {node.Title}");
        en.AppendLine($"Instructions: {node.Instructions}");
        if (!string.IsNullOrWhiteSpace(upstreamBrief))
        {
            en.AppendLine();
            en.AppendLine("Committed Upstream Context:");
            en.Append(upstreamBrief);
        }
        if (attachment != null)
        {
            en.AppendLine($"Attached upstream file `{attachment.DisplayFileName}`" + (attachment.IsBundleZip ? " (unzip and read manifest.json first)." : "."));
        }
        if (!string.IsNullOrWhiteSpace(node.ReworkFeedback))
        {
            en.AppendLine($"Rework Feedback (must fix): {node.ReworkFeedback}");
        }
        if (node.MinArtifacts > 0)
        {
            en.AppendLine($"Deliverables: produce at least {node.MinArtifacts} downloadable file(s).");
        }
        en.AppendLine();
        en.AppendLine("End your reply with **one strict JSON result block**:");
        en.AppendLine("```json");
        en.AppendLine("{");
        en.AppendLine($"  \"node_id\": \"{node.NodeId}\",");
        en.AppendLine($"  {reqFieldsJson}");
        en.AppendLine("}");
        en.AppendLine("```");
        return en.ToString();
    }

    private static string BuildL1CorrectionPrompt(WorkflowNode node, List<string> errors, bool chinese)
    {
        var errText = string.Join("\n", errors.Select((e, i) => $"{i + 1}. {e}"));
        if (chinese)
            return $"[L1 契约校验未通过 · {node.NodeId}]\n存在以下缺口：\n{errText}\n请在当前对话内补全，并重新输出完整合法的 JSON 交付块。";
        return $"[L1 Contract Check Failed · {node.NodeId}]\nIssues:\n{errText}\nPlease fix them in this chat and output a valid JSON result block.";
    }

    private static string ExtractOutputSummary(JsonElement root, string fallback)
    {
        if (TryGetPropertyCaseInsensitive(root, "summary", out var s) && s.ValueKind == JsonValueKind.String)
        {
            var val = s.GetString();
            if (!string.IsNullOrWhiteSpace(val)) return SharedSpaceStore.SummarizeText(val, 100);
        }
        return SharedSpaceStore.SummarizeText(root.ToString(), 100) is { Length: > 0 } raw ? raw : fallback;
    }

    private static bool TryGetPropertyCaseInsensitive(JsonElement obj, string name, out JsonElement value)
    {
        if (obj.ValueKind == JsonValueKind.Object)
        {
            if (obj.TryGetProperty(name, out value)) return true;
            foreach (var p in obj.EnumerateObject())
            {
                if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = p.Value;
                    return true;
                }
            }
        }
        value = default;
        return false;
    }

    private static bool IsEmptyJsonValue(JsonElement el) => el.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined => true,
        JsonValueKind.String => string.IsNullOrWhiteSpace(el.GetString()),
        JsonValueKind.Array => el.GetArrayLength() == 0,
        _ => false,
    };

    private static string? ReadStringProp(JsonElement obj, params string[] names)
    {
        foreach (var n in names)
        {
            if (TryGetPropertyCaseInsensitive(obj, n, out var v) && v.ValueKind == JsonValueKind.String)
                return v.GetString();
        }
        return null;
    }

    private static int ReadIntProp(JsonElement obj, int fallback, params string[] names)
    {
        foreach (var n in names)
        {
            if (TryGetPropertyCaseInsensitive(obj, n, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var iv))
                return iv;
        }
        return fallback;
    }

    private static bool ReadBoolProp(JsonElement obj, bool fallback, params string[] names)
    {
        foreach (var n in names)
        {
            if (TryGetPropertyCaseInsensitive(obj, n, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False)
                return v.GetBoolean();
        }
        return fallback;
    }

    private static List<string> ReadStringArrayProp(JsonElement obj, params string[] names)
    {
        var outList = new List<string>();
        foreach (var n in names)
        {
            if (TryGetPropertyCaseInsensitive(obj, n, out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var it in arr.EnumerateArray())
                {
                    var s = it.ValueKind == JsonValueKind.String ? it.GetString() : it.ToString();
                    if (!string.IsNullOrWhiteSpace(s)) outList.Add(s.Trim());
                }
                return outList;
            }
        }
        return outList;
    }

    private string? TryWorkflowPathNoLock(string workspaceId)
    {
        try { return Path.Combine(sharedSpace.GetWorkspaceDirectory(workspaceId), "workflow.json"); }
        catch { return null; }
    }

    private WorkflowState RequireStateNoLock(string workspaceId)
    {
        var path = TryWorkflowPathNoLock(workspaceId) ?? throw new InvalidOperationException("共享项目不存在");
        if (!File.Exists(path)) throw new InvalidOperationException("该项目尚未初始化工作流");
        return LoadStateNoLock(workspaceId, path);
    }

    private static WorkflowNode RequireNodeNoLock(WorkflowState state, string nodeId)
    {
        return state.Nodes.FirstOrDefault(n => string.Equals(n.NodeId, nodeId, StringComparison.Ordinal))
            ?? throw new InvalidOperationException("工作流节点不存在: " + nodeId);
    }

    private static WorkflowState LoadStateNoLock(string workspaceId, string path)
    {
        var raw = File.ReadAllText(path, Encoding.UTF8).TrimStart('\uFEFF');
        var state = JsonSerializer.Deserialize<WorkflowState>(raw, JsonOptions)
            ?? throw new InvalidDataException("workflow.json 解析失败");
        state.WorkspaceId = workspaceId;
        state.Nodes ??= new List<WorkflowNode>();
        state.AccountProfiles ??= new List<AccountCapabilityProfile>();
        foreach (var n in state.Nodes)
        {
            n.Deps ??= new List<string>();
            n.RequiredCaps ??= new List<string>();
            n.RequiredFields ??= new List<string>();
            n.AcceptanceCriteria ??= new List<string>();
            n.ArtifactItemIds ??= new List<string>();
            n.TrippedAccountsByCap ??= new Dictionary<string, List<long>>(StringComparer.OrdinalIgnoreCase);
        }
        return state;
    }

    private void SaveStateNoLock(string workspaceId, WorkflowState state)
    {
        var dir = sharedSpace.GetWorkspaceDirectory(workspaceId);
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "workflow.json");
        var tmp = path + ".tmp." + Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant();
        File.WriteAllText(tmp, JsonSerializer.Serialize(state, JsonOptions), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        File.Move(tmp, path, overwrite: true);
    }

    private static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
}
