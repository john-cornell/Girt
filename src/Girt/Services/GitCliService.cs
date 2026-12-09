using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Girt.Models;

namespace Girt.Services
{
    public class GitCliService : IGitService
    {
        private const char RecordSeparator = '\x1e';
        private const char FieldSeparator = '\x1f';

        // Fetch the whole file as context so the diff viewer can collapse/expand unchanged
        // sections client-side instead of re-running git for every expand.
        private const int FullDiffContextLines = 100000;

        public async Task<string?> GetRepositoryRootAsync(string directoryPath)
        {
            if (string.IsNullOrWhiteSpace(directoryPath) || !Directory.Exists(directoryPath))
            {
                return null;
            }

            var (success, output, _) = await RunGitCommandAsync(directoryPath, "rev-parse --show-toplevel").ConfigureAwait(false);
            if (success && !string.IsNullOrWhiteSpace(output))
            {
                var trimmed = output.Trim().Replace('/', Path.DirectorySeparatorChar);
                return Directory.Exists(trimmed) ? trimmed : directoryPath;
            }

            return null;
        }

        public async Task<string?> GetCurrentBranchAsync(string repoPath)
        {
            var (success, output, _) = await RunGitCommandAsync(repoPath, "rev-parse --abbrev-ref HEAD").ConfigureAwait(false);
            if (success && !string.IsNullOrWhiteSpace(output))
            {
                var branch = output.Trim();
                return branch == "HEAD" ? "Detached HEAD" : branch;
            }
            return null;
        }

        // Large repos (tens of thousands of tracked files) make git's default full-tree stat
        // walk slow enough that re-running status on every file-watcher tick is visible as the
        // whole PC struggling. Both settings below are git's own built-in caches: the untracked
        // cache remembers which directories are clean so it skips re-scanning them, and
        // fsmonitor lets git ask the OS what changed instead of stat-ing every tracked file
        // itself. Neither is on by default and both are safe no-ops on small repos.
        //
        // Only fills in a setting that's entirely unset (at any scope) - an explicit
        // `core.fsmonitor false` anywhere is the user opting out, and is left alone. Note that
        // fsmonitor affects every tool using this repo and keeps a small background git daemon
        // running per repo, which is why an explicit opt-out has to win.
        public async Task EnsureFastStatusConfigAsync(string repoPath)
        {
            if (string.IsNullOrWhiteSpace(repoPath)) return;

            var (_, output, _) = await RunGitCommandAsync(repoPath, "config --get-regexp \"^core\\.(fsmonitor|untrackedcache)$\"").ConfigureAwait(false);
            var alreadySet = output
                .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.Split(' ', 2)[0].Trim().ToLowerInvariant())
                .ToHashSet();

            if (!alreadySet.Contains("core.fsmonitor"))
            {
                await SetGitConfigValueAsync(repoPath, "core.fsmonitor", "true", global: false).ConfigureAwait(false);
            }
            if (!alreadySet.Contains("core.untrackedcache"))
            {
                await SetGitConfigValueAsync(repoPath, "core.untrackedCache", "true", global: false).ConfigureAwait(false);
            }
        }

        // `show-ref --head` lists HEAD plus every ref (heads, remotes, tags, stash) with its
        // hash in one cheap call that reads ref files only, no history walk - i.e. everything
        // `git log --all` starts from. If this output is unchanged, the commit graph can't
        // have changed either. Empty on failure, which callers treat as "unknown, don't skip".
        public async Task<string> GetRefsFingerprintAsync(string repoPath)
        {
            var (success, output, _) = await RunGitCommandAsync(repoPath, "show-ref --head").ConfigureAwait(false);
            return success ? output.Trim() : string.Empty;
        }

