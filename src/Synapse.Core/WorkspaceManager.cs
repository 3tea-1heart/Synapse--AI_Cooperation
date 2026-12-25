using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Synapse.Core;

public sealed class WorkspaceManager
{
    public GitInspection InspectDirectoryReadOnly(string rootPath)
    {
        if (string.IsNullOrWhiteSpace(rootPath) || !Directory.Exists(rootPath))
            return new GitInspection(false, false, null, null, false, 0, "目录不存在", "目标路径不存在");

        if (PathSecurity.IsUncOrDevicePath(rootPath))
            return new GitInspection(false, false, null, null, false, 0, "拒绝 UNC/设备路径", "安全策略禁止");

        var insideGit = RunGit(rootPath, "rev-parse", "--is-inside-work-tree");
        if (insideGit.ExitCode != 0 || !string.Equals(insideGit.Stdout.Trim(), "true", StringComparison.OrdinalIgnoreCase))
        {
            return new GitInspection(true, false, null, null, false, 0, "非 Git 目录（支持受控文件快照复制）", null);
        }

        var head = RunGit(rootPath, "rev-parse", "HEAD");
        var branch = RunGit(rootPath, "branch", "--show-current");
        var status = RunGit(rootPath, "status", "--porcelain");
        var worktrees = RunGit(rootPath, "worktree", "list", "--porcelain");

        var statusLines = status.Stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        var wtCount = worktrees.Stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Count(l => l.StartsWith("worktree ", StringComparison.Ordinal));

        return new GitInspection(
            Exists: true,
            IsGitRepo: true,
            HeadSha: head.ExitCode == 0 ? head.Stdout.Trim() : null,
            Branch: branch.ExitCode == 0 ? branch.Stdout.Trim() : null,
            IsDirty: statusLines.Length > 0,
            WorktreeCount: Math.Max(1, wtCount),
            StatusSummary: statusLines.Length == 0 ? "工作区干净" : $"存在 {statusLines.Length} 处未提交改动（禁止自动 stash/reset）",
            Error: null);
    }

