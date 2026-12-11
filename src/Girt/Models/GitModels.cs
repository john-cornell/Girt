using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Girt.Models
{
    public enum GitResetMode
    {
        Soft,  // Keeps changes staged in index & working tree
        Mixed, // Keeps changes in working tree, unstaged
        Hard   // Discards all changes, resets index & working tree
    }

    public enum GitIgnoreTarget
    {
        File,      // Ignore this exact path
        Extension, // Ignore *.ext for this file's extension
        Folder     // filePath is already the exact folder to ignore (caller picks the level)
    }

    public enum BranchAssociationMode
    {
        ShowAll,            // Display full commit graph without filtering
        DimBeyondTrunk,     // Dim everything except active branch down to trunk fork point (Branch -> Trunk fork)
        HideBeyondTrunk,    // Hide everything except active branch down to trunk fork point (Branch -> Trunk fork)
        DimUnrelated,       // Dim unrelated branch commits while keeping full trunk lineage
        HideUnrelated       // Hide unrelated branch commits while keeping full trunk lineage
    }

    public class GitWorkingFile
    {
        public string Path { get; set; } = string.Empty;
        public string? OldPath { get; set; }
        public bool IsStaged { get; set; }
        public FileStatusType Status { get; set; } = FileStatusType.Modified;

        public string DisplayName => string.IsNullOrEmpty(OldPath) || OldPath == Path 
            ? Path 
            : $"{OldPath} → {Path}";

        public string StatusBadge => Status switch
        {
            FileStatusType.Added => "A",
            FileStatusType.Deleted => "D",
            FileStatusType.Modified => "M",
            FileStatusType.Renamed => "R",
            _ => "U"
        };

        public string StatusColor => Status switch
        {
            FileStatusType.Added => "#10B981",
            FileStatusType.Deleted => "#EF4444",
            FileStatusType.Modified => "#F59E0B",
            FileStatusType.Renamed => "#6366F1",
            _ => "#9CA3AF"
        };

        // Every containing folder from the immediate parent up to the repo root, deepest
        // first - lets the "Add folder to .gitignore" submenu offer a level to ignore
        // instead of always guessing the immediate parent.
        public IReadOnlyList<string> AncestorFolders
        {
            get
            {
                var segments = Path.Replace('\\', '/').Split('/');
                var folders = new List<string>();
                for (var i = segments.Length - 1; i >= 1; i--)
                {
                    folders.Add(string.Join("/", segments, 0, i));
                }
                return folders;
            }
        }
    }

    public class WorkingTreeChanges
    {
        public List<GitWorkingFile> StagedFiles { get; set; } = new();
        public List<GitWorkingFile> UnstagedFiles { get; set; } = new();

        public int TotalCount => StagedFiles.Count + UnstagedFiles.Count;
        public bool HasStaged => StagedFiles.Count > 0;
        public bool HasUnstaged => UnstagedFiles.Count > 0;
    }

    public class GitRepoStatus
    {
        public int UncommittedCount { get; set; }
        public int AheadCount { get; set; }
        public int BehindCount { get; set; }
        public bool HasUpstream { get; set; }
        public string? UpstreamBranch { get; set; }

        public bool HasChangesToCommit => UncommittedCount > 0;
        public bool HasCommitsToPush => AheadCount > 0;

        // No upstream means the branch only exists locally. AheadCount is never computed then, so
        // "0 to push" would hide that the whole branch still needs pushing.
        public bool IsUnpublished => !HasUpstream;
        public bool HasCommitsToPull => BehindCount > 0;
    }

    public class GitBranch
    {
        public string Name { get; set; } = string.Empty;
        public string FullName { get; set; } = string.Empty;
        public bool IsCurrent { get; set; }
        public bool IsRemote { get; set; }
        public string? RemoteName { get; set; }
        public string? UpstreamName { get; set; }
        public string TipCommitHash { get; set; } = string.Empty;
        public string TipCommitSubject { get; set; } = string.Empty;
        public bool IsPinned { get; set; }

        public string DisplayName => IsRemote && !string.IsNullOrEmpty(RemoteName) && Name.StartsWith(RemoteName + "/")
            ? Name.Substring(RemoteName.Length + 1)
            : Name;
    }

    /// <summary>One node of a branch list grouped into folders by '/' in the branch name -
    /// either a folder header (no Branch, has Children) or a leaf branch (no Children). Bound
    /// to a real WPF TreeView via HierarchicalDataTemplate, so indentation/connector lines/
    /// expand-collapse chevrons come from the TreeView itself instead of being hand-computed.</summary>
    public class BranchTreeItem
    {
        public bool IsFolder { get; set; }
        public string DisplayName { get; set; } = string.Empty;
        public GitBranch? Branch { get; set; }
        public ObservableCollection<BranchTreeItem> Children { get; } = new();

        /// <summary>Folder rows only: full path from the tree root (e.g. "feature/BB-100"),
        /// used as the stable key for remembering expand state across tree rebuilds.</summary>
        public string FolderPath { get; set; } = string.Empty;
        private bool _isExpanded = true;
        public bool IsExpanded
        {
            get => _isExpanded;
            set
            {
                if (_isExpanded == value) return;
                _isExpanded = value;
                ExpandedChanged?.Invoke(this);
            }
        }

        /// <summary>Raised when the user expands/collapses this folder (via the TreeView's
        /// two-way binding), so the owner can remember it across rebuilds and restarts.</summary>
        public Action<BranchTreeItem>? ExpandedChanged { get; set; }

        /// <summary>Whether the Checkout button should show for this row - leaf branches only,
        /// and not the branch that's already checked out.</summary>
        public bool CanCheckout => !IsFolder && Branch?.IsCurrent != true;
    }

    public class GitCommit
    {
        public string Hash { get; set; } = string.Empty;
        public string ShortHash => Hash.Length >= 7 ? Hash.Substring(0, 7) : Hash;
        public List<string> ParentHashes { get; set; } = new();
        public string AuthorName { get; set; } = string.Empty;
        public string AuthorEmail { get; set; } = string.Empty;
        public DateTimeOffset Date { get; set; }
        public string RelativeDate { get; set; } = string.Empty;
        public string Subject { get; set; } = string.Empty;
        public string Body { get; set; } = string.Empty;
        public List<GitRefBadge> Refs { get; set; } = new();
        
        // Graph rendering metadata computed by GitGraphLayoutEngine
        public int RowIndex { get; set; }
        public int LaneIndex { get; set; }
        public string LaneColor { get; set; } = "#3B82F6";
        public List<GraphConnection> Connections { get; set; } = new();

        // Branch association & dimming state
        public bool IsAssociated { get; set; } = true;
        public bool IsDimmed { get; set; } = false;
        public double DisplayOpacity => IsDimmed ? 0.35 : 1.0;

        /// <summary>Whether this is the commit currently checked out - true if any of its ref
        /// badges is the HEAD decoration or the local branch matching the current branch (see
        /// GitCliService.ParseRefBadges). Drives the "you are here" marker in the commit graph
        /// and row highlight, similar to Git Extensions' green square + tinted row.</summary>
        public bool IsCurrentHead => Refs.Any(r => r.IsCurrentHead);

        // A commit's identity is its hash - every reload creates entirely new GitCommit
        // instances from a fresh `git log` parse, so reference equality would never recognize
        // "the same" commit across a refresh. Without this, SelectedCommit tracking (see
        // CommitHistoryViewModel.ApplyFilteredCommitsList) would reset to the top commit and
        // re-trigger a diff reload on every single refresh, including silent background ones.
        public override bool Equals(object? obj) => obj is GitCommit other && Hash == other.Hash;
        public override int GetHashCode() => Hash.GetHashCode();
    }

    public enum GitRefType
    {
        Head,
        LocalBranch,
        RemoteBranch,
        Tag
    }

    public class GitRefBadge
    {
        public string Name { get; set; } = string.Empty;
        public GitRefType RefType { get; set; }
        public bool IsCurrentHead { get; set; }

        public string BackgroundColor => RefType switch
        {
            GitRefType.Head => "#10B981", // Emerald
            GitRefType.LocalBranch => "#3B82F6", // Blue
            GitRefType.RemoteBranch => "#8B5CF6", // Purple
            GitRefType.Tag => "#F59E0B", // Amber
            _ => "#6B7280"
        };
    }

    public class GraphConnection
    {
        public int FromLane { get; set; }
        public int ToLane { get; set; }
        public int ToRowOffset { get; set; }
        public string Color { get; set; } = "#3B82F6";
        public bool IsPassThrough { get; set; }
    }

    public enum DiffLineType
    {
        Context,
        Added,
        Deleted,
        Header,
        CollapsedContext
    }

    public partial class DiffLine : ObservableObject
    {
        public DiffLineType Type { get; set; }
        public int? OldLineNumber { get; set; }
        public int? NewLineNumber { get; set; }
        public string Text { get; set; } = string.Empty;

        /// <summary>Only set on a CollapsedContext placeholder: the context lines it's hiding.</summary>
        public List<DiffLine>? HiddenLines { get; set; }

        /// <summary>
        /// Shared by a CollapsedContext placeholder and the lines it hides, so a collapsed
        /// section can be found and re-collapsed again after it's been expanded.
        /// </summary>
        public int? CollapseGroupId { get; set; }

        public bool CanToggleCollapse => Type == DiffLineType.CollapsedContext || CollapseGroupId.HasValue;

        /// <summary>Whether this line is (only) a single-line "//" comment, so the diff viewer
        /// can render it in a subtly muted variant of the line's Added/Deleted/unchanged color
        /// instead of the full code color.</summary>
        public bool IsCommentLine => Text.TrimStart().StartsWith("//");

        /// <summary>Selected for a line-level revert (see
        /// WorkingChangesViewModel.RevertSelectedLinesAsync / DiffParser.ReconstructFileContent)
        /// - only meaningful for Added/Deleted lines in an unstaged file's diff. Click-toggled
        /// from DiffViewerControl's code-behind.</summary>
        [ObservableProperty]
        private bool _isSelected;

        /// <summary>Contains the diff viewer's current search text. Set from
        /// DiffViewerControl's code-behind.</summary>
        [ObservableProperty]
        private bool _isSearchMatch;

        /// <summary>The match the diff viewer's search is currently sitting on.</summary>
        [ObservableProperty]
        private bool _isCurrentSearchMatch;
    }

    public enum FileStatusType
    {
        Modified,
        Added,
        Deleted,
        Renamed,
        Untracked
    }

    public class GitFileDiff
    {
        public string Path { get; set; } = string.Empty;
        public string? OldPath { get; set; }
        public FileStatusType Status { get; set; } = FileStatusType.Modified;
        public int Additions { get; set; }
        public int Deletions { get; set; }
        public List<DiffLine> Lines { get; set; } = new();

        public string DisplayName => string.IsNullOrEmpty(OldPath) || OldPath == Path 
            ? Path 
            : $"{OldPath} → {Path}";

        public string StatusBadge => Status switch
        {
            FileStatusType.Added => "A",
            FileStatusType.Deleted => "D",
            FileStatusType.Modified => "M",
            FileStatusType.Renamed => "R",
            _ => "U"
        };

        public string StatusColor => Status switch
        {
            FileStatusType.Added => "#10B981",
            FileStatusType.Deleted => "#EF4444",
            FileStatusType.Modified => "#F59E0B",
            FileStatusType.Renamed => "#6366F1",
            _ => "#9CA3AF"
        };

        public IReadOnlyList<string> AncestorFolders
        {
            get
            {
                var segments = Path.Replace('\\', '/').Split('/');
                var folders = new List<string>();
                for (var i = segments.Length - 1; i >= 1; i--)
                {
                    folders.Add(string.Join("/", segments, 0, i));
                }
                return folders;
            }
        }
    }

    /// <summary>One `git stash list` entry. Hash is the stable identity - stash@{n} indexes
    /// shift every time anything else is stashed or popped.</summary>
    public class GitStashEntry
    {
        public string Ref { get; set; } = string.Empty;
        public string Hash { get; set; } = string.Empty;
        public string Message { get; set; } = string.Empty;
    }

    public enum FastForwardResult
    {
        Updated,
        NoUpstream,
        Diverged,
        Failed
    }

    /// <summary>Which git operation the conflict editor is resolving - each one needs
    /// different finish/abort commands, and rebase swaps which index stage is "mine".</summary>
    public enum ConflictOperation
    {
        Merge,
        Rebase,
        StashPop
    }

    public enum MergeConflictType
    {
        BothModified,
        BothAdded,
        BothDeleted,
        AddedByUs,
        AddedByThem,
        DeletedByUs,
        DeletedByThem
    }

    /// <summary>One unmerged path reported by `git status` mid-conflict. `IsResolved` is
    /// mutable and observable so the conflict dialog's per-file checkmark and the
    /// enable/disable state of "Continue Merge" update live as files are staged, without
    /// rebuilding the whole list.</summary>
    public partial class MergeConflictFile : ObservableObject
    {
        public string Path { get; set; } = string.Empty;
        public MergeConflictType ConflictType { get; set; }

        [ObservableProperty]
        private bool _isResolved;

        // Known once the file has been opened in the editor
        [ObservableProperty]
        private int? _unresolvedCount;

        public string ConflictLabel => ConflictType switch
        {
            MergeConflictType.BothModified => "Both modified",
            MergeConflictType.BothAdded => "Both added",
            MergeConflictType.BothDeleted => "Both deleted",
            MergeConflictType.AddedByUs => "Added by us",
            MergeConflictType.AddedByThem => "Added by them",
            MergeConflictType.DeletedByUs => "Deleted by us",
            MergeConflictType.DeletedByThem => "Deleted by them",
            _ => "Conflict"
        };
    }
}