        // Branch names HEAD has moved to/from, most recent first, read from the HEAD reflog's
        // "checkout: moving from A to B" entries. Names may include deleted branches or detached
        // commits - callers filter against the branches that currently exist.
        public async Task<IReadOnlyList<string>> GetRecentlyCheckedOutBranchesAsync(string repoPath)
        {
            var (success, output, _) = await RunGitCommandAsync(repoPath, "reflog show --format=%gs -n 2000 HEAD").ConfigureAwait(false);
            var names = new List<string>();
            if (!success) return names;

            const string prefix = "checkout: moving from ";
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var entry = line.TrimEnd('\r');
                if (!entry.StartsWith(prefix, StringComparison.Ordinal)) continue;
                var separator = entry.LastIndexOf(" to ", StringComparison.Ordinal);
                if (separator < prefix.Length) continue;

                var to = entry[(separator + 4)..];
                var from = entry[prefix.Length..separator];
                if (seen.Add(to)) names.Add(to);
                if (seen.Add(from)) names.Add(from);
            }
            return names;
        }

        // Asks git (one process) which of the given directory names its ignore rules would
        // exclude, by probing a made-up path under each - check-ignore matches patterns without
        // needing the path to exist. Lets the file watcher skip e.g. a gitignored NuGet
        // `packages/` folder while still watching a tracked JS-monorepo `packages/` folder.
        // Root-level rules only; a pattern that exists solely in a nested .gitignore isn't seen.
        // atRepoRoot probes "<name>/probe" instead of a nested path, which is the only way to
        // catch an anchored rule like "/.scratch/" - that one ignores the root folder only.
        public async Task<IReadOnlySet<string>> GetIgnoredDirectoryNamesAsync(string repoPath, IEnumerable<string> directoryNames, bool atRepoRoot = false)
        {
            const string probeRoot = "__girt_ignore_probe__";
            var prefix = atRepoRoot ? string.Empty : probeRoot + "/";
            var names = directoryNames.ToList();
            var args = string.Join(" ", names.Select(n => $"\"{prefix}{n}/probe\""));

            // Exit code 1 just means "nothing matched" - the output is still correct to parse.
            var (_, output, _) = await RunGitCommandAsync(repoPath, $"check-ignore {args}").ConfigureAwait(false);
            var ignored = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var line in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = line.Trim().Split('/');
                if (atRepoRoot && parts.Length == 2 && parts[1] == "probe") ignored.Add(parts[0]);
                else if (!atRepoRoot && parts.Length == 3 && parts[0] == probeRoot) ignored.Add(parts[1]);
            }
            return ignored;
        }

        public async Task<GitRepoStatus> GetRepoStatusAsync(string repoPath)
        {
            var status = new GitRepoStatus();
            if (string.IsNullOrWhiteSpace(repoPath)) return status;

            // Each of these is a separate git.exe process spawn, which has real wall-clock
            // overhead on top of whatever it actually computes - status and the upstream check
            // are independent, so run them concurrently rather than one after another.
            //
            // -uall on purpose, matching GetWorkingTreeChangesAsync: the pill's count is also
            // recomputed locally from the Working Changes file list (UpdateRepoStatusLocally),
            // which counts every untracked file individually - without -uall here an untracked
            // folder counts as 1 and the pill flips between two different numbers depending on
            // which path updated it last. With untrackedCache enabled the extra cost is small.
            var statusTask = RunGitCommandAsync(repoPath, "status --porcelain=v1 -uall");
            var upstreamTask = RunGitCommandAsync(repoPath, "rev-parse --abbrev-ref @{u}");
            await Task.WhenAll(statusTask, upstreamTask).ConfigureAwait(false);

            var (statusSuccess, statusOutput, _) = await statusTask.ConfigureAwait(false);
            if (statusSuccess && !string.IsNullOrWhiteSpace(statusOutput))
            {
                var lines = statusOutput.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                status.UncommittedCount = lines.Length;
            }

            var (upSuccess, upOutput, _) = await upstreamTask.ConfigureAwait(false);
            if (upSuccess && !string.IsNullOrWhiteSpace(upOutput) && !upOutput.Contains("fatal:"))
            {
                status.HasUpstream = true;
                status.UpstreamBranch = upOutput.Trim();

                // One process spawn instead of two: --left-right --count on the triple-dot range
                // gives "<only in @{u}>\t<only in HEAD>" - i.e. behind and ahead - together.
                var (aheadBehindSuccess, aheadBehindOutput, _) = await RunGitCommandAsync(repoPath, "rev-list --left-right --count @{u}...HEAD").ConfigureAwait(false);
                if (aheadBehindSuccess)
                {
                    var parts = aheadBehindOutput.Trim().Split('\t', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length == 2)
                    {
                        if (int.TryParse(parts[0], out var behind)) status.BehindCount = behind;
                        if (int.TryParse(parts[1], out var ahead)) status.AheadCount = ahead;
                    }
                }
            }

            return status;
        }

        public async Task<WorkingTreeChanges> GetWorkingTreeChangesAsync(string repoPath)
        {
            var result = new WorkingTreeChanges();
            if (string.IsNullOrWhiteSpace(repoPath)) return result;

            var (success, output, _) = await RunGitCommandAsync(repoPath, "status --porcelain=v1 -uall").ConfigureAwait(false);
            if (!success || string.IsNullOrWhiteSpace(output)) return result;

            var lines = output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (var line in lines)
            {
                if (line.Length < 3) continue;

                var indexCode = line[0];
                var workTreeCode = line[1];
                var rawPath = line.Substring(3).Trim();

                string path = rawPath;
                string? oldPath = null;

                if (rawPath.Contains(" -> "))
                {
                    var parts = rawPath.Split(new[] { " -> " }, StringSplitOptions.None);
                    oldPath = parts[0].Trim('"');
                    path = parts[1].Trim('"');
                }
                else
                {
                    path = rawPath.Trim('"');
                }

                // Staged change (index has M, A, D, R, C)
                if (indexCode != ' ' && indexCode != '?')
                {
                    var status = indexCode switch
                    {
                        'A' => FileStatusType.Added,
                        'D' => FileStatusType.Deleted,
                        'R' => FileStatusType.Renamed,
                        _ => FileStatusType.Modified
                    };

                    result.StagedFiles.Add(new GitWorkingFile
                    {
                        Path = path,
                        OldPath = oldPath,
                        IsStaged = true,
                        Status = status
                    });
                }

                // Unstaged change (work tree has M, D, or untracked ??)
                if (workTreeCode != ' ')
                {
                    var status = workTreeCode switch
                    {
                        '?' => FileStatusType.Untracked,
                        'D' => FileStatusType.Deleted,
                        _ => FileStatusType.Modified
                    };

                    result.UnstagedFiles.Add(new GitWorkingFile
                    {
                        Path = path,
                        OldPath = oldPath,
                        IsStaged = false,
                        Status = status
                    });
                }
            }

            return result;
        }

        public async Task<(bool Success, string Output)> StageFileAsync(string repoPath, string filePath)
        {
            var cleanPath = filePath.Replace("\"", "\\\"");
            var (success, output, error) = await RunGitCommandAsync(repoPath, $"add -- \"{cleanPath}\"").ConfigureAwait(false);
            return (success, (output + "\n" + error).Trim());
        }

        public async Task<(bool Success, string Output)> UnstageFileAsync(string repoPath, string filePath)
        {
            var cleanPath = filePath.Replace("\"", "\\\"");
            var (success, output, error) = await RunGitCommandAsync(repoPath, $"restore --staged -- \"{cleanPath}\"").ConfigureAwait(false);
            return (success, (output + "\n" + error).Trim());
        }

        public async Task<(bool Success, string Output)> StageAllAsync(string repoPath)
        {
            var (success, output, error) = await RunGitCommandAsync(repoPath, "add -A").ConfigureAwait(false);
            return (success, (output + "\n" + error).Trim());
        }

        public async Task<(bool Success, string Output)> UnstageAllAsync(string repoPath)
        {
            var (success, output, error) = await RunGitCommandAsync(repoPath, "restore --staged .").ConfigureAwait(false);
            return (success, (output + "\n" + error).Trim());
        }

        // One git call for the whole batch, not one per file - running restore per file let the
        // UI's diff refresh (git diff, which grabs index.lock to refresh stat info) land between
        // them, so every restore after the first died on "index.lock: File exists".
        // Untracked files have nothing to restore, they just get deleted.
        public async Task<(bool Success, string Output)> DiscardChangesAsync(string repoPath, IReadOnlyList<string> trackedPaths, IReadOnlyList<string> untrackedPaths)
        {
            var errors = new List<string>();

            foreach (var path in untrackedPaths)
            {
                try
                {
                    File.Delete(Path.Combine(repoPath, path));
                }
                catch (Exception ex)
                {
                    errors.Add($"{path}: {ex.Message}");
                }
            }

            if (trackedPaths.Count > 0)
            {
                // Paths go in a file rather than on the command line, a big selection can blow
                // past the Windows command line length limit
                var pathspecFile = Path.Combine(Path.GetTempPath(), $"girt_discard_{Guid.NewGuid():N}.txt");
                try
                {
                    await File.WriteAllTextAsync(pathspecFile, string.Join('\0', trackedPaths), new UTF8Encoding(false)).ConfigureAwait(false);
                    var (success, output, error) = await RunGitCommandAsync(repoPath, $"--literal-pathspecs restore --pathspec-from-file=\"{pathspecFile}\" --pathspec-file-nul").ConfigureAwait(false);
                    if (!success)
                    {
                        errors.Add((output + "\n" + error).Trim());
                    }
                }
                finally
                {
                    if (File.Exists(pathspecFile))
                    {
                        File.Delete(pathspecFile);
                    }
                }
            }

            return errors.Count == 0 ? (true, "") : (false, string.Join("\n", errors));
        }

        public async Task<(bool Success, string Output)> CommitAsync(string repoPath, string message)
        {
            var tempMsgFile = Path.Combine(Path.GetTempPath(), $"girt_commit_{Guid.NewGuid():N}.txt");
            try
            {
                await File.WriteAllTextAsync(tempMsgFile, message, Encoding.UTF8).ConfigureAwait(false);
                var (success, output, error) = await RunGitCommandAsync(repoPath, $"commit -F \"{tempMsgFile}\"").ConfigureAwait(false);
                return (success, (output + "\n" + error).Trim());
            }
            finally
            {
                if (File.Exists(tempMsgFile))
                {
                    File.Delete(tempMsgFile);
                }
            }
        }

        public async Task<string> GetWorkingTreeFileDiffAsync(string repoPath, string filePath, bool isStaged, bool ignoreWhitespace = false)
        {
            var cleanPath = filePath.Replace("\"", "\\\"");
            var wsFlag = ignoreWhitespace ? " -w" : "";
            if (isStaged)
            {
                var (success, output, _) = await RunGitCommandAsync(repoPath, $"diff --unified={FullDiffContextLines}{wsFlag} --cached -- \"{cleanPath}\"").ConfigureAwait(false);
                return success ? output : "";
            }
            else
            {
                var (success, output, _) = await RunGitCommandAsync(repoPath, $"diff --unified={FullDiffContextLines}{wsFlag} -- \"{cleanPath}\"").ConfigureAwait(false);
                if (success && !string.IsNullOrWhiteSpace(output))
                {
                    return output;
                }

                // If untracked file, format it as a new file diff
                var fullPath = Path.Combine(repoPath, filePath);
                if (File.Exists(fullPath))
                {
                    try
                    {
                        var content = await File.ReadAllTextAsync(fullPath).ConfigureAwait(false);
                        var sb = new StringBuilder();
                        sb.AppendLine($"diff --git a/{filePath} b/{filePath}");
                        sb.AppendLine("new file mode 100644");
                        sb.AppendLine("--- /dev/null");
                        sb.AppendLine($"+++ b/{filePath}");
                        
                        var lines = content.Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.None);
                        sb.AppendLine($"@@ -0,0 +1,{lines.Length} @@");
                        foreach (var l in lines)
                        {
                            sb.AppendLine("+" + l);
                        }
                        return sb.ToString();
                    }
                    catch { }
                }

                return "";
            }
        }

        // Writes pre-computed content straight to a working-tree file - used for line-level
        // revert (see WorkingChangesViewModel.RevertSelectedLinesAsync), where the exact
        // replacement content is already worked out by reconstructing the diff with just the
        // selected lines reverted. Not a git operation at all, just a plain file write.
        public async Task<(bool Success, string Output)> WriteWorkingTreeFileAsync(string repoPath, string filePath, string content)
        {
            try
            {
                var fullPath = Path.Combine(repoPath, filePath);
                await File.WriteAllTextAsync(fullPath, content).ConfigureAwait(false);
                return (true, "File updated");
            }
            catch (Exception ex)
            {
                return (false, ex.Message);
            }
        }

        public async Task<(bool Success, string Output)> PushAsync(string repoPath)
        {
            var (success, output, error) = await RunGitCommandAsync(repoPath, "push").ConfigureAwait(false);
            return (success, (output + "\n" + error).Trim());
        }

        public async Task<(bool Success, string Output)> PushSetUpstreamAsync(string repoPath, string branchName)
        {
            var cleanBranch = branchName.Replace("\"", "\\\"");
            var (success, output, error) = await RunGitCommandAsync(repoPath, $"push --set-upstream origin \"{cleanBranch}\"").ConfigureAwait(false);
            return (success, (output + "\n" + error).Trim());
        }

        // For the "upstream branch name doesn't match your current branch" case - pushes HEAD to
        // the differently-named branch that's actually configured as upstream (git's own
        // suggested "git push origin HEAD:<name>" recovery), rather than the branch adopting a
        // same-named remote branch (that's PushSetUpstreamAsync's job instead).
        public async Task<(bool Success, string Output)> PushToUpstreamBranchAsync(string repoPath, string upstreamBranchName)
        {
            var cleanBranch = upstreamBranchName.Replace("\"", "\\\"");
            var (success, output, error) = await RunGitCommandAsync(repoPath, $"push origin HEAD:\"{cleanBranch}\"").ConfigureAwait(false);
            return (success, (output + "\n" + error).Trim());
        }

        public async Task<(bool Success, string Output)> PullAsync(string repoPath, bool rebase = false)
        {
            var args = rebase ? "pull --rebase" : "pull";
            var (success, output, error) = await RunGitCommandAsync(repoPath, args).ConfigureAwait(false);
            return (success, (output + "\n" + error).Trim());
        }

        public async Task<(bool Success, string Output)> FetchAllAsync(string repoPath)
        {
            var (success, output, error) = await RunGitCommandAsync(repoPath, "fetch --all --prune").ConfigureAwait(false);
            return (success, (output + "\n" + error).Trim());
        }

        public async Task<string?> GetMergeBaseAsync(string repoPath, string ref1, string ref2)
        {
            var (success, output, _) = await RunGitCommandAsync(repoPath, $"merge-base \"{ref1}\" \"{ref2}\"").ConfigureAwait(false);
            if (success && !string.IsNullOrWhiteSpace(output))
            {
                return output.Trim();
            }
            return null;
        }

        public async Task<(bool Success, string Output)> AddToGitIgnoreAsync(string repoPath, string filePath, GitIgnoreTarget target = GitIgnoreTarget.File)
        {
            if (string.IsNullOrWhiteSpace(repoPath) || string.IsNullOrWhiteSpace(filePath))
            {
                return (false, "Invalid repository or file path.");
            }

            try
            {
                var gitIgnorePath = Path.Combine(repoPath, ".gitignore");
                var pattern = filePath.Replace('\\', '/');

                if (target == GitIgnoreTarget.Extension)
                {
                    var ext = Path.GetExtension(filePath);
                    if (!string.IsNullOrEmpty(ext))
                    {
                        pattern = $"*{ext}";
                    }
                }
                else if (target == GitIgnoreTarget.Folder)
                {
                    // filePath is already the exact folder the caller picked (see
                    // GitWorkingFile.AncestorFolders) - just normalize the trailing slash.
                    pattern = $"{pattern.TrimEnd('/')}/";
                }

                var existing = File.Exists(gitIgnorePath)
                    ? (await File.ReadAllLinesAsync(gitIgnorePath).ConfigureAwait(false)).Select(l => l.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase)
                    : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                if (!existing.Contains(pattern))
                {
                    var prefix = (File.Exists(gitIgnorePath) && new FileInfo(gitIgnorePath).Length > 0 && !File.ReadAllText(gitIgnorePath).EndsWith('\n'))
                        ? "\n"
                        : "";
                    await File.AppendAllTextAsync(gitIgnorePath, $"{prefix}{pattern}\n", Encoding.UTF8).ConfigureAwait(false);
                }

                // Also unstage cached tracking - recursively for a folder, since it may
                // contain many already-tracked files that would now match the new rule.
                var rmArgs = target == GitIgnoreTarget.Folder
                    ? $"rm -r --cached -- \"{filePath.Replace("\"", "\\\"")}\""
                    : $"rm --cached -- \"{filePath.Replace("\"", "\\\"")}\"";
                await RunGitCommandAsync(repoPath, rmArgs).ConfigureAwait(false);

                return (true, $"Added '{pattern}' to .gitignore");
            }
            catch (Exception ex)
            {
                return (false, ex.Message);
            }
        }

        public async Task<(bool Success, string Output)> StashStagedAsync(string repoPath, string? message = null)
        {
            var msgArg = string.IsNullOrWhiteSpace(message) ? "" : $" -m \"{message.Replace("\"", "\\\"")}\"";
            var (success, output, error) = await RunGitCommandAsync(repoPath, $"stash push --staged{msgArg}").ConfigureAwait(false);
            if (!success)
            {
                // Fallback for git versions that don't support --staged
                (success, output, error) = await RunGitCommandAsync(repoPath, $"stash push -k{msgArg}").ConfigureAwait(false);
            }
            return (success, success ? (string.IsNullOrEmpty(output) ? "Stashed staged changes" : output.Trim()) : error);
        }

        public async Task<(bool Success, string Output)> StashPopAsync(string repoPath)
        {
            var (success, output, error) = await RunGitCommandAsync(repoPath, "stash pop").ConfigureAwait(false);
            return (success, success ? (string.IsNullOrEmpty(output) ? "Popped top stash" : output.Trim()) : error);
        }

        public async Task<(bool Success, string Output)> StashApplyAsync(string repoPath)
        {
            var (success, output, error) = await RunGitCommandAsync(repoPath, "stash apply").ConfigureAwait(false);
            return (success, success ? (string.IsNullOrEmpty(output) ? "Applied top stash" : output.Trim()) : error);
        }

        public async Task<int> GetStashCountAsync(string repoPath)
        {
            var (success, output, _) = await RunGitCommandAsync(repoPath, "stash list").ConfigureAwait(false);
            if (!success || string.IsNullOrWhiteSpace(output)) return 0;
            return output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).Length;
        }

        public async Task<string?> GetGitConfigValueAsync(string repoPath, string key, bool global)
        {
            var scope = global ? "--global" : "--local";
            var (success, output, _) = await RunGitCommandAsync(repoPath, $"config {scope} --get {key}").ConfigureAwait(false);
            return success && !string.IsNullOrWhiteSpace(output) ? output.Trim() : null;
        }

        public async Task<(bool Success, string Output)> SetGitConfigValueAsync(string repoPath, string key, string value, bool global)
        {
            var scope = global ? "--global" : "--local";
            var (success, output, error) = await RunGitCommandAsync(repoPath, $"config {scope} {key} \"{value.Replace("\"", "\\\"")}\"").ConfigureAwait(false);
            return (success, (output + error).Trim());
        }

        public async Task<(bool Success, string Output)> UnsetLocalGitConfigValueAsync(string repoPath, string key)
        {
            var (success, output, error) = await RunGitCommandAsync(repoPath, $"config --local --unset {key}").ConfigureAwait(false);
            return (success, (output + error).Trim());
        }

        public async Task<string?> GetTopStashDescriptionAsync(string repoPath)
        {
            var (success, output, _) = await RunGitCommandAsync(repoPath, "stash list -1").ConfigureAwait(false);
            if (!success || string.IsNullOrWhiteSpace(output)) return null;
            var firstLine = output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            return firstLine?.Trim();
        }

        public async Task<(bool Success, string Output)> RevertCommitAsync(string repoPath, string commitHash)
        {
            var (success, output, error) = await RunGitCommandAsync(repoPath, $"revert --no-edit \"{commitHash}\"").ConfigureAwait(false);
            var combined = (output + "\n" + error).Trim();
            return (success, combined);
        }

        public async Task<(bool Success, string Output)> CherryPickCommitAsync(string repoPath, string commitHash)
        {
            // --no-commit applies the change to the working tree/index without committing it -
            // cherry-picked changes land as a local, reviewable, editable change first, the same
            // as any other change the user makes, rather than a commit appearing out of nowhere
            // that's immediately "ready to push" before anyone chose to commit it.
            var (success, output, error) = await RunGitCommandAsync(repoPath, $"cherry-pick --no-commit \"{commitHash}\"").ConfigureAwait(false);
            var combined = (output + "\n" + error).Trim();
            return (success, combined);
        }

        public async Task<(bool Success, string Output)> MergeAsync(string repoPath, string targetRef, bool squash = false, bool noFf = false)
        {
            var flags = "";
            if (squash) flags += " --squash";
            if (noFf) flags += " --no-ff";
            var (success, output, error) = await RunGitCommandAsync(repoPath, $"merge{flags} \"{targetRef}\"").ConfigureAwait(false);
            var combined = (output + "\n" + error).Trim();
            return (success, combined);
        }

        public async Task<(bool Success, string Output)> RebaseAsync(string repoPath, string targetRef)
        {
            var (success, output, error) = await RunGitCommandAsync(repoPath, $"rebase \"{targetRef}\"").ConfigureAwait(false);
            var combined = (output + "\n" + error).Trim();
            return (success, combined);
        }

        // Three-dot range: diff against the merge-base of the two refs, i.e. exactly the file
        // changes a merge of toRef into fromRef would introduce - not a plain two-dot diff,
        // which would also include fromRef's own commits not yet in toRef.
        public async Task<IReadOnlyList<GitFileDiff>> GetDiffStatBetweenAsync(string repoPath, string fromRef, string toRef)
        {
            var (success, output, _) = await RunGitCommandAsync(repoPath, $"diff --numstat \"{fromRef}...{toRef}\"").ConfigureAwait(false);
            return success ? ParseNumstatOutput(output) : new List<GitFileDiff>();
        }

        public async Task<IReadOnlyList<MergeConflictFile>> GetConflictedFilesAsync(string repoPath)
        {
            var conflicts = new List<MergeConflictFile>();
            // Conflicts are always tracked-file states (UU/AA/DD/AU/UA/DU/UD) - they never show
            // up as untracked "??" lines, so -uall's expensive per-file untracked recursion buys
            // nothing here and can be dropped for the same reason as GetRepoStatusAsync.
            var (success, output, _) = await RunGitCommandAsync(repoPath, "status --porcelain=v1").ConfigureAwait(false);
            if (!success || string.IsNullOrWhiteSpace(output)) return conflicts;

            var lines = output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (var line in lines)
            {
                if (line.Length < 3) continue;

                // Porcelain v1 marks every unmerged path with one of these XY combinations -
                // anything else (staged/unstaged M, A, D, ??, etc) is a normal, non-conflicted
                // change and should be left alone here.
                MergeConflictType? conflictType = (line[0], line[1]) switch
                {
                    ('U', 'U') => MergeConflictType.BothModified,
                    ('A', 'A') => MergeConflictType.BothAdded,
                    ('D', 'D') => MergeConflictType.BothDeleted,
                    ('A', 'U') => MergeConflictType.AddedByUs,
                    ('U', 'A') => MergeConflictType.AddedByThem,
                    ('D', 'U') => MergeConflictType.DeletedByUs,
                    ('U', 'D') => MergeConflictType.DeletedByThem,
                    _ => null
                };

                if (conflictType == null) continue;

                conflicts.Add(new MergeConflictFile
                {
                    Path = line.Substring(3).Trim().Trim('"'),
                    ConflictType = conflictType.Value
                });
            }

            return conflicts;
        }

        // A conflicted path has up to three index stages: 1=common ancestor, 2=ours, 3=theirs.
        // Runs git's own 3-way merge on them so the editor gets git's auto-merged lines plus
        // the conflict regions, in a marker format that doesn't depend on the user's
        // merge.conflictStyle. --marker-size makes the markers long enough that a "=======" line
        // in the file itself (a markdown underline, say) can't be mistaken for one. A missing
        // stage (added on one side only) is treated as empty.
        public async Task<ConflictMergeResult> GetConflictMergeAsync(string repoPath, string filePath, bool mineIsTheirsStage)
        {
            var cleanPath = filePath.Replace("\"", "\\\"");
            var baseBytes = await ReadIndexStageAsync(repoPath, 1, cleanPath).ConfigureAwait(false);
            var oursBytes = await ReadIndexStageAsync(repoPath, 2, cleanPath).ConfigureAwait(false);
            var theirsBytes = await ReadIndexStageAsync(repoPath, 3, cleanPath).ConfigureAwait(false);
            var mineBytes = mineIsTheirsStage ? theirsBytes : oursBytes;
            var otherBytes = mineIsTheirsStage ? oursBytes : theirsBytes;

            if (LooksBinary(baseBytes) || LooksBinary(mineBytes) || LooksBinary(otherBytes))
            {
                return new ConflictMergeResult { IsBinary = true };
            }

            var tempDir = Path.Combine(Path.GetTempPath(), $"girt_conflict_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            try
            {
                await File.WriteAllBytesAsync(Path.Combine(tempDir, "mine"), mineBytes).ConfigureAwait(false);
                await File.WriteAllBytesAsync(Path.Combine(tempDir, "base"), baseBytes).ConfigureAwait(false);
                await File.WriteAllBytesAsync(Path.Combine(tempDir, "theirs"), otherBytes).ConfigureAwait(false);

                // Exit code is the number of conflicts, so non-zero is normal. 255 is an error.
                var (exitCode, merged, error) = await RunGitForBytesAsync(tempDir,
                    $"merge-file -p --diff3 --marker-size={ConflictDocument.MarkerSize} -L mine -L base -L theirs -- mine base theirs").ConfigureAwait(false);
                return exitCode is >= 0 and < 255
                    ? new ConflictMergeResult { Merged = merged }
                    : new ConflictMergeResult { Error = string.IsNullOrWhiteSpace(error) ? $"git merge-file failed ({exitCode})" : error.Trim() };
            }
            finally
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { /* best effort cleanup */ }
            }
        }

        private static async Task<byte[]> ReadIndexStageAsync(string repoPath, int stage, string cleanPath)
        {
            var (exitCode, bytes, _) = await RunGitForBytesAsync(repoPath, $"cat-file blob \":{stage}:{cleanPath}\"").ConfigureAwait(false);
            return exitCode == 0 ? bytes : Array.Empty<byte>();
        }

        // Same rule git uses: a NUL byte in the first 8000 bytes means binary.
        private static bool LooksBinary(byte[] bytes) =>
            Array.IndexOf(bytes, (byte)0, 0, Math.Min(bytes.Length, 8000)) >= 0;

        // Resolves the whole file with one side's version and stages it.
        public async Task<(bool Success, string Output)> CheckoutConflictSideAsync(string repoPath, string filePath, bool oursStage)
        {
            var cleanPath = filePath.Replace("\"", "\\\"");
            var side = oursStage ? "--ours" : "--theirs";
            var (success, output, error) = await RunGitCommandAsync(repoPath, $"checkout {side} -- \"{cleanPath}\"").ConfigureAwait(false);
            if (!success) return (false, (output + "\n" + error).Trim());
            return await StageFileAsync(repoPath, filePath).ConfigureAwait(false);
        }

        // Resolves a delete/modify conflict by deleting the file.
        public async Task<(bool Success, string Output)> RemoveConflictedFileAsync(string repoPath, string filePath)
        {
            var cleanPath = filePath.Replace("\"", "\\\"");
            var (success, output, error) = await RunGitCommandAsync(repoPath, $"rm -q -- \"{cleanPath}\"").ConfigureAwait(false);
            return (success, (output + "\n" + error).Trim());
        }

        public async Task<(bool Success, string Output)> WriteWorkingTreeFileBytesAsync(string repoPath, string filePath, byte[] content)
        {
            try
            {
                await File.WriteAllBytesAsync(Path.Combine(repoPath, filePath), content).ConfigureAwait(false);
                return (true, "File updated");
            }
            catch (Exception ex)
            {
                return (false, ex.Message);
            }
        }

        // Delegates to whatever the user has configured as `merge.tool` (kdiff3, meld,
        // p4merge, vscode, ...) instead of Girt trying to know each tool's own CLI argument
        // syntax - git already knows how to launch the configured tool with correct
        // base/local/remote/merged file wiring for a real 3-way merge session, and writes the
        // result straight back to the real working-tree file. `--no-prompt` skips the
        // "Hit return to start merge resolution tool" console prompt, which a GUI app spawning
        // this with no attached console has no way to answer.
        //
        // `--no-backup` used to be here too, to stop git leaving a `<file>.orig` copy behind on
        // success - but git 2.44+'s C-builtin `mergetool` (replacing the old Perl script) simply
        // doesn't have that flag, and rejects it with a generic "usage: git mergetool ..."
        // message that reads exactly like "no merge tool configured" (see the ConfirmConfigureKDiff3Action
        // gate in MainViewModel) even when merge.tool IS correctly set - every single "Open In
        // Merge Tool" click failed this way, regardless of configuration. `-c mergetool.keepBackup=false`
        // (a one-off config override, not a mergetool CLI flag) achieves the same "no .orig
        // file" result and works on both old and new git.
        public async Task<(bool Success, string Output)> LaunchMergeToolAsync(string repoPath, string filePath)
        {
            var cleanPath = filePath.Replace("\"", "\\\"");
            var (success, output, error) = await RunGitCommandAsync(repoPath, $"-c mergetool.keepBackup=false mergetool --no-prompt -- \"{cleanPath}\"").ConfigureAwait(false);
            return (success, (output + "\n" + error).Trim());
        }

        // One-click recovery for the single most common "why won't Open In Merge Tool work"
        // case - kdiff3 being installed but merge.tool never having been set, so git has no
        // idea to use it (installing kdiff3 alone doesn't register it with git, and a from-
        // installer kdiff3 is frequently not on PATH either, which is why git's own PATH-based
        // fallback lookup for it can still fail). Checks the two standard Windows install
        // locations only - if the user has it somewhere custom, they can set
        // mergetool.kdiff3.path themselves.
        public async Task<(bool Success, string Output)> ConfigureKDiff3AsMergeToolAsync(string repoPath)
        {
            string[] candidatePaths =
            {
                @"C:\Program Files\KDiff3\kdiff3.exe",
                @"C:\Program Files (x86)\KDiff3\kdiff3.exe"
            };

            var kdiff3Path = candidatePaths.FirstOrDefault(File.Exists);
            if (kdiff3Path == null)
            {
                return (false, "kdiff3.exe was not found in the standard install locations (Program Files\\KDiff3). Install KDiff3, or configure a different tool yourself with 'git config --global merge.tool <name>'.");
            }

            await SetGitConfigValueAsync(repoPath, "merge.tool", "kdiff3", global: true).ConfigureAwait(false);
            await SetGitConfigValueAsync(repoPath, "mergetool.kdiff3.path", kdiff3Path.Replace('\\', '/'), global: true).ConfigureAwait(false);
            return (true, $"Configured merge.tool = kdiff3 ({kdiff3Path})");
        }

        public async Task<(bool Success, string Output)> AbortMergeAsync(string repoPath)
        {
            var (success, output, error) = await RunGitCommandAsync(repoPath, "merge --abort").ConfigureAwait(false);
            return (success, (output + "\n" + error).Trim());
        }

        // Commits with the pre-populated merge message once every conflict has been staged -
        // the counterpart to AbortMergeAsync for finishing a conflicted merge in place.
        public async Task<(bool Success, string Output)> ContinueMergeAsync(string repoPath)
        {
            var (success, output, error) = await RunGitCommandAsync(repoPath, "commit --no-edit").ConfigureAwait(false);
            return (success, (output + "\n" + error).Trim());
        }

        // A `git pull --rebase` that conflicts leaves the repo mid-rebase, not mid-merge -
        // `git merge --abort`/`commit --no-edit` don't apply there, hence these separate
        // rebase-specific counterparts alongside AbortMergeAsync/ContinueMergeAsync.
        public async Task<(bool Success, string Output)> AbortRebaseAsync(string repoPath)
        {
            var (success, output, error) = await RunGitCommandAsync(repoPath, "rebase --abort").ConfigureAwait(false);
            return (success, (output + "\n" + error).Trim());
        }

        public async Task<(bool Success, string Output)> ContinueRebaseAsync(string repoPath)
        {
            var (success, output, error) = await RunGitCommandAsync(repoPath, "rebase --continue").ConfigureAwait(false);
            return (success, (output + "\n" + error).Trim());
        }

        // --force-with-lease refuses to overwrite the remote branch if it has moved since our
        // last fetch of it (someone else pushed) - unlike a plain --force, which overwrites
        // unconditionally regardless of what's actually sitting on the remote.
        public async Task<(bool Success, string Output)> ForcePushWithLeaseAsync(string repoPath)
        {
            var (success, output, error) = await RunGitCommandAsync(repoPath, "push --force-with-lease").ConfigureAwait(false);
            return (success, (output + "\n" + error).Trim());
        }

        // -u so untracked files go along too, otherwise a merge that adds the same path would
        // refuse to run. StashHash is null when there was nothing to save.
        public async Task<(bool Success, string? StashHash, string Output)> StashPushAllAsync(string repoPath, string message)
        {
            var (success, output, error) = await RunGitCommandAsync(repoPath, $"stash push -u -m \"{message.Replace("\"", "\\\"")}\"").ConfigureAwait(false);
            var combined = (output + "\n" + error).Trim();
            if (!success) return (false, null, combined);
            if (combined.Contains("No local changes to save")) return (true, null, combined);

            var (hashOk, hash, hashError) = await RunGitCommandAsync(repoPath, "rev-parse stash@{0}").ConfigureAwait(false);
            return hashOk ? (true, hash.Trim(), combined) : (false, null, hashError.Trim());
        }

        public async Task<IReadOnlyList<GitStashEntry>> GetStashesAsync(string repoPath)
        {
            var (success, output, _) = await RunGitCommandAsync(repoPath, "stash list --format=%gd%x1f%H%x1f%gs").ConfigureAwait(false);
            var stashes = new List<GitStashEntry>();
            if (!success) return stashes;

            foreach (var line in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = line.Split(FieldSeparator);
                if (parts.Length < 3) continue;
                stashes.Add(new GitStashEntry { Ref = parts[0], Hash = parts[1], Message = parts[2] });
            }
            return stashes;
        }

        // Pops by hash, not stash@{0}, so a stash made by anything else in the meantime can't
        // get popped by mistake. --index puts staged changes back as staged. git refuses that
        // when the index can't take it, and then a plain pop still gets the changes back.
        public async Task<(bool Success, string Output)> StashPopByHashAsync(string repoPath, string stashHash)
        {
            var stashRef = await FindStashRefAsync(repoPath, stashHash).ConfigureAwait(false);
            if (stashRef == null) return (false, $"Stash {stashHash[..Math.Min(8, stashHash.Length)]} no longer exists.");

            var (success, output, error) = await RunGitCommandAsync(repoPath, $"stash pop --index {stashRef}").ConfigureAwait(false);
            var combined = (output + "\n" + error).Trim();
            if (success || !combined.Contains("without --index")) return (success, combined);

            (success, output, error) = await RunGitCommandAsync(repoPath, $"stash pop {stashRef}").ConfigureAwait(false);
            return (success, (output + "\n" + error).Trim());
        }

        public async Task<(bool Success, string Output)> DropStashByHashAsync(string repoPath, string stashHash)
        {
            var stashRef = await FindStashRefAsync(repoPath, stashHash).ConfigureAwait(false);
            if (stashRef == null) return (true, "Stash already gone.");

            var (success, output, error) = await RunGitCommandAsync(repoPath, $"stash drop {stashRef}").ConfigureAwait(false);
            return (success, (output + "\n" + error).Trim());
        }

        private async Task<string?> FindStashRefAsync(string repoPath, string stashHash)
        {
            var stashes = await GetStashesAsync(repoPath).ConfigureAwait(false);
            return stashes.FirstOrDefault(s => s.Hash.Equals(stashHash, StringComparison.OrdinalIgnoreCase))?.Ref;
        }

        // A conflicted stash pop leaves the stash in the list, so putting the files back to HEAD
        // loses nothing. --merge keeps any working changes that weren't part of the pop.
        public async Task<(bool Success, string Output)> AbortStashPopAsync(string repoPath)
        {
            var (success, output, error) = await RunGitCommandAsync(repoPath, "reset --merge").ConfigureAwait(false);
            return (success, (output + "\n" + error).Trim());
        }

        // Updates a local branch from its upstream without checking it out. fetch only ever
        // fast-forwards a <src>:<dst> refspec, so a branch with its own unpushed commits gets
        // rejected rather than rewritten.
        public async Task<(FastForwardResult Result, string Output)> FastForwardBranchFromUpstreamAsync(string repoPath, string branchName)
        {
            var cleanBranch = branchName.Replace("\"", "\\\"");
            var (_, remoteOut, _) = await RunGitCommandAsync(repoPath, $"config --get \"branch.{cleanBranch}.remote\"").ConfigureAwait(false);
            var (_, mergeOut, _) = await RunGitCommandAsync(repoPath, $"config --get \"branch.{cleanBranch}.merge\"").ConfigureAwait(false);
            var remote = remoteOut.Trim();
            var mergeRef = mergeOut.Trim();

            // "." means it tracks another local branch, so there's nothing to fetch
            if (remote.Length == 0 || mergeRef.Length == 0 || remote == ".")
            {
                return (FastForwardResult.NoUpstream, $"'{branchName}' has no remote upstream.");
            }

            var (success, output, error) = await RunGitCommandAsync(repoPath,
                $"fetch \"{remote.Replace("\"", "\\\"")}\" \"{mergeRef}:refs/heads/{cleanBranch}\"").ConfigureAwait(false);
            var combined = (output + "\n" + error).Trim();
            if (success) return (FastForwardResult.Updated, combined);

            return combined.Contains("non-fast-forward")
                ? (FastForwardResult.Diverged, combined)
                : (FastForwardResult.Failed, combined);
        }

        public async Task<bool> IsMergeOrRebaseInProgressAsync(string repoPath)
        {
            var (merging, _, _) = await RunGitCommandAsync(repoPath, "rev-parse -q --verify MERGE_HEAD").ConfigureAwait(false);
            if (merging) return true;

            var (ok, output, _) = await RunGitCommandAsync(repoPath, "rev-parse --git-path rebase-merge --git-path rebase-apply").ConfigureAwait(false);
            if (!ok) return false;
            return output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(p => Path.IsPathRooted(p) ? p : Path.Combine(repoPath, p))
                .Any(Directory.Exists);
        }

        // Only `<path>.orig` next to a file that was conflicted, and only if git doesn't track it -
        // a tracked .orig is somebody's real file.
        public async Task<IReadOnlyList<string>> GetUntrackedOrigBackupsAsync(string repoPath, IEnumerable<string> conflictedPaths)
        {
            var candidates = conflictedPaths
                .Select(p => p + ".orig")
                .Where(p => File.Exists(Path.Combine(repoPath, p)))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (candidates.Count == 0) return candidates;

            var quoted = string.Join(" ", candidates.Select(c => $"\"{c.Replace("\"", "\\\"")}\""));
            var (success, output, _) = await RunGitCommandAsync(repoPath, $"ls-files -z -- {quoted}").ConfigureAwait(false);
            if (!success) return Array.Empty<string>();

            var tracked = output
                .Split(new[] { '\0', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            return candidates.Where(c => !tracked.Contains(c.Replace('\\', '/'))).ToList();
        }

        public async Task<(bool Success, string Output)> ResetHeadAsync(string repoPath, string targetRef, GitResetMode mode)
        {
            var flag = mode switch
            {
                GitResetMode.Soft => "--soft",
                GitResetMode.Hard => "--hard",
                _ => "--mixed"
            };

            var cleanTarget = string.IsNullOrWhiteSpace(targetRef) ? "HEAD~1" : targetRef.Trim();
            var (success, output, error) = await RunGitCommandAsync(repoPath, $"reset {flag} \"{cleanTarget}\"").ConfigureAwait(false);
            var combined = (output + "\n" + error).Trim();
            return (success, combined);
        }

        public async Task<IReadOnlyList<GitBranch>> GetBranchesAsync(string repoPath)
        {
            var branches = new List<GitBranch>();
            var format = "%(HEAD)%09%(refname)%09%(upstream:short)%09%(objectname)%09%(contents:subject)";
            var (success, output, _) = await RunGitCommandAsync(repoPath, $"for-each-ref --format=\"{format}\" refs/heads refs/remotes").ConfigureAwait(false);

            if (!success || string.IsNullOrWhiteSpace(output))
            {
                return branches;
            }

            var lines = output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (var line in lines)
            {
                var parts = line.Split('\t');
                if (parts.Length < 4) continue;

                var isHead = parts[0].Trim() == "*";
                var refName = parts[1].Trim();
                var upstream = parts.Length > 2 ? parts[2].Trim() : "";
                var commitHash = parts.Length > 3 ? parts[3].Trim() : "";
                var subject = parts.Length > 4 ? parts[4].Trim() : "";

                if (refName.StartsWith("refs/heads/"))
                {
                    var name = refName.Substring("refs/heads/".Length);
                    branches.Add(new GitBranch
                    {
                        Name = name,
                        FullName = refName,
                        IsCurrent = isHead,
                        IsRemote = false,
                        UpstreamName = string.IsNullOrEmpty(upstream) ? null : upstream,
                        TipCommitHash = commitHash,
                        TipCommitSubject = subject
                    });
                }
                else if (refName.StartsWith("refs/remotes/"))
                {
                    var fullRemote = refName.Substring("refs/remotes/".Length);
                    if (fullRemote.EndsWith("/HEAD")) continue;

                    var slashIndex = fullRemote.IndexOf('/');
                    var remoteName = slashIndex > 0 ? fullRemote.Substring(0, slashIndex) : "origin";

                    branches.Add(new GitBranch
                    {
                        Name = fullRemote,
                        FullName = refName,
                        IsCurrent = false,
                        IsRemote = true,
                        RemoteName = remoteName,
                        TipCommitHash = commitHash,
                        TipCommitSubject = subject
                    });
                }
            }

            return branches.OrderByDescending(b => b.IsCurrent).ThenBy(b => b.Name).ToList();
        }

        private const string CommitLogFormat = "%H%x1f%P%x1f%an%x1f%ae%x1f%at%x1f%cr%x1f%D%x1f%s%x1f%b%x1e";

        public async Task<IReadOnlyList<GitCommit>> GetCommitsAsync(string repoPath, int maxCount = 1000)
        {
            var (success, output, _) = await RunGitCommandAsync(repoPath, $"log --all --topo-order --format=format:\"{CommitLogFormat}\" -n {maxCount}").ConfigureAwait(false);

            if (!success || string.IsNullOrWhiteSpace(output))
            {
                return new List<GitCommit>();
            }

            var currentHead = await GetCurrentBranchAsync(repoPath).ConfigureAwait(false);
            return ParseCommitLogOutput(output, currentHead);
        }

        // Commits reachable from toRef but not fromRef - i.e. what a merge/rebase of toRef
        // would actually bring in. Used by the merge preview dialog so the user sees what
        // they're about to merge before it happens, not just a bare confirmation prompt.
        public async Task<IReadOnlyList<GitCommit>> GetCommitsBetweenAsync(string repoPath, string fromRef, string toRef, int maxCount = 200)
        {
            var (success, output, _) = await RunGitCommandAsync(repoPath, $"log --topo-order --format=format:\"{CommitLogFormat}\" -n {maxCount} \"{fromRef}..{toRef}\"").ConfigureAwait(false);

            if (!success || string.IsNullOrWhiteSpace(output))
            {
                return new List<GitCommit>();
            }

            var currentHead = await GetCurrentBranchAsync(repoPath).ConfigureAwait(false);
            return ParseCommitLogOutput(output, currentHead);
        }

        private static List<GitCommit> ParseCommitLogOutput(string output, string? currentHead)
        {
            var commits = new List<GitCommit>();
            var rawCommits = output.Split(RecordSeparator);
            var rowIndex = 0;

            foreach (var rawCommit in rawCommits)
            {
                if (string.IsNullOrWhiteSpace(rawCommit)) continue;

                var fields = rawCommit.Trim('\r', '\n').Split(FieldSeparator);
                if (fields.Length < 8) continue;

                var hash = fields[0].Trim();
                var parents = fields[1].Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries).ToList();
                var authorName = fields[2];
                var authorEmail = fields[3];

                DateTimeOffset date = DateTimeOffset.UtcNow;
                if (long.TryParse(fields[4].Trim(), out var unixSeconds))
                {
                    date = DateTimeOffset.FromUnixTimeSeconds(unixSeconds).ToLocalTime();
                }

                var relativeDate = fields[5];
                var refDecorations = fields[6];
                var subject = fields[7];
                var body = fields.Length > 8 ? fields[8].Trim() : "";

                var badges = ParseRefBadges(refDecorations, currentHead);

                commits.Add(new GitCommit
                {
                    Hash = hash,
                    ParentHashes = parents,
                    AuthorName = authorName,
                    AuthorEmail = authorEmail,
                    Date = date,
                    RelativeDate = relativeDate,
                    Subject = subject,
                    Body = body,
                    Refs = badges,
                    RowIndex = rowIndex++
                });
            }

            return commits;
        }

        public async Task<IReadOnlyList<GitFileDiff>> GetCommitDiffAsync(string repoPath, string commitHash)
        {
            var (success, output, _) = await RunGitCommandAsync(repoPath, $"show --numstat --format=format: \"{commitHash}\"").ConfigureAwait(false);
            return success ? ParseNumstatOutput(output) : new List<GitFileDiff>();
        }

        // `git show <merge-commit> -- path` shows nothing for a merge commit - with two+
        // parents, git can't pick which one to diff against without -m/-c, so a per-file
        // targeted show just comes back empty (numstat/combined-diff summaries still work,
        // which is why the changed-files list looks fine while the per-file diff doesn't).
        // Callers that already know a commit is a merge should pass its first parent's hash as
        // diffAgainstRef, which sidesteps the ambiguity the same way most git tools resolve it.
        public async Task<string> GetRawFileDiffAsync(string repoPath, string commitHash, string filePath, bool ignoreWhitespace = false, string? diffAgainstRef = null)
        {
            var cleanPath = filePath.Replace("\"", "\\\"");
            var wsFlag = ignoreWhitespace ? " -w" : "";

            if (!string.IsNullOrEmpty(diffAgainstRef))
            {
                var (mergeSuccess, mergeOutput, _) = await RunGitCommandAsync(repoPath, $"diff --unified={FullDiffContextLines}{wsFlag} {diffAgainstRef}..{commitHash} -- \"{cleanPath}\"").ConfigureAwait(false);
                return mergeSuccess ? mergeOutput : "";
            }

            var (success, output, _) = await RunGitCommandAsync(repoPath, $"show --unified={FullDiffContextLines}{wsFlag} \"{commitHash}\" -- \"{cleanPath}\"").ConfigureAwait(false);
            return success ? output : "";
        }

        // Everything reachable from HEAD but not yet from the upstream branch - i.e. exactly
        // what a `git push` would send. Callers should only invoke this once they know an
        // upstream exists (GitRepoStatus.HasUpstream), since "@{u}" fails without one.
        public async Task<IReadOnlyList<GitFileDiff>> GetUnpushedDiffAsync(string repoPath)
        {
            var (success, output, _) = await RunGitCommandAsync(repoPath, "diff --numstat @{u}..HEAD").ConfigureAwait(false);
            return success ? ParseNumstatOutput(output) : new List<GitFileDiff>();
        }

        public async Task<string> GetRawUnpushedFileDiffAsync(string repoPath, string filePath, bool ignoreWhitespace = false)
        {
            var cleanPath = filePath.Replace("\"", "\\\"");
            var wsFlag = ignoreWhitespace ? " -w" : "";
            var (success, output, _) = await RunGitCommandAsync(repoPath, $"diff --unified={FullDiffContextLines}{wsFlag} @{{u}}..HEAD -- \"{cleanPath}\"").ConfigureAwait(false);
            return success ? output : "";
        }

        private static List<GitFileDiff> ParseNumstatOutput(string output)
        {
            var files = new List<GitFileDiff>();
            if (string.IsNullOrWhiteSpace(output)) return files;

            var lines = output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (var line in lines)
            {
                var parts = line.Split('\t');
                if (parts.Length < 3) continue;

                int.TryParse(parts[0], out var adds);
                int.TryParse(parts[1], out var dels);
                var path = parts[2].Trim();

                var status = FileStatusType.Modified;
                string? oldPath = null;

                if (path.Contains(" => "))
                {
                    status = FileStatusType.Renamed;
                    var arrowIndex = path.IndexOf(" => ", StringComparison.Ordinal);
                    oldPath = path.Substring(0, arrowIndex).Replace("{", "").Trim();
                    path = path.Substring(arrowIndex + 4).Replace("}", "").Trim();
                }
                else if (adds > 0 && dels == 0)
                {
                    status = FileStatusType.Added;
                }
                else if (adds == 0 && dels > 0)
                {
                    status = FileStatusType.Deleted;
                }

                files.Add(new GitFileDiff
                {
                    Path = path,
                    OldPath = oldPath,
                    Status = status,
                    Additions = adds,
                    Deletions = dels
                });
            }

            return files;
        }

        public async Task<(bool Success, string Output)> CheckoutBranchAsync(string repoPath, string branchName)
        {
            if (branchName.StartsWith("origin/"))
            {
                var localName = branchName.Substring("origin/".Length);
                var trackResult = await RunGitCommandAsync(repoPath, $"checkout --track \"{branchName}\"").ConfigureAwait(false);
                if (trackResult.Success) return (true, trackResult.Output);
                
                var directResult = await RunGitCommandAsync(repoPath, $"checkout \"{localName}\"").ConfigureAwait(false);
                return (directResult.Success, directResult.Output + "\n" + directResult.Error);
            }

            var result = await RunGitCommandAsync(repoPath, $"checkout \"{branchName}\"").ConfigureAwait(false);
            var combined = (result.Output + "\n" + result.Error).Trim();
            return (result.Success, combined);
        }

        public async Task<(bool Success, string Output)> CreateBranchAsync(string repoPath, string branchName, string? startPoint = null)
        {
            var cmd = string.IsNullOrEmpty(startPoint) 
                ? $"checkout -b \"{branchName}\""
                : $"checkout -b \"{branchName}\" \"{startPoint}\"";

            var result = await RunGitCommandAsync(repoPath, cmd).ConfigureAwait(false);
            var combined = (result.Output + "\n" + result.Error).Trim();
            return (result.Success, combined);
        }

        public async Task<(bool Success, string Output)> DeleteBranchAsync(string repoPath, string branchName, bool force = false)
        {
            var flag = force ? "-D" : "-d";
            var result = await RunGitCommandAsync(repoPath, $"branch {flag} \"{branchName}\"").ConfigureAwait(false);
            var combined = (result.Output + "\n" + result.Error).Trim();
            return (result.Success, combined);
        }

        private static List<GitRefBadge> ParseRefBadges(string refDecorations, string? currentHead)
        {
            var badges = new List<GitRefBadge>();
            if (string.IsNullOrWhiteSpace(refDecorations)) return badges;

            var items = refDecorations.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (var rawItem in items)
            {
                var item = rawItem.Trim();
                if (string.IsNullOrEmpty(item)) continue;

                if (item.StartsWith("HEAD -> "))
                {
                    var headBranch = item.Substring("HEAD -> ".Length).Trim();
                    badges.Add(new GitRefBadge
                    {
                        Name = headBranch,
                        RefType = GitRefType.Head,
                        IsCurrentHead = true
                    });
                }
                else if (item == "HEAD")
                {
                    badges.Add(new GitRefBadge
                    {
                        Name = "HEAD",
                        RefType = GitRefType.Head,
                        IsCurrentHead = true
                    });
                }
                else if (item.StartsWith("tag: "))
                {
                    badges.Add(new GitRefBadge
                    {
                        Name = item.Substring("tag: ".Length).Trim(),
                        RefType = GitRefType.Tag
                    });
                }
                else if (item.Contains("/"))
                {
                    badges.Add(new GitRefBadge
                    {
                        Name = item,
                        RefType = GitRefType.RemoteBranch
                    });
                }
                else
                {
                    badges.Add(new GitRefBadge
                    {
                        Name = item,
                        RefType = GitRefType.LocalBranch,
                        IsCurrentHead = item == currentHead
                    });
                }
            }

            return badges;
        }

        // Every git invocation goes through here, so it's the one place that can tell the
        // difference between "the working tree/git-state watchers just saw OUR OWN write"
        // (e.g. staging a file) and a genuinely external change (another tool, another process).
        private static DateTime _lastCommandCompletedUtc = DateTime.MinValue;
        public DateTime LastCommandCompletedUtc => _lastCommandCompletedUtc;

        // git writes HEAD/index/refs progressively as it runs, well before the process actually
        // exits - a slow command (git commit on a big repo can take multiple seconds) leaves a
        // real window where the file watchers see those writes while LastCommandCompletedUtc
        // still holds the *previous* command's timestamp, so "was this our own write" would
        // wrongly say no and let a background refresh race the still-running command. Tracking
        // in-flight count closes that window regardless of which command or how long it runs.
        private static int _inFlightCommandCount;
        public bool IsCommandInFlight => Volatile.Read(ref _inFlightCommandCount) > 0;

        // A full refresh asks for the same `status --porcelain=v1 -uall` twice at the same
        // instant (the toolbar count via GetRepoStatusAsync and the Working Changes list via
        // GetWorkingTreeChangesAsync). On a 45k-file repo each one is a full disk scan, so the
        // second caller joins the first one's result instead of starting its own - but only if
        // that one started moments ago. Joining an older scan could hand back a result from
        // before a change the caller is refreshing *because of* (e.g. a file just staged).
        private static readonly TimeSpan StatusJoinWindow = TimeSpan.FromMilliseconds(200);
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTime StartedUtc, Task<(bool Success, string Output, string Error)> Task)> _inFlightStatus = new();

        private static Task<(bool Success, string Output, string Error)> RunGitCommandAsync(string workingDirectory, string arguments)
        {
            if (!arguments.StartsWith("status ", StringComparison.Ordinal))
            {
                return RunGitProcessAsync(workingDirectory, arguments);
            }

            var key = workingDirectory + "\n" + arguments;
            lock (_inFlightStatus)
            {
                if (_inFlightStatus.TryGetValue(key, out var existing) &&
                    !existing.Task.IsCompleted &&
                    DateTime.UtcNow - existing.StartedUtc < StatusJoinWindow)
                {
                    return existing.Task;
                }

                var task = RunGitProcessAsync(workingDirectory, arguments);
                var entry = (DateTime.UtcNow, task);
                _inFlightStatus[key] = entry;
                _ = task.ContinueWith(_ => _inFlightStatus.TryRemove(new KeyValuePair<string, (DateTime, Task<(bool, string, string)>)>(key, entry)), TaskScheduler.Default);
                return task;
            }
        }

        // Like RunGitProcessAsync, but hands back stdout as raw bytes and the real exit code -
        // file content has to round-trip exactly (line endings, encoding), which the line-based
        // text reader can't promise.
        private static async Task<(int ExitCode, byte[] Output, string Error)> RunGitForBytesAsync(string workingDirectory, string arguments)
        {
            var stopwatch = Stopwatch.StartNew();
            Interlocked.Increment(ref _inFlightCommandCount);
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "git",
                    Arguments = $"-C \"{workingDirectory.Replace("\"", "\\\"")}\" {arguments}",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    StandardErrorEncoding = Encoding.UTF8
                };

                using var process = new Process { StartInfo = psi };
                process.Start();
                using var output = new MemoryStream();
                var errorTask = process.StandardError.ReadToEndAsync();
                await process.StandardOutput.BaseStream.CopyToAsync(output).ConfigureAwait(false);
                var error = await errorTask.ConfigureAwait(false);
                await process.WaitForExitAsync().ConfigureAwait(false);

                _lastCommandCompletedUtc = DateTime.UtcNow;
                LogService.Timing($"git {arguments}", stopwatch.ElapsedMilliseconds);
                return (process.ExitCode, output.ToArray(), error);
            }
            catch (Exception ex)
            {
                _lastCommandCompletedUtc = DateTime.UtcNow;
                LogService.Error($"git {arguments} threw", ex);
                return (-1, Array.Empty<byte>(), ex.Message);
            }
            finally
            {
                Interlocked.Decrement(ref _inFlightCommandCount);
            }
        }

        private static async Task<(bool Success, string Output, string Error)> RunGitProcessAsync(string workingDirectory, string arguments)
        {
            var stopwatch = Stopwatch.StartNew();
            Interlocked.Increment(ref _inFlightCommandCount);
            try
            {
                // Win32's CreateProcess (which Process.Start uses under the hood) doesn't accept
                // a UNC path as the initial working directory - e.g. \\wsl.localhost\Ubuntu\...
                // or \\wsl$\Ubuntu\... for a repo opened from WSL, or any network share. Setting
                // ProcessStartInfo.WorkingDirectory to one either throws or silently launches git
                // from Girt's own install directory instead, which looks exactly like "doesn't
                // recognize this as a repo" (rev-parse runs against the wrong directory). git.exe
                // itself DOES support UNC paths internally via `-C`, so route every command
                // through that instead of the OS-level working directory, and start the process
                // from a location that's always a normal local path.
                var psi = new ProcessStartInfo
                {
                    FileName = "git",
                    Arguments = $"-C \"{workingDirectory.Replace("\"", "\\\"")}\" {arguments}",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8
                };

                using var process = new Process { StartInfo = psi };
                var outputBuilder = new StringBuilder();
                var errorBuilder = new StringBuilder();

                process.OutputDataReceived += (_, e) =>
                {
                    if (e.Data != null) outputBuilder.AppendLine(e.Data);
                };
                process.ErrorDataReceived += (_, e) =>
                {
                    if (e.Data != null) errorBuilder.AppendLine(e.Data);
                };

                process.Start();
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();

                await process.WaitForExitAsync().ConfigureAwait(false);

                _lastCommandCompletedUtc = DateTime.UtcNow;
                LogService.Timing($"git {arguments}", stopwatch.ElapsedMilliseconds);
                return (process.ExitCode == 0, outputBuilder.ToString(), errorBuilder.ToString());
            }
            catch (Exception ex)
            {
                _lastCommandCompletedUtc = DateTime.UtcNow;
                LogService.Error($"git {arguments} threw", ex);
                return (false, string.Empty, ex.Message);
            }
            finally
            {
                Interlocked.Decrement(ref _inFlightCommandCount);
            }
        }
    }
}
