using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Girt.Models;
using Girt.Services;
using Xunit;

namespace Girt.Tests
{
    public class GitCliServiceIntegrationTests : IDisposable
    {
        private readonly string _testRepoPath;
        private readonly GitCliService _gitService;

        public GitCliServiceIntegrationTests()
        {
            _testRepoPath = Path.Combine(Path.GetTempPath(), "GirtTest_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_testRepoPath);
            _gitService = new GitCliService();

            RunGit("init -b main");
            RunGit("config user.name \"Girt Tester\"");
            RunGit("config user.email \"test@girt.dev\"");
        }

        private void RunGit(string args)
        {
            var psi = new ProcessStartInfo
            {
                FileName = "git",
                Arguments = args,
                WorkingDirectory = _testRepoPath,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var proc = Process.Start(psi)!;
            proc.WaitForExit();
        }

        [Fact]
        public async Task IsCommandInFlight_TrueWhileRunning_FalseOnceDoneEvenOnFailure()
        {
            // RunGitCommandAsync bumps the counter before its first await, so the flag is
            // already set by the time the call hands back its (still running) task - git.exe
            // can't have started and exited in that time.
            var running = _gitService.GetCurrentBranchAsync(_testRepoPath);
            Assert.True(_gitService.IsCommandInFlight);
            await running;
            Assert.False(_gitService.IsCommandInFlight);

            // A failing run (git launches, then exits non-zero) must release it too.
            await _gitService.GetCurrentBranchAsync(Path.Combine(_testRepoPath, "does-not-exist"));
            Assert.False(_gitService.IsCommandInFlight);
        }

        [Fact]
        public async Task DiscardChanges_ManyFilesAtOnce_RestoresTrackedAndDeletesUntracked()
        {
            var tracked = Enumerable.Range(1, 12).Select(i => $"dir {i}/file[{i}].txt").ToList();
            foreach (var path in tracked)
            {
                Directory.CreateDirectory(Path.Combine(_testRepoPath, Path.GetDirectoryName(path)!));
                File.WriteAllText(Path.Combine(_testRepoPath, path), "original");
            }
            RunGit("add -A");
            RunGit("commit -m \"Initial\"");

            foreach (var path in tracked)
            {
                File.WriteAllText(Path.Combine(_testRepoPath, path), "changed");
            }
            File.WriteAllText(Path.Combine(_testRepoPath, "untracked.txt"), "new");

            var (success, output) = await _gitService.DiscardChangesAsync(_testRepoPath, tracked, new[] { "untracked.txt" });

            Assert.True(success, output);
            foreach (var path in tracked)
            {
                Assert.Equal("original", File.ReadAllText(Path.Combine(_testRepoPath, path)));
            }
            Assert.False(File.Exists(Path.Combine(_testRepoPath, "untracked.txt")));
        }

        [Fact]
        public async Task ConcurrentStatusCalls_ShareOneScan_AndBothGetCorrectResults()
        {
            File.WriteAllText(Path.Combine(_testRepoPath, "tracked.txt"), "one");
            RunGit("add tracked.txt");
            RunGit("commit -m \"Initial\"");
            File.WriteAllText(Path.Combine(_testRepoPath, "tracked.txt"), "two");
            Directory.CreateDirectory(Path.Combine(_testRepoPath, "newdir"));
            File.WriteAllText(Path.Combine(_testRepoPath, "newdir", "a.txt"), "a");
            File.WriteAllText(Path.Combine(_testRepoPath, "newdir", "b.txt"), "b");

            // Same instant, same `status -uall` - exactly what a full refresh does.
            var statusTask = _gitService.GetRepoStatusAsync(_testRepoPath);
            var changesTask = _gitService.GetWorkingTreeChangesAsync(_testRepoPath);
            await Task.WhenAll(statusTask, changesTask);

            var changes = await changesTask;
            Assert.Equal(3, (await statusTask).UncommittedCount);
            Assert.Equal(3, changes.StagedFiles.Count + changes.UnstagedFiles.Count);

            // A later call after a real change must get a fresh scan, not the old result.
            File.WriteAllText(Path.Combine(_testRepoPath, "newdir", "c.txt"), "c");
            Assert.Equal(4, (await _gitService.GetRepoStatusAsync(_testRepoPath)).UncommittedCount);
        }

        [Fact]
        public async Task EnsureFastStatusConfigAsync_FillsUnsetValues_ButRespectsExplicitOptOut()
        {
            RunGit("config core.fsmonitor false");

            await _gitService.EnsureFastStatusConfigAsync(_testRepoPath);

            Assert.Equal("false", await _gitService.GetGitConfigValueAsync(_testRepoPath, "core.fsmonitor", global: false));
            Assert.Equal("true", await _gitService.GetGitConfigValueAsync(_testRepoPath, "core.untrackedCache", global: false));
        }

        [Fact]
        public async Task GetIgnoredDirectoryNamesAsync_ReportsOnlyNamesThisRepoIgnores()
        {
            File.WriteAllText(Path.Combine(_testRepoPath, ".gitignore"), "[Bb]in/\nobj/\n");

            var ignored = await _gitService.GetIgnoredDirectoryNamesAsync(_testRepoPath, new[] { "bin", "obj", "packages" });

            Assert.Contains("bin", ignored);
            Assert.Contains("obj", ignored);
            Assert.DoesNotContain("packages", ignored);
        }

        [Fact]
        public async Task GetIgnoredDirectoryNamesAsync_AtRepoRoot_SeesAnchoredRules()
        {
            File.WriteAllText(Path.Combine(_testRepoPath, ".gitignore"), "/.scratch/\n/.claude/*\n.codeidx/\n");

            var nested = await _gitService.GetIgnoredDirectoryNamesAsync(_testRepoPath, new[] { ".scratch", ".claude", ".codeidx", "bin" });
            var atRoot = await _gitService.GetIgnoredDirectoryNamesAsync(_testRepoPath, new[] { ".scratch", ".claude", ".codeidx", "bin" }, atRepoRoot: true);

            Assert.Equal(new[] { ".codeidx" }, nested.OrderBy(n => n));
            Assert.Equal(new[] { ".claude", ".codeidx", ".scratch" }, atRoot.OrderBy(n => n));
        }

        [Fact]
        public async Task GetRefsFingerprintAsync_ChangesOnStashEvenThoughNoBranchMoved()
        {
            var file = Path.Combine(_testRepoPath, "a.txt");
            File.WriteAllText(file, "one");
            RunGit("add a.txt");
            RunGit("commit -m \"Initial\"");

            var before = await _gitService.GetRefsFingerprintAsync(_testRepoPath);
            Assert.Contains("HEAD", before);

            File.WriteAllText(file, "two");
            RunGit("stash");

            var after = await _gitService.GetRefsFingerprintAsync(_testRepoPath);
            Assert.NotEqual(before, after);
            Assert.Contains("refs/stash", after);
        }

        [Fact]
        public async Task GetRecentlyCheckedOutBranchesAsync_ReturnsMostRecentFirst_WithoutDuplicates()
        {
            File.WriteAllText(Path.Combine(_testRepoPath, "a.txt"), "one");
            RunGit("add a.txt");
            RunGit("commit -m \"Initial\"");
            RunGit("branch -M main");
            RunGit("checkout -b feature/one");
            RunGit("checkout -b feature/two");
            RunGit("checkout main");
            RunGit("checkout feature/one");

            var recent = await _gitService.GetRecentlyCheckedOutBranchesAsync(_testRepoPath);

            Assert.Equal(new[] { "feature/one", "main", "feature/two" }, recent);
        }

        [Fact]
        public async Task GitCliService_CanRetrieveBranchesCommitsAndDiff()
        {
            // 1. Create Initial Commit
            var file1 = Path.Combine(_testRepoPath, "hello.txt");
            File.WriteAllText(file1, "Hello Girt\nLine 2\n");
            RunGit("add hello.txt");
            RunGit("commit -m \"Initial commit\"");

            // 2. Create Feature Branch
            var (createSuccess, _) = await _gitService.CreateBranchAsync(_testRepoPath, "feature/awesome");
            Assert.True(createSuccess);

            // 3. Modify File in Feature Branch
            File.WriteAllText(file1, "Hello Girt\nLine 2 Modified\nLine 3 New\n");
            RunGit("add hello.txt");
            RunGit("commit -m \"Feature commit\"");

            // 4. Test GetBranchesAsync
            var branches = await _gitService.GetBranchesAsync(_testRepoPath);
            Assert.Contains(branches, b => b.Name == "feature/awesome");
            Assert.Contains(branches, b => b.Name == "main");

            // 5. Test GetCommitsAsync
            var commits = await _gitService.GetCommitsAsync(_testRepoPath);
            Assert.Equal(2, commits.Count);
            Assert.Equal("Feature commit", commits[0].Subject);
            Assert.Equal("Initial commit", commits[1].Subject);

            // 6. Test GetCommitDiffAsync
            var diffs = await _gitService.GetCommitDiffAsync(_testRepoPath, commits[0].Hash);
            Assert.Single(diffs);
            Assert.Equal("hello.txt", diffs[0].Path);

            // 7. Test Raw File Diff
            var rawDiff = await _gitService.GetRawFileDiffAsync(_testRepoPath, commits[0].Hash, "hello.txt");
            Assert.Contains("+Line 2 Modified", rawDiff);

            // 8. Test Status & Working Tree Changes
            var file2 = Path.Combine(_testRepoPath, "uncommitted.txt");
            File.WriteAllText(file2, "uncommitted file content");
            
            var workingChanges = await _gitService.GetWorkingTreeChangesAsync(_testRepoPath);
            Assert.Contains(workingChanges.UnstagedFiles, f => f.Path == "uncommitted.txt");

            // 9. Test Staging & Commit via GitCliService
            var (stageSuccess, _) = await _gitService.StageFileAsync(_testRepoPath, "uncommitted.txt");
            Assert.True(stageSuccess);

            var changesAfterStage = await _gitService.GetWorkingTreeChangesAsync(_testRepoPath);
            Assert.Contains(changesAfterStage.StagedFiles, f => f.Path == "uncommitted.txt");

            var (commitSuccess, _) = await _gitService.CommitAsync(_testRepoPath, "Add uncommitted file");
            Assert.True(commitSuccess);

            // 10. Test Soft Reset HEAD
            var (resetSuccess, _) = await _gitService.ResetHeadAsync(_testRepoPath, "HEAD~1", GitResetMode.Soft);
            Assert.True(resetSuccess);

            var commitsAfterReset = await _gitService.GetCommitsAsync(_testRepoPath);
            Assert.Equal(2, commitsAfterReset.Count);

            // 11. Test AddToGitIgnoreAsync
            var file3 = Path.Combine(_testRepoPath, "secret.key");
            File.WriteAllText(file3, "super-secret");
            var (ignoreSuccess, _) = await _gitService.AddToGitIgnoreAsync(_testRepoPath, "secret.key");
            Assert.True(ignoreSuccess);

            var gitIgnoreFile = Path.Combine(_testRepoPath, ".gitignore");
            Assert.True(File.Exists(gitIgnoreFile));
            var gitIgnoreContent = File.ReadAllText(gitIgnoreFile);
            Assert.Contains("secret.key", gitIgnoreContent);
        }

        [Fact]
        public async Task GetRepoStatusAsync_ReportsAheadAndBehindCounts()
        {
            File.WriteAllText(Path.Combine(_testRepoPath, "a.txt"), "1");
            RunGit("add a.txt");
            RunGit("commit -m \"initial\"");

            RunGit("checkout -b feature");
            RunGit("branch --set-upstream-to=main feature");

            // Advance feature by 2 commits (ahead of main).
            File.WriteAllText(Path.Combine(_testRepoPath, "b.txt"), "1");
            RunGit("add b.txt");
            RunGit("commit -m \"feature 1\"");
            File.WriteAllText(Path.Combine(_testRepoPath, "c.txt"), "1");
            RunGit("add c.txt");
            RunGit("commit -m \"feature 2\"");

            // Advance main by 1 commit (feature falls behind it too), then switch back.
            RunGit("checkout main");
            File.WriteAllText(Path.Combine(_testRepoPath, "d.txt"), "1");
            RunGit("add d.txt");
            RunGit("commit -m \"main advance\"");
            RunGit("checkout feature");

            // Exercises the combined "rev-list --left-right --count" parsing that replaced two
            // separate git process spawns for ahead/behind.
            var status = await _gitService.GetRepoStatusAsync(_testRepoPath);

            Assert.True(status.HasUpstream);
            Assert.Equal("main", status.UpstreamBranch);
            Assert.Equal(2, status.AheadCount);
            Assert.Equal(1, status.BehindCount);
        }

        [Fact]
        public async Task AddToGitIgnoreAsync_FolderTarget_IgnoresExactFolderPassedIn()
        {
            // GitIgnoreTarget.Folder now takes the exact folder the caller already picked
            // (see GitWorkingFile.AncestorFolders) rather than guessing a file's immediate
            // parent - callers resolve that themselves before calling in.
            Directory.CreateDirectory(Path.Combine(_testRepoPath, "logs"));
            File.WriteAllText(Path.Combine(_testRepoPath, "logs", "debug.log"), "log contents");
            RunGit("add logs/debug.log");
            RunGit("commit -m \"add log file\"");

            var (success, _) = await _gitService.AddToGitIgnoreAsync(_testRepoPath, "logs", GitIgnoreTarget.Folder);
            Assert.True(success);

            var gitIgnoreContent = File.ReadAllText(Path.Combine(_testRepoPath, ".gitignore"));
            Assert.Contains("logs/", gitIgnoreContent);
            Assert.DoesNotContain("logs/debug.log", gitIgnoreContent);

            // Already-tracked files under the folder should be untracked (git rm -r --cached),
            // which shows up as a staged deletion until the caller commits it.
            var changes = await _gitService.GetWorkingTreeChangesAsync(_testRepoPath);
            Assert.Contains(changes.StagedFiles, f => f.Path == "logs/debug.log" && f.Status == FileStatusType.Deleted);
        }

        [Fact]
        public async Task GitConfigValueAsync_LocalScope_SetGetAndUnsetRoundTrip()
        {
            // Local scope only - a global-scoped test would write to the real developer's
            // ~/.gitconfig, which must never happen from an automated test.
            var (setOk, _) = await _gitService.SetGitConfigValueAsync(_testRepoPath, "user.name", "Repo Override", global: false);
            Assert.True(setOk);

            var value = await _gitService.GetGitConfigValueAsync(_testRepoPath, "user.name", global: false);
            Assert.Equal("Repo Override", value);

            // "Repo Override" replaced the constructor's own local "Girt Tester" value (both
            // local scope), so unsetting now removes the only local value there is - with no
            // global identity configured in this isolated test repo, the effective value drops
            // to null rather than falling back to anything.
            var (unsetOk, _) = await _gitService.UnsetLocalGitConfigValueAsync(_testRepoPath, "user.name");
            Assert.True(unsetOk);

            var afterUnset = await _gitService.GetGitConfigValueAsync(_testRepoPath, "user.name", global: false);
            Assert.Null(afterUnset);
        }

        [Fact]
        public async Task Merge_WithRealConflict_IsDetectedAndParsedPerSide_ThenAbortRestoresCleanState()
        {
            File.WriteAllText(Path.Combine(_testRepoPath, "shared.txt"), "line one\nline two\nline three\n");
            RunGit("add shared.txt");
            RunGit("commit -m \"base\"");

            RunGit("checkout -b feature");
            File.WriteAllText(Path.Combine(_testRepoPath, "shared.txt"), "line one\nTHEIRS CHANGE\nline three\n");
            RunGit("add shared.txt");
            RunGit("commit -m \"feature change\"");

            RunGit("checkout main");
            File.WriteAllText(Path.Combine(_testRepoPath, "shared.txt"), "line one\nOURS CHANGE\nline three\n");
            RunGit("add shared.txt");
            RunGit("commit -m \"main change\"");

            var (mergeSuccess, _) = await _gitService.MergeAsync(_testRepoPath, "feature");
            Assert.False(mergeSuccess);

            var conflicts = await _gitService.GetConflictedFilesAsync(_testRepoPath);
            Assert.Single(conflicts);
            Assert.Equal("shared.txt", conflicts[0].Path);
            Assert.Equal(MergeConflictType.BothModified, conflicts[0].ConflictType);

            var merge = await _gitService.GetConflictMergeAsync(_testRepoPath, "shared.txt", mineIsTheirsStage: false);
            var document = ConflictDocument.Parse(merge.Merged!);
            var conflict = Assert.Single(document.Blocks, b => b.IsConflict);
            Assert.Equal("OURS CHANGE", conflict.MineText);
            Assert.Equal("THEIRS CHANGE", conflict.TheirsText);
            Assert.Equal("line two", conflict.BaseText);

            // Rebase puts the user's work in stage 3, so mine and theirs swap
            var swapped = ConflictDocument.Parse((await _gitService.GetConflictMergeAsync(_testRepoPath, "shared.txt", mineIsTheirsStage: true)).Merged!);
            Assert.Equal("THEIRS CHANGE", Assert.Single(swapped.Blocks, b => b.IsConflict).MineText);

            var (abortSuccess, _) = await _gitService.AbortMergeAsync(_testRepoPath);
            Assert.True(abortSuccess);

            var conflictsAfterAbort = await _gitService.GetConflictedFilesAsync(_testRepoPath);
            Assert.Empty(conflictsAfterAbort);
            Assert.Equal("OURS CHANGE", (await File.ReadAllTextAsync(Path.Combine(_testRepoPath, "shared.txt"))).Split('\n')[1].Trim());
        }

        [Fact]
        public async Task Merge_WithRealConflict_ResolveStageAndContinue_CompletesTheMerge()
        {
            File.WriteAllText(Path.Combine(_testRepoPath, "shared.txt"), "line one\nline two\nline three\n");
            RunGit("add shared.txt");
            RunGit("commit -m \"base\"");

            RunGit("checkout -b feature");
            File.WriteAllText(Path.Combine(_testRepoPath, "shared.txt"), "line one\nTHEIRS CHANGE\nline three\n");
            RunGit("add shared.txt");
            RunGit("commit -m \"feature change\"");

            RunGit("checkout main");
            File.WriteAllText(Path.Combine(_testRepoPath, "shared.txt"), "line one\nOURS CHANGE\nline three\n");
            RunGit("add shared.txt");
            RunGit("commit -m \"main change\"");

            await _gitService.MergeAsync(_testRepoPath, "feature");

            // Simulates the user fixing the file in their own editor, then Girt staging it.
            File.WriteAllText(Path.Combine(_testRepoPath, "shared.txt"), "line one\nRESOLVED\nline three\n");
            var (stageSuccess, _) = await _gitService.StageFileAsync(_testRepoPath, "shared.txt");
            Assert.True(stageSuccess);

            Assert.Empty(await _gitService.GetConflictedFilesAsync(_testRepoPath));

            var (continueSuccess, _) = await _gitService.ContinueMergeAsync(_testRepoPath);
            Assert.True(continueSuccess);

            var commits = await _gitService.GetCommitsAsync(_testRepoPath);
            Assert.Contains(commits, c => c.Subject.Contains("Merge branch"));
        }

        [Fact]
        public async Task GetCommitsBetweenAsync_AndGetDiffStatBetweenAsync_ReportWhatAMergeWouldBringIn()
        {
            File.WriteAllText(Path.Combine(_testRepoPath, "a.txt"), "1");
            RunGit("add a.txt");
            RunGit("commit -m \"base\"");

            RunGit("checkout -b feature");
            File.WriteAllText(Path.Combine(_testRepoPath, "b.txt"), "1");
            RunGit("add b.txt");
            RunGit("commit -m \"feature adds b\"");
            File.WriteAllText(Path.Combine(_testRepoPath, "c.txt"), "1");
            RunGit("add c.txt");
            RunGit("commit -m \"feature adds c\"");
            RunGit("checkout main");

            var incomingCommits = await _gitService.GetCommitsBetweenAsync(_testRepoPath, "main", "feature");
            Assert.Equal(2, incomingCommits.Count);
            Assert.Contains(incomingCommits, c => c.Subject == "feature adds b");
            Assert.Contains(incomingCommits, c => c.Subject == "feature adds c");

            var changedFiles = await _gitService.GetDiffStatBetweenAsync(_testRepoPath, "main", "feature");
            Assert.Equal(2, changedFiles.Count);
            Assert.Contains(changedFiles, f => f.Path == "b.txt");
            Assert.Contains(changedFiles, f => f.Path == "c.txt");
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(_testRepoPath))
                {
                    foreach (var file in Directory.GetFiles(_testRepoPath, "*", SearchOption.AllDirectories))
                    {
                        File.SetAttributes(file, FileAttributes.Normal);
                    }
                    Directory.Delete(_testRepoPath, true);
                }
            }
            catch
            {
                // Ignore cleanup errors
            }
        }
    }
}
