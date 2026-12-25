using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Synapse.Core;

public sealed class SynapseStore : IDisposable
{
    private readonly string _dbPath;
    private readonly object _gate = new();
    private readonly SqliteConnection _conn;

    public string DatabasePath => _dbPath;

    public SynapseStore(string dbPath)
    {
        if (string.IsNullOrWhiteSpace(dbPath))
            throw new ArgumentException("数据库路径不能为空", nameof(dbPath));

        _dbPath = Path.GetFullPath(dbPath);
        var dir = Path.GetDirectoryName(_dbPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var cs = new SqliteConnectionStringBuilder
        {
            DataSource = _dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            DefaultTimeout = 10
        }.ToString();

        _conn = new SqliteConnection(cs);
        _conn.Open();
        InitializeSchema();
    }

    private void InitializeSchema()
    {
        lock (_gate)
        {
            ExecuteNonQuery("PRAGMA journal_mode = WAL;");
            ExecuteNonQuery("PRAGMA synchronous = NORMAL;");
            ExecuteNonQuery("PRAGMA foreign_keys = ON;");
            ExecuteNonQuery("PRAGMA busy_timeout = 5000;");

            ExecuteNonQuery("""
                CREATE TABLE IF NOT EXISTS schema_version (
                    version INTEGER PRIMARY KEY,
                    applied_at_utc TEXT NOT NULL
                );
                """);

            var current = Convert.ToInt32(ExecuteScalar("SELECT COALESCE(MAX(version), 0) FROM schema_version;") ?? 0);
            if (current < 1)
            {
                ApplyMigrationV1();
            }
        }
    }

    private void ApplyMigrationV1()
    {
        using var tx = _conn.BeginTransaction();
        ExecTx(tx, """
            CREATE TABLE IF NOT EXISTS settings (
                key TEXT PRIMARY KEY,
                value_json TEXT NOT NULL,
                updated_at_utc TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS provider_accounts (
                account_id TEXT PRIMARY KEY,
                alias TEXT NOT NULL,
                provider TEXT NOT NULL,
                plan_type TEXT,
                auth_status TEXT NOT NULL,
                updated_at_utc TEXT NOT NULL,
                is_demo INTEGER NOT NULL DEFAULT 0
            );

            CREATE TABLE IF NOT EXISTS quotas (
                id TEXT PRIMARY KEY,
                account_id TEXT NOT NULL,
                provider TEXT NOT NULL,
                model TEXT,
                limit_id TEXT NOT NULL,
                kind TEXT NOT NULL,
                unit TEXT NOT NULL,
                limit_val REAL,
                used_val REAL,
                remaining_val REAL,
                is_remaining_derived INTEGER NOT NULL DEFAULT 0,
                reset_at_utc TEXT,
                as_of_utc TEXT NOT NULL,
                source TEXT NOT NULL,
                confidence TEXT NOT NULL,
                note TEXT,
                is_demo INTEGER NOT NULL DEFAULT 0
            );

            CREATE TABLE IF NOT EXISTS agents (
                agent_id TEXT PRIMARY KEY,
                display_name TEXT NOT NULL,
                harness_id TEXT NOT NULL,
                adapter_id TEXT NOT NULL,
                role TEXT NOT NULL,
                model_name TEXT,
                account_id TEXT,
                executable_override TEXT,
                connection_state TEXT NOT NULL,
                work_state TEXT NOT NULL,
                current_project_id TEXT,
                current_task_id TEXT,
                current_session_id TEXT,
                current_workspace_path TEXT,
                last_event_at_utc TEXT,
                status_detail TEXT,
                capabilities INTEGER NOT NULL,
                enabled INTEGER NOT NULL DEFAULT 1,
                is_managed_session INTEGER NOT NULL DEFAULT 0,
                is_demo INTEGER NOT NULL DEFAULT 0
            );

            CREATE TABLE IF NOT EXISTS projects (
                project_id TEXT PRIMARY KEY,
                name TEXT NOT NULL,
                root_path TEXT NOT NULL UNIQUE,
                is_git_repo INTEGER NOT NULL,
                head_sha TEXT,
                branch TEXT,
                is_dirty INTEGER NOT NULL,
                git_status_summary TEXT,
                docs_path TEXT,
                phase_goal TEXT,
                danger_rules TEXT NOT NULL,
                max_concurrency INTEGER NOT NULL DEFAULT 2,
                lead_agent_id TEXT,
                reviewer_agent_id TEXT,
                auto_dispatch_enabled INTEGER NOT NULL DEFAULT 0,
                auto_dispatch_daily_cap INTEGER NOT NULL DEFAULT 2,
                created_at_utc TEXT NOT NULL,
                updated_at_utc TEXT NOT NULL,
                is_demo INTEGER NOT NULL DEFAULT 0
            );

            CREATE TABLE IF NOT EXISTS tasks (
                task_id TEXT PRIMARY KEY,
                project_id TEXT NOT NULL REFERENCES projects(project_id) ON DELETE CASCADE,
                title TEXT NOT NULL,
                goal TEXT NOT NULL,
                rationale TEXT NOT NULL,
                scope_files_json TEXT NOT NULL,
                forbidden_actions TEXT NOT NULL,
                dependencies_json TEXT NOT NULL,
                priority INTEGER NOT NULL DEFAULT 50,
                role TEXT NOT NULL,
                allowed_adapter TEXT,
                assigned_agent_id TEXT,
                reviewer_agent_id TEXT,
                base_commit_or_snapshot TEXT,
                workspace_strategy TEXT NOT NULL,
                workspace_path TEXT,
                expected_artifacts_json TEXT NOT NULL,
                acceptance_criteria TEXT NOT NULL,
                budget_cap REAL,
                budget_unit TEXT NOT NULL DEFAULT 'calls',
                max_runtime_seconds INTEGER NOT NULL DEFAULT 600,
                max_turns INTEGER NOT NULL DEFAULT 3,
                state TEXT NOT NULL,
                state_reason TEXT,
                version INTEGER NOT NULL DEFAULT 1,
                claimed_by_agent_id TEXT,
                lease_expires_at_utc TEXT,
                auto_rework_count INTEGER NOT NULL DEFAULT 0,
                dispatch_rationale TEXT,
                created_at_utc TEXT NOT NULL,
                updated_at_utc TEXT NOT NULL,
                is_demo INTEGER NOT NULL DEFAULT 0
            );
            CREATE INDEX IF NOT EXISTS idx_tasks_project_state ON tasks(project_id, state);

            CREATE TABLE IF NOT EXISTS runs (
                run_id TEXT PRIMARY KEY,
                task_id TEXT NOT NULL REFERENCES tasks(task_id) ON DELETE CASCADE,
                project_id TEXT NOT NULL,
                agent_id TEXT NOT NULL,
                adapter_id TEXT NOT NULL,
                session_id TEXT,
                idempotency_key TEXT NOT NULL UNIQUE,
                attempt INTEGER NOT NULL,
                actual_model TEXT,
                status TEXT NOT NULL,
                summary TEXT,
                exit_code INTEGER,
                process_id INTEGER,
                workspace_path TEXT,
                started_at_utc TEXT NOT NULL,
                ended_at_utc TEXT,
                last_heartbeat_utc TEXT,
                is_demo INTEGER NOT NULL DEFAULT 0
            );

            CREATE TABLE IF NOT EXISTS messages (
                seq INTEGER PRIMARY KEY AUTOINCREMENT,
                message_id TEXT NOT NULL UNIQUE,
                project_id TEXT NOT NULL,
                channel TEXT NOT NULL,
                sender_id TEXT NOT NULL,
                recipient_id TEXT,
                task_id TEXT,
                reply_to_message_id TEXT,
                body TEXT NOT NULL,
                mentions_json TEXT NOT NULL,
                artifact_refs_json TEXT NOT NULL,
                source TEXT NOT NULL,
                cause_event_id TEXT NOT NULL,
                hop_count INTEGER NOT NULL DEFAULT 0,
                content_hash TEXT NOT NULL,
                created_at_utc TEXT NOT NULL,
                is_demo INTEGER NOT NULL DEFAULT 0
            );
            CREATE INDEX IF NOT EXISTS idx_messages_project_channel ON messages(project_id, channel, seq);

            CREATE TABLE IF NOT EXISTS message_dedup (
                dedup_key TEXT PRIMARY KEY,
                created_at_utc TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS message_cursors (
                agent_id TEXT NOT NULL,
                project_id TEXT NOT NULL,
                last_seq INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY (agent_id, project_id)
            );

            CREATE TABLE IF NOT EXISTS events (
                sequence INTEGER PRIMARY KEY AUTOINCREMENT,
                event_id TEXT NOT NULL UNIQUE,
                source_adapter TEXT NOT NULL,
                protocol TEXT NOT NULL,
                protocol_version TEXT,
                project_id TEXT,
                agent_id TEXT,
                session_id TEXT,
                run_id TEXT,
                task_id TEXT,
                ts_utc TEXT NOT NULL,
                kind TEXT NOT NULL,
                payload_json TEXT NOT NULL,
                summary TEXT NOT NULL,
                source_evidence TEXT,
                is_demo INTEGER NOT NULL DEFAULT 0
            );
            CREATE INDEX IF NOT EXISTS idx_events_project_seq ON events(project_id, sequence);

            CREATE TABLE IF NOT EXISTS decisions (
                decision_id TEXT PRIMARY KEY,
                project_id TEXT NOT NULL,
                task_id TEXT,
                agent_id TEXT,
                category TEXT NOT NULL,
                title TEXT NOT NULL,
                detail TEXT NOT NULL,
                options_json TEXT NOT NULL,
                recommended_option TEXT,
                action_target TEXT,
                action_name TEXT,
                status TEXT NOT NULL,
                decided_by TEXT,
                resolution_note TEXT,
                created_at_utc TEXT NOT NULL,
                expires_at_utc TEXT,
                decided_at_utc TEXT,
                is_demo INTEGER NOT NULL DEFAULT 0
            );

            CREATE TABLE IF NOT EXISTS artifacts (
                artifact_id TEXT PRIMARY KEY,
                project_id TEXT NOT NULL,
                task_id TEXT NOT NULL,
                run_id TEXT,
                relative_path TEXT NOT NULL,
                sha256 TEXT NOT NULL,
                kind TEXT NOT NULL,
                size_bytes INTEGER NOT NULL,
                created_by TEXT NOT NULL,
                created_at_utc TEXT NOT NULL,
                is_demo INTEGER NOT NULL DEFAULT 0
            );

            CREATE TABLE IF NOT EXISTS proposals (
                proposal_id TEXT PRIMARY KEY,
                project_id TEXT NOT NULL,
                proposed_by_agent_id TEXT NOT NULL,
                proposal_type TEXT NOT NULL,
                target_task_id TEXT,
                suggested_agent_id TEXT,
                title TEXT NOT NULL,
                payload_json TEXT NOT NULL,
                status TEXT NOT NULL,
                created_at_utc TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS knowledge (
                entry_id TEXT PRIMARY KEY,
                project_id TEXT NOT NULL,
                category TEXT NOT NULL,
                title TEXT NOT NULL,
                content TEXT NOT NULL,
                source_ref TEXT NOT NULL,
                recorded_by TEXT NOT NULL,
                created_at_utc TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS tokens (
                token_id TEXT PRIMARY KEY,
                token_hash TEXT NOT NULL UNIQUE,
                agent_id TEXT NOT NULL,
                project_id TEXT NOT NULL,
                scopes TEXT NOT NULL,
                created_at_utc TEXT NOT NULL,
                expires_at_utc TEXT,
                revoked INTEGER NOT NULL DEFAULT 0
            );

            CREATE TABLE IF NOT EXISTS usage_dedup (
                usage_key TEXT PRIMARY KEY,
                recorded_at_utc TEXT NOT NULL
            );
            """);

        using var cmd = _conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO schema_version(version, applied_at_utc) VALUES (1, $ts);";
        cmd.Parameters.AddWithValue("$ts", FormatTs(DateTimeOffset.UtcNow));
        cmd.ExecuteNonQuery();
        tx.Commit();
    }

    // --- Settings ---
    public SynapseSettings LoadSettings(string defaultDataRoot, string defaultWorkspacesRoot)
    {
        lock (_gate)
        {
            var raw = ExecuteScalar("SELECT value_json FROM settings WHERE key = 'app_settings';") as string;
            if (!string.IsNullOrWhiteSpace(raw))
            {
                var parsed = JsonSerializer.Deserialize<SynapseSettings>(raw);
                if (parsed is not null) return parsed;
            }
            return new SynapseSettings(
                EmergencyStopActive: false,
                DispatchPaused: false,
                DemoModeEnabled: false,
                ManagedDataRoot: defaultDataRoot,
                ManagedWorkspacesRoot: defaultWorkspacesRoot,
                MaxCrossAgentHops: 3,
                MaxAutoReworkCount: 2,
                MentionCoalesceSeconds: 15,
                AdapterPathOverrides: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
        }
    }

    public void SaveSettings(SynapseSettings settings)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO settings(key, value_json, updated_at_utc)
                VALUES ('app_settings', $json, $ts)
                ON CONFLICT(key) DO UPDATE SET value_json = excluded.value_json, updated_at_utc = excluded.updated_at_utc;
                """;
            cmd.Parameters.AddWithValue("$json", JsonSerializer.Serialize(settings));
            cmd.Parameters.AddWithValue("$ts", FormatTs(DateTimeOffset.UtcNow));
            cmd.ExecuteNonQuery();
        }
    }

    // --- Provider Accounts & Quotas ---
    public void UpsertAccount(ProviderAccount account)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO provider_accounts(account_id, alias, provider, plan_type, auth_status, updated_at_utc, is_demo)
                VALUES ($id, $alias, $provider, $plan, $auth, $ts, $demo)
                ON CONFLICT(account_id) DO UPDATE SET
                  alias=excluded.alias, provider=excluded.provider, plan_type=excluded.plan_type,
                  auth_status=excluded.auth_status, updated_at_utc=excluded.updated_at_utc, is_demo=excluded.is_demo;
                """;
            cmd.Parameters.AddWithValue("$id", account.AccountId);
            cmd.Parameters.AddWithValue("$alias", account.Alias);
            cmd.Parameters.AddWithValue("$provider", account.Provider);
            cmd.Parameters.AddWithValue("$plan", (object?)account.PlanType ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$auth", account.AuthStatus);
            cmd.Parameters.AddWithValue("$ts", FormatTs(account.UpdatedAtUtc));
            cmd.Parameters.AddWithValue("$demo", account.IsDemo ? 1 : 0);
            cmd.ExecuteNonQuery();
        }
    }

    public void UpsertQuota(QuotaSnapshot q)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO quotas(id, account_id, provider, model, limit_id, kind, unit, limit_val, used_val, remaining_val,
                                   is_remaining_derived, reset_at_utc, as_of_utc, source, confidence, note, is_demo)
                VALUES ($id, $acc, $prov, $model, $lid, $kind, $unit, $lim, $used, $rem, $der, $reset, $asof, $src, $conf, $note, $demo)
                ON CONFLICT(id) DO UPDATE SET
                  limit_val=excluded.limit_val, used_val=excluded.used_val, remaining_val=excluded.remaining_val,
                  is_remaining_derived=excluded.is_remaining_derived, reset_at_utc=excluded.reset_at_utc,
                  as_of_utc=excluded.as_of_utc, source=excluded.source, confidence=excluded.confidence,
                  note=excluded.note, is_demo=excluded.is_demo;
                """;
            cmd.Parameters.AddWithValue("$id", q.Id);
            cmd.Parameters.AddWithValue("$acc", q.AccountId);
            cmd.Parameters.AddWithValue("$prov", q.Provider);
            cmd.Parameters.AddWithValue("$model", (object?)q.Model ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$lid", q.LimitId);
            cmd.Parameters.AddWithValue("$kind", q.Kind.ToString());
            cmd.Parameters.AddWithValue("$unit", q.Unit);
            cmd.Parameters.AddWithValue("$lim", (object?)q.Limit ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$used", (object?)q.Used ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$rem", (object?)q.Remaining ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$der", q.IsRemainingDerived ? 1 : 0);
            cmd.Parameters.AddWithValue("$reset", q.ResetAtUtc.HasValue ? FormatTs(q.ResetAtUtc.Value) : DBNull.Value);
            cmd.Parameters.AddWithValue("$asof", FormatTs(q.AsOfUtc));
            cmd.Parameters.AddWithValue("$src", q.Source.ToString());
            cmd.Parameters.AddWithValue("$conf", q.Confidence);
            cmd.Parameters.AddWithValue("$note", (object?)q.Note ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$demo", q.IsDemo ? 1 : 0);
            cmd.ExecuteNonQuery();
        }
    }

    public bool TryRecordUsageDedupKey(string usageKey)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "INSERT OR IGNORE INTO usage_dedup(usage_key, recorded_at_utc) VALUES ($k, $ts);";
            cmd.Parameters.AddWithValue("$k", usageKey);
            cmd.Parameters.AddWithValue("$ts", FormatTs(DateTimeOffset.UtcNow));
            return cmd.ExecuteNonQuery() > 0;
        }
    }

    public List<QuotaSnapshot> ListQuotas(string? accountId = null, bool includeDemo = false)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            var where = new List<string>();
            if (!string.IsNullOrEmpty(accountId))
            {
                where.Add("account_id = $acc");
                cmd.Parameters.AddWithValue("$acc", accountId);
            }
            if (!includeDemo) where.Add("is_demo = 0");
            cmd.CommandText = "SELECT id,account_id,provider,model,limit_id,kind,unit,limit_val,used_val,remaining_val,is_remaining_derived,reset_at_utc,as_of_utc,source,confidence,note,is_demo FROM quotas"
                + (where.Count > 0 ? " WHERE " + string.Join(" AND ", where) : "")
                + " ORDER BY provider, limit_id;";

            var list = new List<QuotaSnapshot>();
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                list.Add(new QuotaSnapshot(
                    r.GetString(0), r.GetString(1), r.GetString(2),
                    r.IsDBNull(3) ? null : r.GetString(3),
                    r.GetString(4),
                    Enum.Parse<QuotaKind>(r.GetString(5)),
                    r.GetString(6),
                    r.IsDBNull(7) ? null : r.GetDouble(7),
                    r.IsDBNull(8) ? null : r.GetDouble(8),
                    r.IsDBNull(9) ? null : r.GetDouble(9),
                    r.GetInt32(10) != 0,
                    r.IsDBNull(11) ? null : ParseTs(r.GetString(11)),
                    ParseTs(r.GetString(12)),
                    Enum.Parse<QuotaSource>(r.GetString(13)),
                    r.GetString(14),
                    r.IsDBNull(15) ? null : r.GetString(15),
                    r.GetInt32(16) != 0));
            }
            return list;
        }
    }

    // --- Agents ---
    public void UpsertAgent(AgentInstance a)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO agents(agent_id,display_name,harness_id,adapter_id,role,model_name,account_id,executable_override,
                    connection_state,work_state,current_project_id,current_task_id,current_session_id,current_workspace_path,
                    last_event_at_utc,status_detail,capabilities,enabled,is_managed_session,is_demo)
                VALUES ($id,$name,$harness,$adapter,$role,$model,$acc,$exec,$conn,$work,$proj,$task,$sess,$ws,$last,$detail,$caps,$en,$managed,$demo)
                ON CONFLICT(agent_id) DO UPDATE SET
                    display_name=excluded.display_name, harness_id=excluded.harness_id, adapter_id=excluded.adapter_id,
                    role=excluded.role, model_name=excluded.model_name, account_id=excluded.account_id,
                    executable_override=excluded.executable_override, connection_state=excluded.connection_state,
                    work_state=excluded.work_state, current_project_id=excluded.current_project_id,
                    current_task_id=excluded.current_task_id, current_session_id=excluded.current_session_id,
                    current_workspace_path=excluded.current_workspace_path, last_event_at_utc=excluded.last_event_at_utc,
                    status_detail=excluded.status_detail, capabilities=excluded.capabilities,
                    enabled=excluded.enabled, is_managed_session=excluded.is_managed_session, is_demo=excluded.is_demo;
                """;
            cmd.Parameters.AddWithValue("$id", a.AgentId);
            cmd.Parameters.AddWithValue("$name", a.DisplayName);
            cmd.Parameters.AddWithValue("$harness", a.HarnessId);
            cmd.Parameters.AddWithValue("$adapter", a.AdapterId);
            cmd.Parameters.AddWithValue("$role", a.Role);
            cmd.Parameters.AddWithValue("$model", (object?)a.ModelName ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$acc", (object?)a.AccountId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$exec", (object?)a.ExecutableOverride ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$conn", a.ConnectionState.ToString());
            cmd.Parameters.AddWithValue("$work", a.WorkState.ToString());
            cmd.Parameters.AddWithValue("$proj", (object?)a.CurrentProjectId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$task", (object?)a.CurrentTaskId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$sess", (object?)a.CurrentSessionId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$ws", (object?)a.CurrentWorkspacePath ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$last", a.LastEventAtUtc.HasValue ? FormatTs(a.LastEventAtUtc.Value) : DBNull.Value);
            cmd.Parameters.AddWithValue("$detail", (object?)a.StatusDetail ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$caps", (int)a.Capabilities);
            cmd.Parameters.AddWithValue("$en", a.Enabled ? 1 : 0);
            cmd.Parameters.AddWithValue("$managed", a.IsManagedSession ? 1 : 0);
            cmd.Parameters.AddWithValue("$demo", a.IsDemo ? 1 : 0);
            cmd.ExecuteNonQuery();
        }
    }

    public List<AgentInstance> ListAgents(bool includeDemo = true)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "SELECT agent_id,display_name,harness_id,adapter_id,role,model_name,account_id,executable_override,connection_state,work_state,current_project_id,current_task_id,current_session_id,current_workspace_path,last_event_at_utc,status_detail,capabilities,enabled,is_managed_session,is_demo FROM agents"
                + (includeDemo ? "" : " WHERE is_demo = 0")
                + " ORDER BY is_demo, display_name;";
            var list = new List<AgentInstance>();
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                list.Add(new AgentInstance(
                    r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4),
                    r.IsDBNull(5) ? null : r.GetString(5),
                    r.IsDBNull(6) ? null : r.GetString(6),
                    r.IsDBNull(7) ? null : r.GetString(7),
                    Enum.Parse<ConnectionState>(r.GetString(8)),
                    Enum.Parse<WorkState>(r.GetString(9)),
                    r.IsDBNull(10) ? null : r.GetString(10),
                    r.IsDBNull(11) ? null : r.GetString(11),
                    r.IsDBNull(12) ? null : r.GetString(12),
                    r.IsDBNull(13) ? null : r.GetString(13),
                    r.IsDBNull(14) ? null : ParseTs(r.GetString(14)),
                    r.IsDBNull(15) ? null : r.GetString(15),
                    (AdapterCapabilities)r.GetInt32(16),
                    r.GetInt32(17) != 0,
                    r.GetInt32(18) != 0,
                    r.GetInt32(19) != 0));
            }
            return list;
        }
    }

    public AgentInstance? GetAgent(string agentId) =>
        ListAgents(includeDemo: true).FirstOrDefault(a => string.Equals(a.AgentId, agentId, StringComparison.OrdinalIgnoreCase));

    // --- Projects ---
    public void UpsertProject(ProjectRecord p)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO projects(project_id,name,root_path,is_git_repo,head_sha,branch,is_dirty,git_status_summary,
                    docs_path,phase_goal,danger_rules,max_concurrency,lead_agent_id,reviewer_agent_id,
                    auto_dispatch_enabled,auto_dispatch_daily_cap,created_at_utc,updated_at_utc,is_demo)
                VALUES ($id,$name,$root,$git,$sha,$br,$dirty,$sum,$docs,$goal,$danger,$maxc,$lead,$rev,$auto,$cap,$created,$updated,$demo)
                ON CONFLICT(project_id) DO UPDATE SET
                    name=excluded.name, root_path=excluded.root_path, is_git_repo=excluded.is_git_repo,
                    head_sha=excluded.head_sha, branch=excluded.branch, is_dirty=excluded.is_dirty,
                    git_status_summary=excluded.git_status_summary, docs_path=excluded.docs_path,
                    phase_goal=excluded.phase_goal, danger_rules=excluded.danger_rules,
                    max_concurrency=excluded.max_concurrency, lead_agent_id=excluded.lead_agent_id,
                    reviewer_agent_id=excluded.reviewer_agent_id, auto_dispatch_enabled=excluded.auto_dispatch_enabled,
                    auto_dispatch_daily_cap=excluded.auto_dispatch_daily_cap, updated_at_utc=excluded.updated_at_utc,
                    is_demo=excluded.is_demo;
                """;
            cmd.Parameters.AddWithValue("$id", p.ProjectId);
            cmd.Parameters.AddWithValue("$name", p.Name);
            cmd.Parameters.AddWithValue("$root", p.RootPath);
            cmd.Parameters.AddWithValue("$git", p.IsGitRepo ? 1 : 0);
            cmd.Parameters.AddWithValue("$sha", (object?)p.HeadSha ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$br", (object?)p.Branch ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$dirty", p.IsDirty ? 1 : 0);
            cmd.Parameters.AddWithValue("$sum", (object?)p.GitStatusSummary ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$docs", (object?)p.DocsPath ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$goal", (object?)p.PhaseGoal ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$danger", p.DangerRules);
            cmd.Parameters.AddWithValue("$maxc", p.MaxConcurrency);
            cmd.Parameters.AddWithValue("$lead", (object?)p.LeadAgentId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$rev", (object?)p.ReviewerAgentId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$auto", p.AutoDispatchEnabled ? 1 : 0);
            cmd.Parameters.AddWithValue("$cap", p.AutoDispatchDailyCap);
            cmd.Parameters.AddWithValue("$created", FormatTs(p.CreatedAtUtc));
            cmd.Parameters.AddWithValue("$updated", FormatTs(p.UpdatedAtUtc));
            cmd.Parameters.AddWithValue("$demo", p.IsDemo ? 1 : 0);
            cmd.ExecuteNonQuery();
        }
    }

    public List<ProjectRecord> ListProjects(bool includeDemo = true)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "SELECT project_id,name,root_path,is_git_repo,head_sha,branch,is_dirty,git_status_summary,docs_path,phase_goal,danger_rules,max_concurrency,lead_agent_id,reviewer_agent_id,auto_dispatch_enabled,auto_dispatch_daily_cap,created_at_utc,updated_at_utc,is_demo FROM projects"
                + (includeDemo ? "" : " WHERE is_demo = 0")
                + " ORDER BY is_demo, updated_at_utc DESC;";
            var list = new List<ProjectRecord>();
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                list.Add(new ProjectRecord(
                    r.GetString(0), r.GetString(1), r.GetString(2), r.GetInt32(3) != 0,
                    r.IsDBNull(4) ? null : r.GetString(4),
                    r.IsDBNull(5) ? null : r.GetString(5),
                    r.GetInt32(6) != 0,
                    r.IsDBNull(7) ? null : r.GetString(7),
                    r.IsDBNull(8) ? null : r.GetString(8),
                    r.IsDBNull(9) ? null : r.GetString(9),
                    r.GetString(10), r.GetInt32(11),
                    r.IsDBNull(12) ? null : r.GetString(12),
                    r.IsDBNull(13) ? null : r.GetString(13),
                    r.GetInt32(14) != 0, r.GetInt32(15),
                    ParseTs(r.GetString(16)), ParseTs(r.GetString(17)),
                    r.GetInt32(18) != 0));
            }
            return list;
        }
    }

    public ProjectRecord? GetProject(string projectId) =>
        ListProjects(includeDemo: true).FirstOrDefault(p => string.Equals(p.ProjectId, projectId, StringComparison.OrdinalIgnoreCase));

    // --- Tasks ---
    public void InsertTask(TaskRecord t)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO tasks(task_id,project_id,title,goal,rationale,scope_files_json,forbidden_actions,dependencies_json,
                    priority,role,allowed_adapter,assigned_agent_id,reviewer_agent_id,base_commit_or_snapshot,
                    workspace_strategy,workspace_path,expected_artifacts_json,acceptance_criteria,budget_cap,budget_unit,
                    max_runtime_seconds,max_turns,state,state_reason,version,claimed_by_agent_id,lease_expires_at_utc,
                    auto_rework_count,dispatch_rationale,created_at_utc,updated_at_utc,is_demo)
                VALUES ($id,$pid,$title,$goal,$rat,$scope,$forb,$deps,$prio,$role,$adap,$ass,$rev,$base,$wsStrat,$wsPath,
                    $exp,$acc,$bcap,$bunit,$maxrt,$maxt,$state,$reason,$ver,$claimed,$lease,$rework,$drat,$created,$updated,$demo);
                """;
            BindTaskParams(cmd, t);
            cmd.ExecuteNonQuery();
        }
    }

    public bool UpdateTaskState(string taskId, TaskState newState, string? reason, int expectedVersion, string? workspacePath = null, string? assignedAgentId = null, string? dispatchRationale = null, bool incrementRework = false, string? requiredLeaseOwnerAgentId = null)
    {
        lock (_gate)
        {
            using var tx = _conn.BeginTransaction();
            var current = GetTaskCore(taskId, tx);
            if (current is null) return false;
            if (current.Version != expectedVersion) return false;
            if (!string.IsNullOrEmpty(requiredLeaseOwnerAgentId))
            {
                // Prevent stale/unauthorized worker from overwriting another holder's leased task!
                if (!string.Equals(current.ClaimedByAgentId, requiredLeaseOwnerAgentId, StringComparison.OrdinalIgnoreCase))
                    return false;
                if (current.LeaseExpiresAtUtc.HasValue && current.LeaseExpiresAtUtc.Value <= DateTimeOffset.UtcNow)
                    return false;
            }
            TaskStateMachine.EnsureTransition(current.State, newState);

            using var cmd = _conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                UPDATE tasks SET
                  state = $state,
                  state_reason = $reason,
                  version = version + 1,
                  workspace_path = COALESCE($ws, workspace_path),
                  assigned_agent_id = COALESCE($ass, assigned_agent_id),
                  dispatch_rationale = COALESCE($drat, dispatch_rationale),
                  auto_rework_count = auto_rework_count + $rw,
                  claimed_by_agent_id = CASE WHEN $clearClaim = 1 THEN NULL ELSE claimed_by_agent_id END,
                  lease_expires_at_utc = CASE WHEN $clearClaim = 1 THEN NULL ELSE lease_expires_at_utc END,
                  updated_at_utc = $ts
                WHERE task_id = $id AND version = $ver
                  AND ($owner IS NULL OR claimed_by_agent_id = $owner);
                """;
            var clearClaim = newState is TaskState.Ready or TaskState.Queued or TaskState.Cancelled or TaskState.Failed or TaskState.Accepted or TaskState.Merged or TaskState.Published or TaskState.InterruptedUnknown ? 1 : 0;
            cmd.Parameters.AddWithValue("$state", newState.ToString());
            cmd.Parameters.AddWithValue("$reason", (object?)reason ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$ws", (object?)workspacePath ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$ass", (object?)assignedAgentId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$drat", (object?)dispatchRationale ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$rw", incrementRework ? 1 : 0);
            cmd.Parameters.AddWithValue("$clearClaim", clearClaim);
            cmd.Parameters.AddWithValue("$ts", FormatTs(DateTimeOffset.UtcNow));
            cmd.Parameters.AddWithValue("$id", taskId);
            cmd.Parameters.AddWithValue("$ver", expectedVersion);
            cmd.Parameters.AddWithValue("$owner", (object?)requiredLeaseOwnerAgentId ?? DBNull.Value);
            var rows = cmd.ExecuteNonQuery();
            tx.Commit();
            return rows == 1;
        }
    }

    /// <summary>Atomic claim using optimistic concurrency version check + lease lock.</summary>
    public (bool Success, string? Error, TaskRecord? Task) TryClaimTask(string taskId, string agentId, int expectedVersion, int leaseSeconds = 300)
    {
        lock (_gate)
        {
            using var tx = _conn.BeginTransaction(System.Data.IsolationLevel.Serializable);
            // Force write lock immediately in SQLite
            var current = GetTaskCore(taskId, tx);
            if (current is null)
                return (false, "任务不存在", null);

            if (current.Version != expectedVersion)
                return (false, $"版本冲突：当前版本 {current.Version}，期望 {expectedVersion}", current);

            var now = DateTimeOffset.UtcNow;
            var leaseActive = current.ClaimedByAgentId is not null
                && !string.Equals(current.ClaimedByAgentId, agentId, StringComparison.OrdinalIgnoreCase)
                && current.LeaseExpiresAtUtc.HasValue
                && current.LeaseExpiresAtUtc.Value > now;

            if (leaseActive)
                return (false, $"任务已被 {current.ClaimedByAgentId} 持有（租约至 {current.LeaseExpiresAtUtc:HH:mm:ss} UTC）", current);

            if (current.State is not (TaskState.Queued or TaskState.Ready or TaskState.ChangesRequested))
                return (false, $"当前状态 {current.State} 不可认领", current);

            using var cmd = _conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                UPDATE tasks SET
                    state = 'Claimed',
                    state_reason = $reason,
                    claimed_by_agent_id = $agent,
                    assigned_agent_id = $agent,
                    lease_expires_at_utc = $lease,
                    version = version + 1,
                    updated_at_utc = $now
                WHERE task_id = $id AND version = $ver
                  AND state IN ('Queued', 'Ready', 'ChangesRequested');
                """;
            cmd.Parameters.AddWithValue("$reason", $"由 {agentId} 原子认领");
            cmd.Parameters.AddWithValue("$agent", agentId);
            cmd.Parameters.AddWithValue("$lease", FormatTs(now.AddSeconds(Math.Max(30, leaseSeconds))));
            cmd.Parameters.AddWithValue("$now", FormatTs(now));
            cmd.Parameters.AddWithValue("$id", taskId);
            cmd.Parameters.AddWithValue("$ver", expectedVersion);
            if (cmd.ExecuteNonQuery() != 1)
            {
                tx.Rollback();
                return (false, "并发认领冲突，请刷新后重试", current);
            }

            var updated = GetTaskCore(taskId, tx);
            tx.Commit();
            return (true, null, updated);
        }
    }

    public TaskRecord? GetTask(string taskId)
    {
        lock (_gate) return GetTaskCore(taskId, null);
    }

    public List<TaskRecord> ListTasks(string? projectId = null, TaskState? state = null, bool includeDemo = true)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            var where = new List<string>();
            if (!string.IsNullOrEmpty(projectId))
            {
                where.Add("project_id = $pid");
                cmd.Parameters.AddWithValue("$pid", projectId);
            }
            if (state.HasValue)
            {
                where.Add("state = $st");
                cmd.Parameters.AddWithValue("$st", state.Value.ToString());
            }
            if (!includeDemo) where.Add("is_demo = 0");
            cmd.CommandText = "SELECT task_id,project_id,title,goal,rationale,scope_files_json,forbidden_actions,dependencies_json,priority,role,allowed_adapter,assigned_agent_id,reviewer_agent_id,base_commit_or_snapshot,workspace_strategy,workspace_path,expected_artifacts_json,acceptance_criteria,budget_cap,budget_unit,max_runtime_seconds,max_turns,state,state_reason,version,claimed_by_agent_id,lease_expires_at_utc,auto_rework_count,dispatch_rationale,created_at_utc,updated_at_utc,is_demo FROM tasks"
                + (where.Count > 0 ? " WHERE " + string.Join(" AND ", where) : "")
                + " ORDER BY priority DESC, updated_at_utc DESC;";
            var list = new List<TaskRecord>();
            using var r = cmd.ExecuteReader();
            while (r.Read()) list.Add(ReadTask(r));
            return list;
        }
    }

    // --- Runs & Crash Recovery ---
    public void InsertRun(RunRecord run)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO runs(run_id,task_id,project_id,agent_id,adapter_id,session_id,idempotency_key,attempt,
                    actual_model,status,summary,exit_code,process_id,workspace_path,started_at_utc,ended_at_utc,last_heartbeat_utc,is_demo)
                VALUES ($rid,$tid,$pid,$aid,$adap,$sid,$idem,$att,$model,$status,$sum,$exit,$proc,$ws,$start,$end,$hb,$demo);
                """;
            cmd.Parameters.AddWithValue("$rid", run.RunId);
            cmd.Parameters.AddWithValue("$tid", run.TaskId);
            cmd.Parameters.AddWithValue("$pid", run.ProjectId);
            cmd.Parameters.AddWithValue("$aid", run.AgentId);
            cmd.Parameters.AddWithValue("$adap", run.AdapterId);
            cmd.Parameters.AddWithValue("$sid", (object?)run.SessionId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$idem", run.IdempotencyKey);
            cmd.Parameters.AddWithValue("$att", run.Attempt);
            cmd.Parameters.AddWithValue("$model", (object?)run.ActualModel ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$status", run.Status);
            cmd.Parameters.AddWithValue("$sum", (object?)run.Summary ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$exit", (object?)run.ExitCode ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$proc", (object?)run.ProcessId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$ws", (object?)run.WorkspacePath ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$start", FormatTs(run.StartedAtUtc));
            cmd.Parameters.AddWithValue("$end", run.EndedAtUtc.HasValue ? FormatTs(run.EndedAtUtc.Value) : DBNull.Value);
            cmd.Parameters.AddWithValue("$hb", run.LastHeartbeatUtc.HasValue ? FormatTs(run.LastHeartbeatUtc.Value) : DBNull.Value);
            cmd.Parameters.AddWithValue("$demo", run.IsDemo ? 1 : 0);
            cmd.ExecuteNonQuery();
        }
    }

    public void UpdateRun(string runId, string status, string? summary = null, int? exitCode = null, DateTimeOffset? endedAt = null, DateTimeOffset? heartbeatAt = null)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = """
                UPDATE runs SET
                  status = $st,
                  summary = COALESCE($sum, summary),
                  exit_code = COALESCE($exit, exit_code),
                  ended_at_utc = COALESCE($end, ended_at_utc),
                  last_heartbeat_utc = COALESCE($hb, last_heartbeat_utc)
                WHERE run_id = $rid;
                """;
            cmd.Parameters.AddWithValue("$st", status);
            cmd.Parameters.AddWithValue("$sum", (object?)summary ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$exit", (object?)exitCode ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$end", endedAt.HasValue ? FormatTs(endedAt.Value) : DBNull.Value);
            cmd.Parameters.AddWithValue("$hb", heartbeatAt.HasValue ? FormatTs(heartbeatAt.Value) : DBNull.Value);
            cmd.Parameters.AddWithValue("$rid", runId);
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// Recovers only tasks whose lease has expired or is null (or all when forceAllExpiredOrOrphaned=true after confirmed coordinator restart).
    /// Never touches active leased runs owned by a live coordinator.
    /// </summary>
    public int RecoverInterruptedRunsAfterRestart(bool includeUnexpiredLeases = false)
    {
        lock (_gate)
        {
            using var tx = _conn.BeginTransaction();
            var now = FormatTs(DateTimeOffset.UtcNow);
            int affectedTasks;
            using (var c1 = _conn.CreateCommand())
            {
                c1.Transaction = tx;
                c1.CommandText = includeUnexpiredLeases
                    ? """
                    UPDATE tasks SET state = 'InterruptedUnknown',
                        state_reason = '应用重启后检测到未终态运行，禁止自动重发 prompt，请人工确认工作区状态',
                        claimed_by_agent_id = NULL, lease_expires_at_utc = NULL,
                        version = version + 1, updated_at_utc = $now
                    WHERE state IN ('Running', 'Claimed');
                    """
                    : """
                    UPDATE tasks SET state = 'InterruptedUnknown',
                        state_reason = '协调器检测到租约已过期的未终态运行，禁止自动重发 prompt，请人工确认工作区状态',
                        claimed_by_agent_id = NULL, lease_expires_at_utc = NULL,
                        version = version + 1, updated_at_utc = $now
                    WHERE state IN ('Running', 'Claimed')
                      AND (lease_expires_at_utc IS NULL OR lease_expires_at_utc <= $now);
                    """;
                c1.Parameters.AddWithValue("$now", now);
                affectedTasks = c1.ExecuteNonQuery();
            }
            using (var c2 = _conn.CreateCommand())
            {
                c2.Transaction = tx;
                c2.CommandText = includeUnexpiredLeases
                    ? """
                    UPDATE runs SET status = 'interrupted_unknown',
                        summary = COALESCE(summary, '') || ' [重启恢复: 未知终止]',
                        ended_at_utc = $now
                    WHERE status IN ('running', 'starting', 'claimed');
                    """
                    : """
                    UPDATE runs SET status = 'interrupted_unknown',
                        summary = COALESCE(summary, '') || ' [重启恢复: 租约过期]',
                        ended_at_utc = $now
                    WHERE status IN ('running', 'starting', 'claimed')
                      AND task_id IN (SELECT task_id FROM tasks WHERE state = 'InterruptedUnknown');
                    """;
                c2.Parameters.AddWithValue("$now", now);
                c2.ExecuteNonQuery();
            }
            tx.Commit();
            return affectedTasks;
        }
    }

    public List<RunRecord> ListRuns(string? taskId = null, string? projectId = null, int limit = 100)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            var where = new List<string>();
            if (!string.IsNullOrEmpty(taskId)) { where.Add("task_id = $tid"); cmd.Parameters.AddWithValue("$tid", taskId); }
            if (!string.IsNullOrEmpty(projectId)) { where.Add("project_id = $pid"); cmd.Parameters.AddWithValue("$pid", projectId); }
            cmd.CommandText = "SELECT run_id,task_id,project_id,agent_id,adapter_id,session_id,idempotency_key,attempt,actual_model,status,summary,exit_code,process_id,workspace_path,started_at_utc,ended_at_utc,last_heartbeat_utc,is_demo FROM runs"
                + (where.Count > 0 ? " WHERE " + string.Join(" AND ", where) : "")
                + " ORDER BY started_at_utc DESC LIMIT $lim;";
            cmd.Parameters.AddWithValue("$lim", Math.Clamp(limit, 1, 500));
            var list = new List<RunRecord>();
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                list.Add(new RunRecord(
                    r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4),
                    r.IsDBNull(5) ? null : r.GetString(5), r.GetString(6), r.GetInt32(7),
                    r.IsDBNull(8) ? null : r.GetString(8), r.GetString(9),
                    r.IsDBNull(10) ? null : r.GetString(10),
                    r.IsDBNull(11) ? null : r.GetInt32(11),
                    r.IsDBNull(12) ? null : r.GetInt32(12),
                    r.IsDBNull(13) ? null : r.GetString(13),
                    ParseTs(r.GetString(14)),
                    r.IsDBNull(15) ? null : ParseTs(r.GetString(15)),
                    r.IsDBNull(16) ? null : ParseTs(r.GetString(16)),
                    r.GetInt32(17) != 0));
            }
            return list;
        }
    }

    // --- Messages, Dedup, Cursors ---
    public (bool Inserted, MessageRecord? Message, string? Reason) InsertMessageWithDedup(MessageRecord m)
    {
        lock (_gate)
        {
            var dedupKey = $"{m.ProjectId}|{m.RecipientId ?? m.Channel}|{m.TaskId ?? ""}|{m.ContentHash}";
            using var tx = _conn.BeginTransaction();
            using (var check = _conn.CreateCommand())
            {
                check.Transaction = tx;
                check.CommandText = "INSERT OR IGNORE INTO message_dedup(dedup_key, created_at_utc) VALUES ($k, $ts);";
                check.Parameters.AddWithValue("$k", dedupKey);
                check.Parameters.AddWithValue("$ts", FormatTs(m.CreatedAtUtc));
                if (check.ExecuteNonQuery() == 0)
                {
                    tx.Rollback();
                    return (false, null, "重复消息已去重（相同接收者+任务+内容哈希）");
                }
            }
            using var cmd = _conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO messages(message_id,project_id,channel,sender_id,recipient_id,task_id,reply_to_message_id,
                    body,mentions_json,artifact_refs_json,source,cause_event_id,hop_count,content_hash,created_at_utc,is_demo)
                VALUES ($mid,$pid,$ch,$sender,$rec,$tid,$reply,$body,$ment,$art,$src,$cause,$hop,$hash,$ts,$demo);
                """;
            cmd.Parameters.AddWithValue("$mid", m.MessageId);
            cmd.Parameters.AddWithValue("$pid", m.ProjectId);
            cmd.Parameters.AddWithValue("$ch", m.Channel);
            cmd.Parameters.AddWithValue("$sender", m.SenderId);
            cmd.Parameters.AddWithValue("$rec", (object?)m.RecipientId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$tid", (object?)m.TaskId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$reply", (object?)m.ReplyToMessageId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$body", m.Body);
            cmd.Parameters.AddWithValue("$ment", m.MentionsJson);
            cmd.Parameters.AddWithValue("$art", m.ArtifactRefsJson);
            cmd.Parameters.AddWithValue("$src", m.Source);
            cmd.Parameters.AddWithValue("$cause", m.CauseEventId);
            cmd.Parameters.AddWithValue("$hop", m.HopCount);
            cmd.Parameters.AddWithValue("$hash", m.ContentHash);
            cmd.Parameters.AddWithValue("$ts", FormatTs(m.CreatedAtUtc));
            cmd.Parameters.AddWithValue("$demo", m.IsDemo ? 1 : 0);
            cmd.ExecuteNonQuery();
            tx.Commit();
            return (true, m, null);
        }
    }

    public List<(long Seq, MessageRecord Message)> ListMessages(string projectId, string? channel = null, long afterSeq = 0, int limit = 200, string? recipientOrMentionForAgent = null)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            var where = new List<string> { "project_id = $pid", "seq > $after" };
            cmd.Parameters.AddWithValue("$pid", projectId);
            cmd.Parameters.AddWithValue("$after", afterSeq);
            if (!string.IsNullOrEmpty(channel))
            {
                where.Add("channel = $ch");
                cmd.Parameters.AddWithValue("$ch", channel);
            }
            if (!string.IsNullOrEmpty(recipientOrMentionForAgent))
            {
                where.Add("(recipient_id = $ag OR mentions_json LIKE $agLike OR recipient_id IS NULL)");
                cmd.Parameters.AddWithValue("$ag", recipientOrMentionForAgent);
                cmd.Parameters.AddWithValue("$agLike", $"%\"{recipientOrMentionForAgent}\"%");
            }
            cmd.CommandText = "SELECT seq,message_id,project_id,channel,sender_id,recipient_id,task_id,reply_to_message_id,body,mentions_json,artifact_refs_json,source,cause_event_id,hop_count,content_hash,created_at_utc,is_demo FROM messages WHERE "
                + string.Join(" AND ", where)
                + " ORDER BY seq ASC LIMIT $lim;";
            cmd.Parameters.AddWithValue("$lim", Math.Clamp(limit, 1, 500));

            var list = new List<(long, MessageRecord)>();
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                list.Add((r.GetInt64(0), new MessageRecord(
                    r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4),
                    r.IsDBNull(5) ? null : r.GetString(5),
                    r.IsDBNull(6) ? null : r.GetString(6),
                    r.IsDBNull(7) ? null : r.GetString(7),
                    r.GetString(8), r.GetString(9), r.GetString(10),
                    r.GetString(11), r.GetString(12), r.GetInt32(13), r.GetString(14),
                    ParseTs(r.GetString(15)), r.GetInt32(16) != 0)));
            }
            return list;
        }
    }

    /// <summary>
    /// SQL-level filtered recent messages query (ORDER BY seq DESC LIMIT), returned in chronological ASC order.
    /// Fixes S05 so the newest messages are ALWAYS visible even with 151 / 1000+ mixed-channel messages.
    /// </summary>
    public List<(long Seq, MessageRecord Message)> ListRecentMessages(
        string projectId,
        string[]? channels = null,
        string? agentFilter = null,
        long? beforeSeq = null,
        int limit = 40)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            var where = new List<string> { "project_id = $pid" };
            cmd.Parameters.AddWithValue("$pid", projectId);

            if (beforeSeq.HasValue && beforeSeq.Value > 0)
            {
                where.Add("seq < $before");
                cmd.Parameters.AddWithValue("$before", beforeSeq.Value);
            }
            if (channels is { Length: > 0 })
            {
                var placeholders = new List<string>();
                for (int i = 0; i < channels.Length; i++)
                {
                    var ph = $"$ch{i}";
                    placeholders.Add(ph);
                    cmd.Parameters.AddWithValue(ph, channels[i]);
                }
                where.Add($"channel IN ({string.Join(",", placeholders)})");
            }
            if (!string.IsNullOrEmpty(agentFilter))
            {
                where.Add("(sender_id = $ag OR recipient_id = $ag)");
                cmd.Parameters.AddWithValue("$ag", agentFilter);
            }

            cmd.CommandText = "SELECT seq,message_id,project_id,channel,sender_id,recipient_id,task_id,reply_to_message_id,body,mentions_json,artifact_refs_json,source,cause_event_id,hop_count,content_hash,created_at_utc,is_demo FROM messages WHERE "
                + string.Join(" AND ", where)
                + " ORDER BY seq DESC LIMIT $lim;";
            cmd.Parameters.AddWithValue("$lim", Math.Clamp(limit, 1, 500));

            var list = new List<(long, MessageRecord)>();
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                list.Add((r.GetInt64(0), new MessageRecord(
                    r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4),
                    r.IsDBNull(5) ? null : r.GetString(5),
                    r.IsDBNull(6) ? null : r.GetString(6),
                    r.IsDBNull(7) ? null : r.GetString(7),
                    r.GetString(8), r.GetString(9), r.GetString(10),
                    r.GetString(11), r.GetString(12), r.GetInt32(13), r.GetString(14),
                    ParseTs(r.GetString(15)), r.GetInt32(16) != 0)));
            }
            list.Reverse();
            return list;
        }
    }

    public long GetMessageCursor(string agentId, string projectId)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "SELECT last_seq FROM message_cursors WHERE agent_id = $aid AND project_id = $pid;";
            cmd.Parameters.AddWithValue("$aid", agentId);
            cmd.Parameters.AddWithValue("$pid", projectId);
            var res = cmd.ExecuteScalar();
            return res is null or DBNull ? 0 : Convert.ToInt64(res);
        }
    }

    public void AckMessageCursor(string agentId, string projectId, long seq)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO message_cursors(agent_id, project_id, last_seq)
                VALUES ($aid, $pid, $seq)
                ON CONFLICT(agent_id, project_id) DO UPDATE SET last_seq = MAX(last_seq, excluded.last_seq);
                """;
            cmd.Parameters.AddWithValue("$aid", agentId);
            cmd.Parameters.AddWithValue("$pid", projectId);
            cmd.Parameters.AddWithValue("$seq", seq);
            cmd.ExecuteNonQuery();
        }
    }

    // --- Events ---
    public EventEnvelope AppendEvent(EventEnvelope e)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO events(event_id,source_adapter,protocol,protocol_version,project_id,agent_id,session_id,
                    run_id,task_id,ts_utc,kind,payload_json,summary,source_evidence,is_demo)
                VALUES ($eid,$src,$proto,$pver,$pid,$aid,$sid,$rid,$tid,$ts,$kind,$payload,$sum,$ev,$demo);
                SELECT last_insert_rowid();
                """;
            cmd.Parameters.AddWithValue("$eid", e.EventId);
            cmd.Parameters.AddWithValue("$src", e.SourceAdapter);
            cmd.Parameters.AddWithValue("$proto", e.Protocol);
            cmd.Parameters.AddWithValue("$pver", (object?)e.ProtocolVersion ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$pid", (object?)e.ProjectId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$aid", (object?)e.AgentId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$sid", (object?)e.SessionId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$rid", (object?)e.RunId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$tid", (object?)e.TaskId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$ts", FormatTs(e.TsUtc));
            cmd.Parameters.AddWithValue("$kind", e.Kind.ToString());
            cmd.Parameters.AddWithValue("$payload", PathSecurity.RedactSecrets(e.PayloadJson));
            cmd.Parameters.AddWithValue("$sum", PathSecurity.RedactSecrets(e.Summary));
            cmd.Parameters.AddWithValue("$ev", (object?)e.SourceEvidence ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$demo", e.IsDemo ? 1 : 0);
            var seq = Convert.ToInt64(cmd.ExecuteScalar() ?? 0);
            return e with { Sequence = seq };
        }
    }

    public List<EventEnvelope> ListEvents(string? projectId = null, string? taskId = null, int limit = 200)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            var where = new List<string>();
            if (!string.IsNullOrEmpty(projectId)) { where.Add("project_id = $pid"); cmd.Parameters.AddWithValue("$pid", projectId); }
            if (!string.IsNullOrEmpty(taskId)) { where.Add("task_id = $tid"); cmd.Parameters.AddWithValue("$tid", taskId); }
            cmd.CommandText = "SELECT sequence,event_id,source_adapter,protocol,protocol_version,project_id,agent_id,session_id,run_id,task_id,ts_utc,kind,payload_json,summary,source_evidence,is_demo FROM events"
                + (where.Count > 0 ? " WHERE " + string.Join(" AND ", where) : "")
                + " ORDER BY sequence DESC LIMIT $lim;";
            cmd.Parameters.AddWithValue("$lim", Math.Clamp(limit, 1, 1000));
            var list = new List<EventEnvelope>();
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                list.Add(new EventEnvelope(
                    r.GetString(1), r.GetString(2), r.GetString(3),
                    r.IsDBNull(4) ? null : r.GetString(4),
                    r.IsDBNull(5) ? null : r.GetString(5),
                    r.IsDBNull(6) ? null : r.GetString(6),
                    r.IsDBNull(7) ? null : r.GetString(7),
                    r.IsDBNull(8) ? null : r.GetString(8),
                    r.IsDBNull(9) ? null : r.GetString(9),
                    ParseTs(r.GetString(10)), r.GetInt64(0),
                    Enum.Parse<EventKind>(r.GetString(11)),
                    r.GetString(12), r.GetString(13),
                    r.IsDBNull(14) ? null : r.GetString(14),
                    r.GetInt32(15) != 0));
            }
            return list;
        }
    }

    // --- Decisions ---
    public void InsertDecision(DecisionRecord d)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO decisions(decision_id,project_id,task_id,agent_id,category,title,detail,options_json,
                    recommended_option,action_target,action_name,status,decided_by,resolution_note,
                    created_at_utc,expires_at_utc,decided_at_utc,is_demo)
                VALUES ($id,$pid,$tid,$aid,$cat,$title,$detail,$opts,$rec,$target,$act,$st,$by,$note,$cr,$exp,$dec,$demo);
                """;
            cmd.Parameters.AddWithValue("$id", d.DecisionId);
            cmd.Parameters.AddWithValue("$pid", d.ProjectId);
            cmd.Parameters.AddWithValue("$tid", (object?)d.TaskId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$aid", (object?)d.AgentId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$cat", d.Category.ToString());
            cmd.Parameters.AddWithValue("$title", d.Title);
            cmd.Parameters.AddWithValue("$detail", d.Detail);
            cmd.Parameters.AddWithValue("$opts", d.OptionsJson);
            cmd.Parameters.AddWithValue("$rec", (object?)d.RecommendedOption ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$target", (object?)d.ActionTarget ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$act", (object?)d.ActionName ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$st", d.Status.ToString());
            cmd.Parameters.AddWithValue("$by", (object?)d.DecidedBy ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$note", (object?)d.ResolutionNote ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$cr", FormatTs(d.CreatedAtUtc));
            cmd.Parameters.AddWithValue("$exp", d.ExpiresAtUtc.HasValue ? FormatTs(d.ExpiresAtUtc.Value) : DBNull.Value);
            cmd.Parameters.AddWithValue("$dec", d.DecidedAtUtc.HasValue ? FormatTs(d.DecidedAtUtc.Value) : DBNull.Value);
            cmd.Parameters.AddWithValue("$demo", d.IsDemo ? 1 : 0);
            cmd.ExecuteNonQuery();
        }
    }

    public bool ResolveDecision(string decisionId, DecisionStatus status, string decidedBy, string? note)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = """
                UPDATE decisions SET status = $st, decided_by = $by, resolution_note = $note, decided_at_utc = $now
                WHERE decision_id = $id AND status = 'Pending';
                """;
            cmd.Parameters.AddWithValue("$st", status.ToString());
            cmd.Parameters.AddWithValue("$by", decidedBy);
            cmd.Parameters.AddWithValue("$note", (object?)note ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$now", FormatTs(DateTimeOffset.UtcNow));
            cmd.Parameters.AddWithValue("$id", decisionId);
            return cmd.ExecuteNonQuery() == 1;
        }
    }

    public List<DecisionRecord> ListDecisions(string? projectId = null, DecisionStatus? status = null, bool includeDemo = true)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            var where = new List<string>();
            if (!string.IsNullOrEmpty(projectId)) { where.Add("project_id = $pid"); cmd.Parameters.AddWithValue("$pid", projectId); }
            if (status.HasValue) { where.Add("status = $st"); cmd.Parameters.AddWithValue("$st", status.Value.ToString()); }
            if (!includeDemo) where.Add("is_demo = 0");
            cmd.CommandText = "SELECT decision_id,project_id,task_id,agent_id,category,title,detail,options_json,recommended_option,action_target,action_name,status,decided_by,resolution_note,created_at_utc,expires_at_utc,decided_at_utc,is_demo FROM decisions"
                + (where.Count > 0 ? " WHERE " + string.Join(" AND ", where) : "")
                + " ORDER BY CASE status WHEN 'Pending' THEN 0 ELSE 1 END, created_at_utc DESC;";
            var list = new List<DecisionRecord>();
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                list.Add(new DecisionRecord(
                    r.GetString(0), r.GetString(1),
                    r.IsDBNull(2) ? null : r.GetString(2),
                    r.IsDBNull(3) ? null : r.GetString(3),
                    Enum.Parse<DecisionCategory>(r.GetString(4)),
                    r.GetString(5), r.GetString(6), r.GetString(7),
                    r.IsDBNull(8) ? null : r.GetString(8),
                    r.IsDBNull(9) ? null : r.GetString(9),
                    r.IsDBNull(10) ? null : r.GetString(10),
                    Enum.Parse<DecisionStatus>(r.GetString(11)),
                    r.IsDBNull(12) ? null : r.GetString(12),
                    r.IsDBNull(13) ? null : r.GetString(13),
                    ParseTs(r.GetString(14)),
                    r.IsDBNull(15) ? null : ParseTs(r.GetString(15)),
                    r.IsDBNull(16) ? null : ParseTs(r.GetString(16)),
                    r.GetInt32(17) != 0));
            }
            return list;
        }
    }

    // --- Artifacts, Proposals, Knowledge, Tokens ---
    public void InsertArtifact(ArtifactRecord a)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO artifacts(artifact_id,project_id,task_id,run_id,relative_path,sha256,kind,size_bytes,created_by,created_at_utc,is_demo)
                VALUES ($id,$pid,$tid,$rid,$path,$sha,$kind,$size,$by,$ts,$demo);
                """;
            cmd.Parameters.AddWithValue("$id", a.ArtifactId);
            cmd.Parameters.AddWithValue("$pid", a.ProjectId);
            cmd.Parameters.AddWithValue("$tid", a.TaskId);
            cmd.Parameters.AddWithValue("$rid", (object?)a.RunId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$path", a.RelativePath);
            cmd.Parameters.AddWithValue("$sha", a.Sha256);
            cmd.Parameters.AddWithValue("$kind", a.Kind);
            cmd.Parameters.AddWithValue("$size", a.SizeBytes);
            cmd.Parameters.AddWithValue("$by", a.CreatedBy);
            cmd.Parameters.AddWithValue("$ts", FormatTs(a.CreatedAtUtc));
            cmd.Parameters.AddWithValue("$demo", a.IsDemo ? 1 : 0);
            cmd.ExecuteNonQuery();
        }
    }

    public List<ArtifactRecord> ListArtifacts(string? taskId = null, string? projectId = null)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            var where = new List<string>();
            if (!string.IsNullOrEmpty(taskId)) { where.Add("task_id = $tid"); cmd.Parameters.AddWithValue("$tid", taskId); }
            if (!string.IsNullOrEmpty(projectId)) { where.Add("project_id = $pid"); cmd.Parameters.AddWithValue("$pid", projectId); }
            cmd.CommandText = "SELECT artifact_id,project_id,task_id,run_id,relative_path,sha256,kind,size_bytes,created_by,created_at_utc,is_demo FROM artifacts"
                + (where.Count > 0 ? " WHERE " + string.Join(" AND ", where) : "")
                + " ORDER BY created_at_utc DESC;";
            var list = new List<ArtifactRecord>();
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                list.Add(new ArtifactRecord(
                    r.GetString(0), r.GetString(1), r.GetString(2),
                    r.IsDBNull(3) ? null : r.GetString(3), r.GetString(4), r.GetString(5),
                    r.GetString(6), r.GetInt64(7), r.GetString(8), ParseTs(r.GetString(9)), r.GetInt32(10) != 0));
            }
            return list;
        }
    }

    public void InsertProposal(TaskProposal p)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO proposals(proposal_id,project_id,proposed_by_agent_id,proposal_type,target_task_id,suggested_agent_id,title,payload_json,status,created_at_utc)
                VALUES ($id,$pid,$by,$type,$tid,$sug,$title,$payload,$st,$ts);
                """;
            cmd.Parameters.AddWithValue("$id", p.ProposalId);
            cmd.Parameters.AddWithValue("$pid", p.ProjectId);
            cmd.Parameters.AddWithValue("$by", p.ProposedByAgentId);
            cmd.Parameters.AddWithValue("$type", p.ProposalType);
            cmd.Parameters.AddWithValue("$tid", (object?)p.TargetTaskId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$sug", (object?)p.SuggestedAgentId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$title", p.Title);
            cmd.Parameters.AddWithValue("$payload", p.PayloadJson);
            cmd.Parameters.AddWithValue("$st", p.Status);
            cmd.Parameters.AddWithValue("$ts", FormatTs(p.CreatedAtUtc));
            cmd.ExecuteNonQuery();
        }
    }

    public List<TaskProposal> ListProposals(string? projectId = null)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "SELECT proposal_id,project_id,proposed_by_agent_id,proposal_type,target_task_id,suggested_agent_id,title,payload_json,status,created_at_utc FROM proposals"
                + (!string.IsNullOrEmpty(projectId) ? " WHERE project_id = $pid" : "")
                + " ORDER BY created_at_utc DESC;";
            if (!string.IsNullOrEmpty(projectId)) cmd.Parameters.AddWithValue("$pid", projectId);
            var list = new List<TaskProposal>();
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                list.Add(new TaskProposal(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3),
                    r.IsDBNull(4) ? null : r.GetString(4), r.IsDBNull(5) ? null : r.GetString(5),
                    r.GetString(6), r.GetString(7), r.GetString(8), ParseTs(r.GetString(9))));
            }
            return list;
        }
    }

    public void InsertKnowledge(KnowledgeEntry k)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO knowledge(entry_id,project_id,category,title,content,source_ref,recorded_by,created_at_utc)
                VALUES ($id,$pid,$cat,$title,$content,$src,$by,$ts);
                """;
            cmd.Parameters.AddWithValue("$id", k.EntryId);
            cmd.Parameters.AddWithValue("$pid", k.ProjectId);
            cmd.Parameters.AddWithValue("$cat", k.Category);
            cmd.Parameters.AddWithValue("$title", k.Title);
            cmd.Parameters.AddWithValue("$content", k.Content);
            cmd.Parameters.AddWithValue("$src", k.SourceRef);
            cmd.Parameters.AddWithValue("$by", k.RecordedBy);
            cmd.Parameters.AddWithValue("$ts", FormatTs(k.CreatedAtUtc));
            cmd.ExecuteNonQuery();
        }
    }

    public List<KnowledgeEntry> ListKnowledge(string projectId, string? category = null)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            var where = "project_id = $pid" + (category is not null ? " AND category = $cat" : "");
            cmd.CommandText = $"SELECT entry_id,project_id,category,title,content,source_ref,recorded_by,created_at_utc FROM knowledge WHERE {where} ORDER BY created_at_utc DESC;";
            cmd.Parameters.AddWithValue("$pid", projectId);
            if (category is not null) cmd.Parameters.AddWithValue("$cat", category);
            var list = new List<KnowledgeEntry>();
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                list.Add(new KnowledgeEntry(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3),
                    r.GetString(4), r.GetString(5), r.GetString(6), ParseTs(r.GetString(7))));
            }
            return list;
        }
    }

    public void InsertToken(AgentToken t)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO tokens(token_id,token_hash,agent_id,project_id,scopes,created_at_utc,expires_at_utc,revoked)
                VALUES ($id,$hash,$aid,$pid,$scopes,$cr,$exp,$rev);
                """;
            cmd.Parameters.AddWithValue("$id", t.TokenId);
            cmd.Parameters.AddWithValue("$hash", t.TokenHash);
            cmd.Parameters.AddWithValue("$aid", t.AgentId);
            cmd.Parameters.AddWithValue("$pid", t.ProjectId);
            cmd.Parameters.AddWithValue("$scopes", t.Scopes);
            cmd.Parameters.AddWithValue("$cr", FormatTs(t.CreatedAtUtc));
            cmd.Parameters.AddWithValue("$exp", t.ExpiresAtUtc.HasValue ? FormatTs(t.ExpiresAtUtc.Value) : DBNull.Value);
            cmd.Parameters.AddWithValue("$rev", t.Revoked ? 1 : 0);
            cmd.ExecuteNonQuery();
        }
    }

    public AgentToken? FindTokenByHash(string tokenHash)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "SELECT token_id,token_hash,agent_id,project_id,scopes,created_at_utc,expires_at_utc,revoked FROM tokens WHERE token_hash = $h;";
            cmd.Parameters.AddWithValue("$h", tokenHash);
            using var r = cmd.ExecuteReader();
            if (!r.Read()) return null;
            return new AgentToken(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3),
                r.GetString(4), ParseTs(r.GetString(5)), r.IsDBNull(6) ? null : ParseTs(r.GetString(6)), r.GetInt32(7) != 0);
        }
    }

    public bool RevokeToken(string tokenId)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "UPDATE tokens SET revoked = 1 WHERE token_id = $id;";
            cmd.Parameters.AddWithValue("$id", tokenId);
            return cmd.ExecuteNonQuery() == 1;
        }
    }

    public void BackupTo(string destinationPath)
    {
        lock (_gate)
        {
            var fullDest = Path.GetFullPath(destinationPath);
            var dir = Path.GetDirectoryName(fullDest);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            using var dest = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = fullDest }.ToString());
            dest.Open();
            _conn.BackupDatabase(dest);
        }
    }

    public void DeleteDemoData()
    {
        lock (_gate)
        {
            using var tx = _conn.BeginTransaction();
            foreach (var tbl in new[] { "artifacts", "decisions", "events", "messages", "runs", "tasks", "projects", "quotas", "provider_accounts", "agents" })
            {
                ExecTx(tx, $"DELETE FROM {tbl} WHERE is_demo = 1;");
            }
            tx.Commit();
        }
    }

    private TaskRecord? GetTaskCore(string taskId, SqliteTransaction? tx)
    {
        using var cmd = _conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT task_id,project_id,title,goal,rationale,scope_files_json,forbidden_actions,dependencies_json,priority,role,allowed_adapter,assigned_agent_id,reviewer_agent_id,base_commit_or_snapshot,workspace_strategy,workspace_path,expected_artifacts_json,acceptance_criteria,budget_cap,budget_unit,max_runtime_seconds,max_turns,state,state_reason,version,claimed_by_agent_id,lease_expires_at_utc,auto_rework_count,dispatch_rationale,created_at_utc,updated_at_utc,is_demo FROM tasks WHERE task_id = $id;";
        cmd.Parameters.AddWithValue("$id", taskId);
        using var r = cmd.ExecuteReader();
        return r.Read() ? ReadTask(r) : null;
    }

    private static TaskRecord ReadTask(SqliteDataReader r) => new(
        r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4),
        r.GetString(5), r.GetString(6), r.GetString(7), r.GetInt32(8), r.GetString(9),
        r.IsDBNull(10) ? null : r.GetString(10),
        r.IsDBNull(11) ? null : r.GetString(11),
        r.IsDBNull(12) ? null : r.GetString(12),
        r.IsDBNull(13) ? null : r.GetString(13),
        Enum.Parse<WorkspaceStrategy>(r.GetString(14)),
        r.IsDBNull(15) ? null : r.GetString(15),
        r.GetString(16), r.GetString(17),
        r.IsDBNull(18) ? null : r.GetDouble(18),
        r.GetString(19), r.GetInt32(20), r.GetInt32(21),
        Enum.Parse<TaskState>(r.GetString(22)),
        r.IsDBNull(23) ? null : r.GetString(23),
        r.GetInt32(24),
        r.IsDBNull(25) ? null : r.GetString(25),
        r.IsDBNull(26) ? null : ParseTs(r.GetString(26)),
        r.GetInt32(27),
        r.IsDBNull(28) ? null : r.GetString(28),
        ParseTs(r.GetString(29)), ParseTs(r.GetString(30)),
        r.GetInt32(31) != 0);

    private static void BindTaskParams(SqliteCommand cmd, TaskRecord t)
    {
        cmd.Parameters.AddWithValue("$id", t.TaskId);
        cmd.Parameters.AddWithValue("$pid", t.ProjectId);
        cmd.Parameters.AddWithValue("$title", t.Title);
        cmd.Parameters.AddWithValue("$goal", t.Goal);
        cmd.Parameters.AddWithValue("$rat", t.Rationale);
        cmd.Parameters.AddWithValue("$scope", t.ScopeFilesJson);
        cmd.Parameters.AddWithValue("$forb", t.ForbiddenActions);
        cmd.Parameters.AddWithValue("$deps", t.DependenciesJson);
        cmd.Parameters.AddWithValue("$prio", t.Priority);
        cmd.Parameters.AddWithValue("$role", t.Role);
        cmd.Parameters.AddWithValue("$adap", (object?)t.AllowedAdapter ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$ass", (object?)t.AssignedAgentId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$rev", (object?)t.ReviewerAgentId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$base", (object?)t.BaseCommitOrSnapshot ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$wsStrat", t.WorkspaceStrategy.ToString());
        cmd.Parameters.AddWithValue("$wsPath", (object?)t.WorkspacePath ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$exp", t.ExpectedArtifactsJson);
        cmd.Parameters.AddWithValue("$acc", t.AcceptanceCriteria);
        cmd.Parameters.AddWithValue("$bcap", (object?)t.BudgetCap ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$bunit", t.BudgetUnit);
        cmd.Parameters.AddWithValue("$maxrt", t.MaxRuntimeSeconds);
        cmd.Parameters.AddWithValue("$maxt", t.MaxTurns);
        cmd.Parameters.AddWithValue("$state", t.State.ToString());
        cmd.Parameters.AddWithValue("$reason", (object?)t.StateReason ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$ver", t.Version);
        cmd.Parameters.AddWithValue("$claimed", (object?)t.ClaimedByAgentId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$lease", t.LeaseExpiresAtUtc.HasValue ? FormatTs(t.LeaseExpiresAtUtc.Value) : DBNull.Value);
        cmd.Parameters.AddWithValue("$rework", t.AutoReworkCount);
        cmd.Parameters.AddWithValue("$drat", (object?)t.DispatchRationale ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$created", FormatTs(t.CreatedAtUtc));
        cmd.Parameters.AddWithValue("$updated", FormatTs(t.UpdatedAtUtc));
        cmd.Parameters.AddWithValue("$demo", t.IsDemo ? 1 : 0);
    }

    private void ExecuteNonQuery(string sql)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private object? ExecuteScalar(string sql)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar();
    }

    private void ExecTx(SqliteTransaction tx, string sql)
    {
        using var cmd = _conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static string FormatTs(DateTimeOffset ts) => ts.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
    private static DateTimeOffset ParseTs(string s) => DateTimeOffset.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);

    public void Dispose()
    {
        lock (_gate)
        {
            _conn.Dispose();
        }
    }
}
