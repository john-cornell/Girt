using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Girt.Models;

namespace Girt.Services
{
    public interface IGitService
    {
        DateTime LastCommandCompletedUtc { get; }
        bool IsCommandInFlight { get; }
        Task<string?> GetRepositoryRootAsync(string directoryPath);
        Task EnsureFastStatusConfigAsync(string repoPath);
        Task<string> GetRefsFingerprintAsync(string repoPath);
        Task<IReadOnlySet<string>> GetIgnoredDirectoryNamesAsync(string repoPath, IEnumerable<string> directoryNames, bool atRepoRoot = false);
        Task<IReadOnlyList<GitBranch>> GetBranchesAsync(string repoPath);
        Task<IReadOnlyList<string>> GetRecentlyCheckedOutBranchesAsync(string repoPath);
        Task<IReadOnlyList<GitCommit>> GetCommitsAsync(string repoPath, int maxCount = 1000);
        Task<IReadOnlyList<GitFileDiff>> GetCommitDiffAsync(string repoPath, string commitHash);
        Task<string> GetRawFileDiffAsync(string repoPath, string commitHash, string filePath, bool ignoreWhitespace = false, string? diffAgainstRef = null);
        Task<IReadOnlyList<GitFileDiff>> GetUnpushedDiffAsync(string repoPath);
        Task<string> GetRawUnpushedFileDiffAsync(string repoPath, string filePath, bool ignoreWhitespace = false);
        Task<(bool Success, string Output)> CheckoutBranchAsync(string repoPath, string branchName);
        Task<(bool Success, string Output)> CreateBranchAsync(string repoPath, string branchName, string? startPoint = null);
        Task<(bool Success, string Output)> DeleteBranchAsync(string repoPath, string branchName, bool force = false);
        Task<string?> GetCurrentBranchAsync(string repoPath);
        Task<GitRepoStatus> GetRepoStatusAsync(string repoPath);
        Task<(bool Success, string Output)> ResetHeadAsync(string repoPath, string targetRef, GitResetMode mode);

        // Working tree & Staging / Commit operations
        Task<WorkingTreeChanges> GetWorkingTreeChangesAsync(string repoPath);
        Task<(bool Success, string Output)> StageFileAsync(string repoPath, string filePath);
        Task<(bool Success, string Output)> UnstageFileAsync(string repoPath, string filePath);
        Task<(bool Success, string Output)> StageAllAsync(string repoPath);
        Task<(bool Success, string Output)> UnstageAllAsync(string repoPath);
        Task<(bool Success, string Output)> DiscardChangesAsync(string repoPath, IReadOnlyList<string> trackedPaths, IReadOnlyList<string> untrackedPaths);
        Task<(bool Success, string Output)> CommitAsync(string repoPath, string message);
        Task<string> GetWorkingTreeFileDiffAsync(string repoPath, string filePath, bool isStaged, bool ignoreWhitespace = false);
        Task<(bool Success, string Output)> WriteWorkingTreeFileAsync(string repoPath, string filePath, string content);
        Task<(bool Success, string Output)> PushAsync(string repoPath);
        Task<(bool Success, string Output)> PushSetUpstreamAsync(string repoPath, string branchName);
        Task<(bool Success, string Output)> PushToUpstreamBranchAsync(string repoPath, string upstreamBranchName);
        Task<(bool Success, string Output)> PullAsync(string repoPath, bool rebase = false);
        Task<(bool Success, string Output)> FetchAllAsync(string repoPath);
        Task<string?> GetMergeBaseAsync(string repoPath, string ref1, string ref2);
        Task<(bool Success, string Output)> AddToGitIgnoreAsync(string repoPath, string filePath, GitIgnoreTarget target = GitIgnoreTarget.File);
        Task<(bool Success, string Output)> StashStagedAsync(string repoPath, string? message = null);
        Task<(bool Success, string Output)> StashPopAsync(string repoPath);
        Task<(bool Success, string Output)> StashApplyAsync(string repoPath);
        Task<int> GetStashCountAsync(string repoPath);
        Task<string?> GetTopStashDescriptionAsync(string repoPath);
        Task<string?> GetGitConfigValueAsync(string repoPath, string key, bool global);
        Task<(bool Success, string Output)> SetGitConfigValueAsync(string repoPath, string key, string value, bool global);
        Task<(bool Success, string Output)> UnsetLocalGitConfigValueAsync(string repoPath, string key);
        Task<(bool Success, string Output)> RevertCommitAsync(string repoPath, string commitHash);
        Task<(bool Success, string Output)> CherryPickCommitAsync(string repoPath, string commitHash);
        Task<(bool Success, string Output)> MergeAsync(string repoPath, string targetRef, bool squash = false, bool noFf = false);
        Task<(bool Success, string Output)> RebaseAsync(string repoPath, string targetRef);

        // Merge preview & conflict resolution
        Task<IReadOnlyList<GitCommit>> GetCommitsBetweenAsync(string repoPath, string fromRef, string toRef, int maxCount = 200);
        Task<IReadOnlyList<GitFileDiff>> GetDiffStatBetweenAsync(string repoPath, string fromRef, string toRef);
        Task<IReadOnlyList<MergeConflictFile>> GetConflictedFilesAsync(string repoPath);
        Task<ConflictMergeResult> GetConflictMergeAsync(string repoPath, string filePath, bool mineIsTheirsStage);
        Task<(bool Success, string Output)> CheckoutConflictSideAsync(string repoPath, string filePath, bool oursStage);
        Task<(bool Success, string Output)> RemoveConflictedFileAsync(string repoPath, string filePath);
        Task<(bool Success, string Output)> WriteWorkingTreeFileBytesAsync(string repoPath, string filePath, byte[] content);
        Task<(bool Success, string Output)> LaunchMergeToolAsync(string repoPath, string filePath);
        Task<(bool Success, string Output)> ConfigureKDiff3AsMergeToolAsync(string repoPath);
        Task<(bool Success, string Output)> AbortMergeAsync(string repoPath);
        Task<(bool Success, string Output)> ContinueMergeAsync(string repoPath);
        Task<(bool Success, string Output)> AbortRebaseAsync(string repoPath);
        Task<(bool Success, string Output)> ContinueRebaseAsync(string repoPath);
        Task<(bool Success, string Output)> ForcePushWithLeaseAsync(string repoPath);

        // Update-from-branch flow
        Task<(bool Success, string? StashHash, string Output)> StashPushAllAsync(string repoPath, string message);
        Task<IReadOnlyList<GitStashEntry>> GetStashesAsync(string repoPath);
        Task<(bool Success, string Output)> StashPopByHashAsync(string repoPath, string stashHash);
        Task<(bool Success, string Output)> DropStashByHashAsync(string repoPath, string stashHash);
        Task<(bool Success, string Output)> AbortStashPopAsync(string repoPath);
        Task<(FastForwardResult Result, string Output)> FastForwardBranchFromUpstreamAsync(string repoPath, string branchName);
        Task<bool> IsMergeOrRebaseInProgressAsync(string repoPath);
        Task<IReadOnlyList<string>> GetUntrackedOrigBackupsAsync(string repoPath, IEnumerable<string> conflictedPaths);
    }
}