    public (string WorkspacePath, WorkspaceStrategy ActualStrategy, string? BaseOrManifestHash, string Note) ProvisionTaskWorkspace(
        ProjectRecord project,
        TaskRecord task,
        string managedWorkspacesRoot)
    {
        var safeProj = PathSecurity.SanitizeIdentifier(project.ProjectId, "proj");
        var safeTask = PathSecurity.SanitizeIdentifier(task.TaskId, "task");
        var targetDir = PathSecurity.SafeJoin(managedWorkspacesRoot, safeProj, safeTask);
        Directory.CreateDirectory(Path.GetDirectoryName(targetDir)!);

        if (Directory.Exists(targetDir) && Directory.EnumerateFileSystemEntries(targetDir).Any())
        {
            return (targetDir, task.WorkspaceStrategy, task.BaseCommitOrSnapshot, "复用已有任务工作区");
        }

        var inspection = InspectDirectoryReadOnly(project.RootPath);
        if (task.WorkspaceStrategy == WorkspaceStrategy.ReadOnlyReference)
        {
            Directory.CreateDirectory(targetDir);
            File.WriteAllText(Path.Combine(targetDir, "REFERENCE.json"),
                JsonSerializer.Serialize(new { project.ProjectId, project.RootPath, task.TaskId, inspection.HeadSha, ReadOnly = true }, new JsonSerializerOptions { WriteIndented = true }),
                Encoding.UTF8);
            return (targetDir, WorkspaceStrategy.ReadOnlyReference, inspection.HeadSha, "只读引用模式，未修改源仓库");
        }

        if (inspection.IsGitRepo && !inspection.IsDirty && !string.IsNullOrWhiteSpace(inspection.HeadSha) && task.WorkspaceStrategy == WorkspaceStrategy.GitWorktree)
        {
            var branchName = $"synapse/{safeProj}/{safeTask}";
            var baseRef = string.IsNullOrWhiteSpace(task.BaseCommitOrSnapshot) ? inspection.HeadSha : task.BaseCommitOrSnapshot;
            var res = RunGit(project.RootPath, "worktree", "add", "-b", branchName, targetDir, baseRef);
            if (res.ExitCode == 0)
            {
                return (targetDir, WorkspaceStrategy.GitWorktree, baseRef, $"已创建独立 Git worktree 分支 {branchName}");
            }
        }

        // Dirty Git repo or non-Git project: NEVER stash/commit/reset source! Create isolated snapshot with SHA-256 manifest.
        Directory.CreateDirectory(targetDir);
        var manifest = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var allowedFiles = ParseStringArray(task.ScopeFilesJson);

        if (allowedFiles.Count > 0)
        {
            foreach (var rel in allowedFiles)
            {
                if (string.IsNullOrWhiteSpace(rel) || rel.Contains('*')) continue;
                var srcFile = PathSecurity.NormalizeAndValidateUnderRoot(project.RootPath, rel);
                if (!File.Exists(srcFile)) continue;
                var dstFile = PathSecurity.NormalizeAndValidateUnderRoot(targetDir, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(dstFile)!);
                File.Copy(srcFile, dstFile, overwrite: false);
                manifest[rel] = PathSecurity.ComputeFileSha256(dstFile);
            }
        }
        else if (inspection.Exists)
        {
            // Safe bounded shallow copy of small top-level non-secret text files only (no .git, no node_modules, no bin/obj)
            CopySafeSnapshot(project.RootPath, targetDir, manifest, maxFiles: 120, maxFileBytes: 2 * 1024 * 1024);
        }

        var manifestJson = JsonSerializer.Serialize(new
        {
            project.ProjectId,
            task.TaskId,
            CreatedAtUtc = DateTimeOffset.UtcNow,
            SourceWasDirty = inspection.IsDirty,
            SourceHeadSha = inspection.HeadSha,
            Note = inspection.IsDirty
                ? "源项目存在未提交改动，已创建隔离快照；不可直接自动合并，请由主 AI/人类审查 patch。"
                : "非 Git 或受控副本隔离工作区。",
            Files = manifest
        }, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(Path.Combine(targetDir, ".synapse-snapshot.json"), manifestJson, Encoding.UTF8);
        var manifestHash = PathSecurity.ComputeTextSha256(manifestJson);
        return (targetDir, WorkspaceStrategy.IsolatedSnapshot, manifestHash,
            inspection.IsDirty ? "源仓库 dirty，已创建隔离快照（未改动源仓库）" : "已创建隔离快照副本");
    }

    public static bool HasFileScopeConflict(string scopeJsonA, string scopeJsonB)
    {
        var a = ParseStringArray(scopeJsonA);
        var b = ParseStringArray(scopeJsonB);
        if (a.Count == 0 || b.Count == 0) return false;

        foreach (var pa in a)
        {
            var na = NormalizeScopePattern(pa);
            foreach (var pb in b)
            {
                var nb = NormalizeScopePattern(pb);
                if (string.Equals(na, nb, StringComparison.OrdinalIgnoreCase)) return true;
                if (na == "*" || nb == "*") return true;
                if (na.EndsWith('/') && nb.StartsWith(na, StringComparison.OrdinalIgnoreCase)) return true;
                if (nb.EndsWith('/') && na.StartsWith(nb, StringComparison.OrdinalIgnoreCase)) return true;
            }
        }
        return false;
    }

    public void ExportProjectKnowledgeMarkdown(ProjectRecord project, string managedDataRoot, IReadOnlyList<KnowledgeEntry> entries)
    {
        var projDir = PathSecurity.SafeJoin(managedDataRoot, "projects", PathSecurity.SanitizeIdentifier(project.ProjectId), "knowledge");
        Directory.CreateDirectory(projDir);

        WriteCategory(projDir, "CONTEXT.md", "项目上下文与不变量", entries.Where(e => e.Category.Equals("context", StringComparison.OrdinalIgnoreCase)).ToList());
        WriteCategory(projDir, "DECISIONS.md", "已记录技术决策", entries.Where(e => e.Category.Equals("decision", StringComparison.OrdinalIgnoreCase)).ToList());
        WriteCategory(projDir, "EXPERIMENTS.md", "实验与失败尝试记录", entries.Where(e => e.Category.Equals("experiment", StringComparison.OrdinalIgnoreCase)).ToList());
    }

    private static void WriteCategory(string dir, string fileName, string heading, List<KnowledgeEntry> items)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# {heading}");
        sb.AppendLine();
        sb.AppendLine($"> 由 Synapse 本地知识库导出（{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss}），仅记录明确来源，不混淆模型推断与事实。");
        sb.AppendLine();
        if (items.Count == 0)
        {
            sb.AppendLine("（暂无记录）");
        }
        else
        {
            foreach (var item in items)
            {
                sb.AppendLine($"## {item.Title}");
                sb.AppendLine($"- 来源：`{item.SourceRef}` | 记录者：`{item.RecordedBy}` | 时间：{item.CreatedAtUtc:yyyy-MM-dd HH:mm} UTC");
                sb.AppendLine();
                sb.AppendLine(item.Content);
                sb.AppendLine();
            }
        }
        File.WriteAllText(Path.Combine(dir, fileName), sb.ToString(), Encoding.UTF8);
    }

    private static void CopySafeSnapshot(string srcRoot, string dstRoot, Dictionary<string, string> manifest, int maxFiles, long maxFileBytes)
    {
        var ignoredDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".git", "node_modules", "bin", "obj", ".vs", "dist", "release", "TestResults" };
        var stack = new Stack<string>();
        stack.Push(srcRoot);
        int count = 0;

        while (stack.Count > 0 && count < maxFiles)
        {
            var dir = stack.Pop();
            foreach (var sub in Directory.EnumerateDirectories(dir))
            {
                var name = Path.GetFileName(sub);
                if (ignoredDirs.Contains(name)) continue;
                var di = new DirectoryInfo(sub);
                if (di.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                stack.Push(sub);
            }
            foreach (var file in Directory.EnumerateFiles(dir))
            {
                if (count >= maxFiles) break;
                var fi = new FileInfo(file);
                if (fi.Length > maxFileBytes) continue;
                if (fi.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                var name = fi.Name;
                if (name.Equals(".env", StringComparison.OrdinalIgnoreCase) || name.StartsWith(".env.", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".pem", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".key", StringComparison.OrdinalIgnoreCase))
                    continue;
                var rel = Path.GetRelativePath(srcRoot, file);
                var dst = PathSecurity.NormalizeAndValidateUnderRoot(dstRoot, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
                File.Copy(file, dst, overwrite: false);
                manifest[rel.Replace('\\', '/')] = PathSecurity.ComputeFileSha256(dst);
                count++;
            }
        }
    }

    private static string NormalizeScopePattern(string raw)
    {
        var s = raw.Trim().Replace('\\', '/');
        while (s.StartsWith("./", StringComparison.Ordinal)) s = s[2..];
        if (s.EndsWith("/*", StringComparison.Ordinal)) s = s[..^1];
        if (s.EndsWith("/**", StringComparison.Ordinal)) s = s[..^2];
        return s;
    }

    public static List<string> ParseStringArray(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try { return JsonSerializer.Deserialize<List<string>>(json) ?? []; }
        catch { return []; }
    }

    private static (int ExitCode, string Stdout, string Stderr) RunGit(string workingDir, params string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo("git")
            {
                WorkingDirectory = workingDir,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var proc = Process.Start(psi);
            if (proc is null) return (-1, "", "无法启动 git 进程");
            var stdout = proc.StandardOutput.ReadToEnd();
            var stderr = proc.StandardError.ReadToEnd();
            if (!proc.WaitForExit(10000))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return (-2, stdout, "git 命令超时");
            }
            return (proc.ExitCode, stdout, stderr);
        }
        catch (Exception ex)
        {
            return (-1, "", ex.Message);
        }
    }
}
