using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Girt.Models;
using Girt.Services;
using Microsoft.Win32;

namespace Girt.ViewModels
{
    public enum ActiveViewMode
    {
        History,
        WorkingChanges
    }

    public partial class MainViewModel : ObservableObject
    {
        private readonly IGitService _gitService;
        private readonly RecentRepositoriesService _recentReposService;
        private readonly ThemeService _themeService;

        // Reads the version straight from the assembly (set by <Version> in Girt.csproj) instead
        // of a separately hardcoded string here - a third copy that silently went stale (window
        // title kept reporting 0.4.46 for several releases after the csproj had moved on).
        public static readonly string AppVersion =
            System.Reflection.Assembly.GetExecutingAssembly().GetName().Version is { } v
                ? $"{v.Major}.{v.Minor}.{v.Build}"
                : "0.0.0";

        [ObservableProperty]
        private string _repositoryPath = string.Empty;

        [ObservableProperty]
        private string _repositoryName = "No Repository Opened";

        [ObservableProperty]
        private string _currentBranch = "-";

        [ObservableProperty]
        private GitRepoStatus _repoStatus = new();

        // RepoStatus is reassigned wholesale rather than mutated (see UpdateRepoStatusLocally),
        // so UpstreamBranchShortName - a computed property derived from it, bound directly by
        // the branch-mismatch push dialog - needs its own notification or the dialog would show
        // whatever it evaluated to at startup (before the first real repo load) forever after.
        partial void OnRepoStatusChanged(GitRepoStatus value) => OnPropertyChanged(nameof(UpstreamBranchShortName));

        [ObservableProperty]
        private ActiveViewMode _currentView = ActiveViewMode.History;

        [ObservableProperty]
        private string _windowTitle = $"Girt v{AppVersion} - Modern Git Client";

        partial void OnRepositoryNameChanged(string value) => UpdateWindowTitle();
        partial void OnCurrentBranchChanged(string value)
        {
            UpdateWindowTitle();
            RefreshUpdateFromBranchName();
        }
        partial void OnRepositoryPathChanged(string value) => UpdateWindowTitle();

        private void UpdateWindowTitle()
        {
            WindowTitle = string.IsNullOrEmpty(RepositoryPath)
                ? $"Girt v{AppVersion} - Modern Git Client"
                : $"Girt v{AppVersion} - {RepositoryName} [{CurrentBranch}] ({RepositoryPath})";
        }

        [ObservableProperty]
        private bool _isLoading;

        // Set only around silent/background refreshes (see RefreshRepositorySilentlyAsync) -
        // drives a small, non-blocking status pill instead of the full busy overlay, since
        // those refreshes are real work (git process spawns, parsing, graph layout) that takes
        // genuine wall-clock time even off the UI thread. Without this there was no feedback at
        // all during a silent refresh - it just looked like nothing was happening.
        [ObservableProperty]
        private bool _isBackgroundBusy;

        public bool IsBusy => IsLoading || IsBackgroundBusy;

        partial void OnIsLoadingChanged(bool value) => OnPropertyChanged(nameof(IsBusy));
        partial void OnIsBackgroundBusyChanged(bool value) => OnPropertyChanged(nameof(IsBusy));

        // Off by default: an external change to .git only updates the pills. On: it triggers a
        // full silent refresh (graph, branch list, working changes included).
        [ObservableProperty]
        private bool _autoRefresh;

        partial void OnAutoRefreshChanged(bool value)
        {
            _themeService.SaveAutoRefresh(value);
        }

        // Applies to every diff view (commit detail, working tree, unpushed review) via each
        // ViewModel's injected getIgnoreWhitespace delegate - see their Get*DiffAsync calls.
        [ObservableProperty]
        private bool _ignoreWhitespaceInDiffs;

        partial void OnIgnoreWhitespaceInDiffsChanged(bool value)
        {
            _themeService.SaveIgnoreWhitespaceInDiffs(value);

            // Re-fetch whatever diff is currently on screen so the toggle feels immediate
            // instead of only applying the next time a file is clicked.
            _ = CommitDetail.RefreshDiffAsync();
            _ = WorkingChanges.RefreshDiffAsync();
            _ = UnpushedChanges.RefreshDiffAsync();
        }

        [ObservableProperty]
        private string _statusMessage = "Ready";

        [ObservableProperty]
        private bool _pushPillOpensReview;

        partial void OnPushPillOpensReviewChanged(bool value)
        {
            _themeService.SavePushPillOpensReview(value);
        }

        // Pull Choice Dialog State - shown only when the branch has diverged (commits on both
        // sides), since a plain `git pull` there silently creates a merge commit with no
        // warning. A clean fast-forward pull skips this and just happens.
        [ObservableProperty]
        private bool _isPullChoiceDialogOpen;

        // Create Branch Dialog State
        [ObservableProperty]
        private bool _isCreateBranchDialogOpen;

        [ObservableProperty]
        private string _newBranchName = string.Empty;

        // Reset HEAD Dialog State
        [ObservableProperty]
        private bool _isResetDialogOpen;

        [ObservableProperty]
        private string _resetTargetRef = "HEAD~1";

        [ObservableProperty]
        private string _resetTargetDescription = "Undo last commit (HEAD~1)";

        [ObservableProperty]
        private GitResetMode _resetMode = GitResetMode.Soft;

        // Merge Preview Dialog State - shown before a merge actually runs, so the user sees
        // what's about to happen (commits and files coming in) instead of just a bare
        // "are you sure?" prompt.
        [ObservableProperty]
        private bool _isMergePreviewDialogOpen;

        [ObservableProperty]
        private string _mergePreviewSourceDisplay = string.Empty;

        [ObservableProperty]
        private string _mergePreviewModeLabel = string.Empty;

        public ObservableCollection<GitCommit> MergePreviewCommits { get; } = new();
        public ObservableCollection<GitFileDiff> MergePreviewFiles { get; } = new();

        private string? _pendingMergeTargetRef;
        private bool _pendingMergeSquash;
        private bool _pendingMergeNoFf;

        // Merge Conflict Dialog State - shown when MergeAsync fails and `git status` reports
        // unmerged paths. Resolution itself happens in the user's own editor/merge tool
        // (external handoff, not an in-app 3-way editor) - this dialog's job is just to make
        // the conflicted files, and what each side actually changed, visible and trackable.
        [ObservableProperty]
        private bool _isMergeConflictDialogOpen;

        [ObservableProperty]
        private MergeConflictFile? _selectedConflictFile;

        [ObservableProperty]
        private bool _canContinueMerge;

        // The conflict dialog is shared by several producers (merge, pull, rebase pull, the
        // update-from-branch flow and its stash restore). Each leaves git in a different state
        // (mid-merge, mid-rebase, conflicted stash pop), so Abort/Continue need different
        // commands, and the title/button labels follow whichever one is active.
        private ConflictOperation _conflictOperation;

        // Every path that conflicted during this operation, across rebase steps too - used to
        // find the merge tool's .orig backups once it's finished.
        private readonly HashSet<string> _conflictedPathsThisOperation = new(StringComparer.OrdinalIgnoreCase);

        // StashPop only: the stash being restored, dropped once every file is resolved.
        private string? _conflictStashHash;

        // Update-from-branch only: the auto-stash to put back once the merge is finished or
        // aborted. Lives across Close, so closing the dialog mid-merge doesn't lose track of it.
        private string? _pendingAutoStashHash;

        // Branch names for each side, never "ours/theirs" - git swaps those during a rebase.
        [ObservableProperty]
        private string _conflictMineLabel = "Mine";

        [ObservableProperty]
        private string _conflictTheirsLabel = "Theirs";

        [ObservableProperty]
        private string _conflictProgressText = string.Empty;

        private void UpdateConflictProgress()
        {
            var resolved = MergeConflictFiles.Count(f => f.IsResolved);
            ConflictProgressText = $"{resolved} of {MergeConflictFiles.Count} file(s) resolved";
        }

        [ObservableProperty]
        private string _mergeConflictDialogTitle = "⚠ Merge Conflicts";

        [ObservableProperty]
        private string _continueMergeButtonLabel = "Continue Merge";

        [ObservableProperty]
        private string _abortMergeButtonLabel = "Abort Merge";

        public ObservableCollection<MergeConflictFile> MergeConflictFiles { get; } = new();
        public ConflictEditorViewModel ConflictEditor { get; }

        partial void OnSelectedConflictFileChanged(MergeConflictFile? oldValue, MergeConflictFile? newValue) =>
            _ = SwitchConflictFileAsync(newValue);

        // Push Rejected Dialog State - shown when a push fails specifically because the remote
        // has moved on (non-fast-forward), mirroring Git Extensions' "Pull latest changes from
        // remote repository" recovery prompt instead of just dumping the raw git error.
        [ObservableProperty]
        private bool _isPushRejectedDialogOpen;

        // No-Upstream Dialog State - shown when a push fails because the current branch has
        // never been pushed before and has nothing to push to, mirroring Git Extensions'
        // "Publish branch" prompt instead of just dumping the raw git error.
        [ObservableProperty]
        private bool _isPushNoUpstreamDialogOpen;

        // Branch-Name-Mismatch Dialog State - shown when a push fails because the current
        // branch's upstream is a differently-named branch (e.g. a feature branch that's tracking
        // origin/develop) - git itself suggests the two recovery commands this dialog offers as
        // buttons, instead of just dumping the raw "usage:"-style git error.
        [ObservableProperty]
        private bool _isPushBranchMismatchDialogOpen;

        public BranchListViewModel BranchList { get; }
        public CommitHistoryViewModel CommitHistory { get; }
        public CommitDetailViewModel CommitDetail { get; }
        public WorkingChangesViewModel WorkingChanges { get; }
        public UnpushedChangesViewModel UnpushedChanges { get; }
        public SettingsViewModel Settings { get; }

        [ObservableProperty]
        private bool _isSettingsDialogOpen;

        public ObservableCollection<string> RecentRepositories { get; } = new();

        public bool IsHistoryView => CurrentView == ActiveViewMode.History;
        public bool IsWorkingChangesView => CurrentView == ActiveViewMode.WorkingChanges;

        public MainViewModel(IGitService gitService, RecentRepositoriesService recentReposService, ThemeService themeService)
        {
            _gitService = gitService;
            _recentReposService = recentReposService;
            _themeService = themeService;

            BranchList = new BranchListViewModel(
                _gitService,
                () => RepositoryPath,
                OnBranchChangedAsync,
                _themeService.LoadGroupBranchesIntoFolders(),
                _themeService.SaveGroupBranchesIntoFolders,
                (busy, message) =>
                {
                    IsLoading = busy;
                    if (message != null) StatusMessage = message;
                },
                _themeService.LoadPinnedBranches,
                _themeService.SavePinnedBranches,
                _themeService.LoadBranchSidebarState,
                _themeService.SaveBranchSidebarState);
            CommitHistory = new CommitHistoryViewModel(_gitService, () => RepositoryPath, OnCommitSelected);
            ConflictEditor = new ConflictEditorViewModel(_gitService, () => RepositoryPath);
            CommitDetail = new CommitDetailViewModel(_gitService, () => RepositoryPath, () => IgnoreWhitespaceInDiffs);
            UnpushedChanges = new UnpushedChangesViewModel(_gitService, () => RepositoryPath, () => IgnoreWhitespaceInDiffs);
            WorkingChanges = new WorkingChangesViewModel(
                _gitService,
                () => RepositoryPath,
                OnWorkingChangesUpdatedAsync,
                _themeService.LoadPushAfterCommit(),
                _themeService.SavePushAfterCommit,
                (busy, message) =>
                {
                    IsLoading = busy;
                    if (message != null) StatusMessage = message;
                },
                () => IgnoreWhitespaceInDiffs);
            Settings = new SettingsViewModel(
                _gitService,
                () => RepositoryPath,
                _themeService.LoadMinimizeToTray(),
                _themeService.SaveMinimizeToTray,
                _themeService.LoadMinimizeOnClose(),
                _themeService.SaveMinimizeOnClose,
                _themeService.LoadFolderExpandOnSingleClick(),
                _themeService.SaveFolderExpandOnSingleClick,
                _themeService.LoadEnableTimingLogs(),
                _themeService.SaveEnableTimingLogs,
                _themeService.LoadOrigFileCleanup(),
                _themeService.SaveOrigFileCleanup,
                _themeService.LoadWatcherSkipFolders(),
                _themeService.SaveWatcherSkipFolders);
            Settings.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(SettingsViewModel.WatcherSkipFolders) && !string.IsNullOrEmpty(RepositoryPath))
                {
                    _ = LoadIgnoredNoisyDirNamesAsync(RepositoryPath);
                }
            };

            _pushPillOpensReview = _themeService.LoadPushPillOpensReview();
            _autoRefresh = _themeService.LoadAutoRefresh();
            _ignoreWhitespaceInDiffs = _themeService.LoadIgnoreWhitespaceInDiffs();

            // Hook branch selection change to update association view immediately, and bring
            // the branch's tip commit into view/selected in the graph - same as clicking a
            // commit directly, so picking a branch actually shows you something happened.
            BranchList.PropertyChanged += async (s, e) =>
            {
                if (e.PropertyName == nameof(BranchList.SelectedBranch) && BranchList.SelectedBranch != null)
                {
                    var selectedBranch = BranchList.SelectedBranch;
                    CommitHistory.SetBranches(BranchList.AllBranches, selectedBranch.Name);
                    await CommitHistory.ApplyFilterAsync();
                    CommitHistory.SelectBranchTip(selectedBranch);
                }
            };

            LoadRecentRepositories();
        }

        partial void OnCurrentViewChanged(ActiveViewMode value)
        {
            OnPropertyChanged(nameof(IsHistoryView));
            OnPropertyChanged(nameof(IsWorkingChangesView));
        }

        private void LoadRecentRepositories()
        {
            RecentRepositories.Clear();
            var list = _recentReposService.LoadRecentRepositories();
            foreach (var repo in list)
            {
                RecentRepositories.Add(repo);
            }
        }

        public async Task OpenRepositoryAsync(string directoryPath)
        {
            if (string.IsNullOrWhiteSpace(directoryPath)) return;

            IsLoading = true;
            StatusMessage = "Detecting Git repository...";

            try
            {
                var root = await _gitService.GetRepositoryRootAsync(directoryPath);
                if (string.IsNullOrEmpty(root))
                {
                    StatusMessage = "Selected folder is not a valid Git repository.";
                    MessageBox.Show("The selected folder is not inside a Git repository.", "Not a Git Repository", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                RepositoryPath = root;
                RepositoryName = Path.GetFileName(root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                _recentReposService.AddRepository(root);
                LoadRecentRepositories();
                var ensureConfigTask = _gitService.EnsureFastStatusConfigAsync(root);
                await Task.WhenAll(ensureConfigTask, LoadIgnoredNoisyDirNamesAsync(root));

                StartWatchingGitState(root);
                StartWatchingWorkingTree(root);

                await RefreshRepositoryAsync();
            }
            catch (Exception ex)
            {
                StatusMessage = $"Error: {ex.Message}";
            }
            finally
            {
                IsLoading = false;
            }
        }

        private readonly List<FileSystemWatcher> _gitStateWatchers = new();
        private Timer? _gitStateDebounceTimer;

        // Girt only otherwise learns about the repo's state from its own actions - if
        // something else (Git Extensions, the CLI, another tab) changes HEAD, Girt would
        // keep showing a stale current branch until the user hits F5. Watching HEAD closes
        // that gap. Git rewrites HEAD via a lock file + rename, so several fs events can
        // fire for one logical branch switch - "HEAD*" catches both HEAD and HEAD.lock.
        //
        // HEAD alone misses an external pull/merge that fast-forwards the *current* branch:
        // that only moves the branch's ref (refs/heads/<name> or packed-refs) and updates the
        // index, never touching the HEAD file itself. Watching "index" and "refs" (recursively,
        // for the ref files themselves) closes that gap too. All three feed the same debounce
        // timer, which coalesces the burst of events any single git operation produces into one
        // refresh.
        private void StartWatchingGitState(string repoRoot)
        {
            StopWatchingGitState();

            var gitDir = Path.Combine(repoRoot, ".git");
            if (!Directory.Exists(gitDir)) return;

            var headWatcher = new FileSystemWatcher(gitDir) { Filter = "HEAD*", NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName };
            var indexWatcher = new FileSystemWatcher(gitDir) { Filter = "index", NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName };
            _gitStateWatchers.Add(headWatcher);
            _gitStateWatchers.Add(indexWatcher);

            var refsDir = Path.Combine(gitDir, "refs");
            if (Directory.Exists(refsDir))
            {
                _gitStateWatchers.Add(new FileSystemWatcher(refsDir) { IncludeSubdirectories = true, NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName });
            }

            foreach (var watcher in _gitStateWatchers)
            {
                watcher.Changed += OnGitStateFileChanged;
                watcher.Created += OnGitStateFileChanged;
                watcher.Renamed += OnGitStateFileChanged;
                watcher.EnableRaisingEvents = true;
            }
        }

        private void StopWatchingGitState()
        {
            foreach (var watcher in _gitStateWatchers)
            {
                watcher.EnableRaisingEvents = false;
                watcher.Changed -= OnGitStateFileChanged;
                watcher.Created -= OnGitStateFileChanged;
                watcher.Renamed -= OnGitStateFileChanged;
                watcher.Dispose();
            }
            _gitStateWatchers.Clear();

            lock (_debounceLock)
            {
                _gitStateDebounceTimer?.Dispose();
                _gitStateDebounceTimer = null;
            }
        }

        // FileSystemWatcher raises events on thread-pool threads, several at once during a
        // burst - without a lock two of them can each dispose the "current" timer and create
        // their own, leaving an orphaned timer that still fires.
        private readonly object _debounceLock = new();

        private void OnGitStateFileChanged(object sender, FileSystemEventArgs e)
        {
            lock (_debounceLock)
            {
                _gitStateDebounceTimer?.Dispose();
                // ObservableProperty setters must run on the UI thread.
                _gitStateDebounceTimer = new Timer(
                    _ => Application.Current?.Dispatcher.InvokeAsync(RunGitStateRefreshAsync),
                    null, dueTime: 300, period: Timeout.Infinite);
            }
        }

        private bool _isGitStateRefreshInFlight;
        private bool _gitStateRefreshPending;

        private async Task RunGitStateRefreshAsync()
        {
            // Checked first on purpose: git status itself can rewrite .git/index (untracked
            // cache / stat refresh), so events that land while Girt's own command is running
            // look exactly like an external change. Treating them as pending would make every
            // refresh schedule another one, forever.
            if (IsLoading || JustRanOwnGitCommand()) return;

            // A change that lands between git calls of a refresh that's already running (e.g.
            // during its graph layout) is queued for one more pass instead of being dropped.
            if (_isGitStateRefreshInFlight)
            {
                _gitStateRefreshPending = true;
                return;
            }

            _isGitStateRefreshInFlight = true;
            try
            {
                do
                {
                    _gitStateRefreshPending = false;

                    // Something external changed .git - AutoRefresh decides how much to react:
                    // off (default), only the pills (ahead/behind/uncommitted/current branch)
                    // update, cheaply; on, it's a full silent refresh including the graph and
                    // branch list.
                    if (AutoRefresh)
                    {
                        await RefreshRepositorySilentlyAsync();
                    }
                    else
                    {
                        await RefreshPillsOnlyAsync();
                    }
                }
                while (_gitStateRefreshPending && !IsLoading);
            }
            finally
            {
                _isGitStateRefreshInFlight = false;
            }
        }

        // Stage/unstage/commit/etc. all write to .git/index (and sometimes refs), which this
        // watcher also monitors to catch external pulls - without this, every single-file stage
        // triggered a full extra RefreshRepositoryAsync on top of the operation's own already-
        // correct, lightweight update, because those quick actions don't set IsLoading. A recent
        // git command from GitCliService means the write almost certainly came from Girt itself.
        // IsCommandInFlight closes a real race on a slow command (git commit on a big repo can
        // take several seconds): git writes HEAD/index/refs well before the process exits, so a
        // watcher event can fire - and this check can run - while the command that caused it is
        // still running, before LastCommandCompletedUtc gets stamped. Without this, a background
        // refresh could fire mid-commit and race the commit's own post-success graph splice
        // (CommitHistory.PrependLocalCommitAsync), corrupting _allCommits with a duplicate entry.
        private bool JustRanOwnGitCommand()
        {
            return _gitService.IsCommandInFlight
                || DateTime.UtcNow - _gitService.LastCommandCompletedUtc < TimeSpan.FromMilliseconds(1000);
        }

        private FileSystemWatcher? _workingTreeWatcher;
        private Timer? _workingTreeDebounceTimer;

        // Covers file changes that never touch .git at all - e.g. editing a file in another
        // editor while the Changed Files view is open. Scoped to only actually refresh while
        // that view is visible, since a repo-wide recursive watcher fires constantly (builds,
        // IDEs touching timestamps, etc.) and a full working-changes reload isn't free.
        private void StartWatchingWorkingTree(string repoRoot)
        {
            StopWatchingWorkingTree();
            if (!Directory.Exists(repoRoot)) return;

            _workingTreeRoot = repoRoot;
            _workingTreeWatcher = new FileSystemWatcher(repoRoot)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.Size
            };
            _workingTreeWatcher.Changed += OnWorkingTreeFileChanged;
            _workingTreeWatcher.Created += OnWorkingTreeFileChanged;
            _workingTreeWatcher.Deleted += OnWorkingTreeFileChanged;
            _workingTreeWatcher.Renamed += OnWorkingTreeFileChanged;
            _workingTreeWatcher.EnableRaisingEvents = true;
        }

        private void StopWatchingWorkingTree()
        {
            if (_workingTreeWatcher != null)
            {
                _workingTreeWatcher.EnableRaisingEvents = false;
                _workingTreeWatcher.Changed -= OnWorkingTreeFileChanged;
                _workingTreeWatcher.Created -= OnWorkingTreeFileChanged;
                _workingTreeWatcher.Deleted -= OnWorkingTreeFileChanged;
                _workingTreeWatcher.Renamed -= OnWorkingTreeFileChanged;
                _workingTreeWatcher.Dispose();
                _workingTreeWatcher = null;
            }

            lock (_debounceLock)
            {
                _workingTreeDebounceTimer?.Dispose();
                _workingTreeDebounceTimer = null;
            }
        }

        // Build/restore output directories - a rebuild or NuGet restore can be thousands of
        // file touches in seconds on a big solution, each one otherwise a reason to re-run git
        // status. Only the ones git actually ignores in this repo get skipped (asked once, on
        // open, via GetIgnoredDirectoryNamesAsync) - so a tracked JS-monorepo `packages/` or a
        // tracked `bin/` scripts folder is still watched, while a gitignored NuGet `packages/`
        // isn't.
        // The candidate names come from Settings (WatcherSkipFolders, defaults in AppSettings),
        // re-checked whenever that list is edited.
        private int _ignoredDirsLoadVersion;

        private async Task LoadIgnoredNoisyDirNamesAsync(string root)
        {
            // Runs on every keystroke in the Settings box, so an older, slower check mustn't
            // land after a newer one
            var version = ++_ignoredDirsLoadVersion;
            var candidates = Settings.WatcherSkipFolders;
            if (candidates.Count == 0)
            {
                _ignoredNoisyDirNames = new HashSet<string>();
                _rootIgnoredNoisyDirNames = new HashSet<string>();
                return;
            }

            var ignoredDirsTask = _gitService.GetIgnoredDirectoryNamesAsync(root, candidates);
            var rootIgnoredDirsTask = _gitService.GetIgnoredDirectoryNamesAsync(root, candidates, atRepoRoot: true);
            await Task.WhenAll(ignoredDirsTask, rootIgnoredDirsTask);
            if (version != _ignoredDirsLoadVersion) return;
            _ignoredNoisyDirNames = await ignoredDirsTask;
            _rootIgnoredNoisyDirNames = await rootIgnoredDirsTask;
        }

        private IReadOnlySet<string> _ignoredNoisyDirNames = new HashSet<string>();

        // Names ignored only as a top-level folder (an anchored "/.scratch/" style rule)
        private IReadOnlySet<string> _rootIgnoredNoisyDirNames = new HashSet<string>();
        private string _workingTreeRoot = string.Empty;

        // Only looks at the path *below* the repo root - a repo that itself lives under e.g.
        // C:\packages\... or ...\bin\... would otherwise have every single event ignored.
        private bool ShouldIgnoreWorkingTreeEvent(string fullPath)
        {
            var relative = Path.GetRelativePath(_workingTreeRoot, fullPath);
            var segments = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (segments.Length > 1 && _rootIgnoredNoisyDirNames.Contains(segments[0])) return true;
            foreach (var segment in segments)
            {
                // .git's own churn (objects, logs, index, lock files) fires constantly during
                // any git operation and is already covered by the git-state watcher above.
                if (string.Equals(segment, ".git", StringComparison.OrdinalIgnoreCase)) return true;
                if (_ignoredNoisyDirNames.Contains(segment)) return true;
            }
            return false;
        }

        private bool _isWorkingTreeRefreshInFlight;
        private bool _workingTreeRefreshPending;

        private void OnWorkingTreeFileChanged(object sender, FileSystemEventArgs e)
        {
            if (ShouldIgnoreWorkingTreeEvent(e.FullPath)) return;

            lock (_debounceLock)
            {
                _workingTreeDebounceTimer?.Dispose();
                _workingTreeDebounceTimer = new Timer(
                    _ => Application.Current?.Dispatcher.InvokeAsync(RunWorkingTreeRefreshAsync),
                    null, dueTime: 400, period: Timeout.Infinite);
            }
        }

        private async Task RunWorkingTreeRefreshAsync()
        {
            if (IsLoading || !IsWorkingChangesView) return;

            // Checked before JustRanOwnGitCommand on purpose: the refresh's own git status call
            // never writes working-tree files (only .git, which is filtered out above), so an
            // edit that lands while it's running is a genuine outside change - queue one more
            // pass rather than letting "a command is in flight" swallow it.
            if (_isWorkingTreeRefreshInFlight)
            {
                _workingTreeRefreshPending = true;
                return;
            }

            if (JustRanOwnGitCommand()) return;

            _isWorkingTreeRefreshInFlight = true;
            try
            {
                do
                {
                    _workingTreeRefreshPending = false;
                    await WorkingChanges.LoadChangesAsync();

                    // LoadChangesAsync only refreshes WorkingChanges' own StagedFiles/
                    // UnstagedFiles - without this, editing a file externally (another
                    // editor, a build step) while looking at this tab updated the file list
                    // correctly but left the toolbar's "N to commit" pill (RepoStatus.
                    // UncommittedCount) showing whatever it was before, e.g. "0 to commit"
                    // next to a panel full of real unstaged files.
                    UpdateRepoStatusLocally(aheadDelta: 0);
                }
                while (_workingTreeRefreshPending && !IsLoading && IsWorkingChangesView);
            }
            finally
            {
                _isWorkingTreeRefreshInFlight = false;
            }
        }

        // Set only around refreshes the user explicitly asked for (F5, or as part of a longer
        // action like fetch/pull/push/checkout) - the busy overlay is appropriate there, since
        // the user is waiting on the result. Background refreshes triggered by the file
        // watchers go through RefreshRepositorySilentlyAsync instead, which does the same work
        // without it - a routine background sync shouldn't block the whole window.
        [RelayCommand]
        public async Task RefreshRepositoryAsync()
        {
            if (string.IsNullOrEmpty(RepositoryPath)) return;

            IsLoading = true;
            StatusMessage = "Refreshing repository...";

            try
            {
                // An explicit F5 is the user's "no, really, show me the real state" escape hatch -
                // always do the full commit reload rather than trusting the branch-tips fingerprint.
                await DoRefreshRepositoryAsync(allowSkipUnchangedCommits: false);
            }
            catch (Exception ex)
            {
                StatusMessage = $"Error refreshing: {ex.Message}";
            }
            finally
            {
                IsLoading = false;
            }
        }

        private async Task RefreshRepositorySilentlyAsync()
        {
            if (string.IsNullOrEmpty(RepositoryPath) || IsBackgroundBusy) return;

            IsBackgroundBusy = true;
            try
            {
                // A silent background refresh is triggered by *something* in .git changing, but
                // that isn't always something reachable from `git log --all` (a stash push, a
                // config write) - let it skip the expensive log walk and relayout when the
                // branch tips genuinely haven't moved.
                await DoRefreshRepositoryAsync(allowSkipUnchangedCommits: true);
            }
            catch
            {
                // Silent by design - a background sync failing shouldn't interrupt whatever
                // the user is doing. It'll just try again on the next detected change.
            }
            finally
            {
                IsBackgroundBusy = false;
            }
        }

        // Targeted, cheap refreshes for local actions where synthesizing the exact new state
        // locally isn't safe to do (reset can drop an arbitrary number of commits; merge/rebase
        // can introduce several) - these keep the pills (and, where relevant, working changes or
        // the branch list) accurate with 2-3 git calls instead of the full multi-part refresh.
        // The commit graph itself is the one thing left stale until F5 or AutoRefresh for these
        // specific actions - Commit and Revert are handled separately since a single new commit
        // *can* be spliced in locally (see CommitHistory.PrependLocalCommitAsync).
        // Deliberately doesn't set IsBackgroundBusy: that drives the visible "working"
        // indicator, which is meant for a real background sync, not a quick pill update.
        // Re-entrancy is handled by the caller (RunGitStateRefreshAsync).
        private async Task RefreshPillsOnlyAsync()
        {
            if (string.IsNullOrEmpty(RepositoryPath)) return;

            try
            {
                var statusTask = _gitService.GetRepoStatusAsync(RepositoryPath);
                var branchTask = _gitService.GetCurrentBranchAsync(RepositoryPath);
                await Task.WhenAll(statusTask, branchTask);
                RepoStatus = await statusTask;
                CurrentBranch = await branchTask ?? CurrentBranch;
            }
            catch
            {
                // Silent by design, same as RefreshRepositorySilentlyAsync.
            }
        }

        private async Task RefreshPillsAndWorkingChangesAsync()
        {
            if (string.IsNullOrEmpty(RepositoryPath)) return;
            try
            {
                var statusTask = _gitService.GetRepoStatusAsync(RepositoryPath);
                var workingChangesTask = WorkingChanges.LoadChangesAsync();
                await Task.WhenAll(statusTask, workingChangesTask);
                RepoStatus = await statusTask;
            }
            catch
            {
                // Silent by design, same as RefreshRepositorySilentlyAsync.
            }
        }

        private async Task RefreshPillsAndBranchesAsync()
        {
            if (string.IsNullOrEmpty(RepositoryPath)) return;
            try
            {
                var statusTask = _gitService.GetRepoStatusAsync(RepositoryPath);
                var branchListTask = BranchList.LoadBranchesAsync();
                await Task.WhenAll(statusTask, branchListTask);
                RepoStatus = await statusTask;
                RefreshUpdateFromBranchName();
            }
            catch
            {
                // Silent by design, same as RefreshRepositorySilentlyAsync.
            }
        }

        private async Task DoRefreshRepositoryAsync(bool allowSkipUnchangedCommits)
        {
            var branchTask = _gitService.GetCurrentBranchAsync(RepositoryPath);
            var statusTask = _gitService.GetRepoStatusAsync(RepositoryPath);
            var branchListTask = BranchList.LoadBranchesAsync();
            var workingChangesTask = WorkingChanges.LoadChangesAsync();
            // Runs alongside the others, so it adds no wall-clock time to the refresh.
            var refsTask = _gitService.GetRefsFingerprintAsync(RepositoryPath);

            await Task.WhenAll(branchTask, statusTask, branchListTask, workingChangesTask, refsTask);

            CurrentBranch = await branchTask ?? "-";
            RepoStatus = await statusTask;
            CommitHistory.SetBranches(BranchList.AllBranches, CurrentBranch);
            RefreshUpdateFromBranchName();
            await RefreshOrphanedAutoStashAsync();

            // show-ref gives HEAD's hash but not which branch it's on - switching between two
            // branches at the same commit only moves the graph's "HEAD ->" label, so the branch
            // name is part of the fingerprint too.
            var refs = await refsTask;
            var refsFingerprint = string.IsNullOrEmpty(refs) ? null : $"{CurrentBranch}\n{refs}";
            await CommitHistory.LoadCommitsAsync(refsFingerprint, allowSkipUnchangedCommits);

            StatusMessage = $"Loaded {CommitHistory.FilteredCommits.Count} commits, {RepoStatus.UncommittedCount} uncommitted changes.";
        }

        [RelayCommand]
        public void ShowHistoryView()
        {
            CurrentView = ActiveViewMode.History;
        }

        [RelayCommand]
        public async Task ShowWorkingChangesViewAsync()
        {
            CurrentView = ActiveViewMode.WorkingChanges;
            await WorkingChanges.LoadChangesAsync();
            UpdateRepoStatusLocally(aheadDelta: 0);
        }

        // Overridable so tests can auto-confirm without popping a real MessageBox - see
        // WorkingChangesViewModel.ConfirmStashAction for the same pattern; production code
        // never sets this and gets the real Yes/No dialog.
        public Func<string, bool> ConfirmNothingToPushAction { get; set; } =
            message => MessageBox.Show(message, "Nothing To Push", MessageBoxButton.YesNo, MessageBoxImage.Information) == MessageBoxResult.Yes;

        [RelayCommand]
        public async Task PushAsync()
        {
            if (string.IsNullOrEmpty(RepositoryPath)) return;

            // `git push` with nothing ahead just reports "Everything up-to-date" - not an
            // error, but if there are uncommitted changes lying around, that "success" pushed
            // literally none of the user's actual work, which reads exactly like a failure.
            // Only trust AheadCount for this when there's an upstream to compare against - a
            // brand-new local branch with no upstream yet has real commits worth pushing even
            // though AheadCount is never computed for it.
            if (RepoStatus?.HasUpstream == true && !RepoStatus.HasCommitsToPush && RepoStatus.HasChangesToCommit)
            {
                var message = $"There's nothing to push yet - you have {RepoStatus.UncommittedCount} uncommitted change(s).\n\nStage them now so you can write a commit message?";
                if (ConfirmNothingToPushAction(message))
                {
                    // Land on Working Changes with everything already staged - all that's left
                    // is typing a commit message, not a second manual "stage all" click.
                    await ShowWorkingChangesViewAsync();
                    await WorkingChanges.StageAllAsync();
                }

                return;
            }

            IsLoading = true;
            StatusMessage = "Pushing commits to remote...";

            try
            {
                var (success, output) = await _gitService.PushAsync(RepositoryPath);
                if (success)
                {
                    await RefreshRepositoryAsync();
                    StatusMessage = "Push successful!";
                }
                else if (IsNonFastForwardRejection(output))
                {
                    IsPushRejectedDialogOpen = true;
                    StatusMessage = "Push rejected - the remote has commits you don't have locally.";
                }
                else if (IsNoUpstreamRejection(output))
                {
                    IsPushNoUpstreamDialogOpen = true;
                    StatusMessage = "This branch doesn't exist on the remote yet.";
                }
                else if (IsUpstreamBranchNameMismatch(output))
                {
                    IsPushBranchMismatchDialogOpen = true;
                    StatusMessage = "This branch's upstream has a different name.";
                }
                else
                {
                    MessageBox.Show($"Push failed:\n{output}", "Git Push Error", MessageBoxButton.OK, MessageBoxImage.Error);
                }
            }
            finally
            {
                IsLoading = false;
            }
        }

        private static bool IsNonFastForwardRejection(string output) =>
            output.Contains("[rejected]") && (output.Contains("fetch first") || output.Contains("non-fast-forward"));

        private static bool IsNoUpstreamRejection(string output) =>
            output.Contains("has no upstream branch");

        private static bool IsUpstreamBranchNameMismatch(string output) =>
            output.Contains("The upstream branch of your current branch does not match");

        // "origin/develop" -> "develop" - RepoStatus.UpstreamBranch always comes back
        // remote-qualified (see GitCliService.GetRepoStatusAsync's `rev-parse --abbrev-ref @{u}`),
        // but `git push origin HEAD:<name>` wants just the branch name on the remote side.
        public string? UpstreamBranchShortName
        {
            get
            {
                var upstream = RepoStatus?.UpstreamBranch;
                if (string.IsNullOrEmpty(upstream)) return upstream;
                var slashIndex = upstream.IndexOf('/');
                return slashIndex >= 0 ? upstream[(slashIndex + 1)..] : upstream;
            }
        }

        [RelayCommand]
        public void CancelPushRejectedDialog() => IsPushRejectedDialogOpen = false;

        [RelayCommand]
        public void CancelPushNoUpstreamDialog() => IsPushNoUpstreamDialogOpen = false;

        [RelayCommand]
        public void CancelPushBranchMismatchDialog() => IsPushBranchMismatchDialogOpen = false;

        // Option 1 from git's own suggestion: push HEAD to the differently-named branch that's
        // already configured as upstream, leaving the tracking relationship as-is.
        [RelayCommand]
        public async Task ConfirmPushToUpstreamBranchAsync()
        {
            IsPushBranchMismatchDialogOpen = false;
            if (string.IsNullOrEmpty(RepositoryPath)) return;

            var upstreamShortName = UpstreamBranchShortName;
            if (string.IsNullOrEmpty(upstreamShortName)) return;

            IsLoading = true;
            StatusMessage = $"Pushing to '{upstreamShortName}'...";
            try
            {
                var (success, output) = await _gitService.PushToUpstreamBranchAsync(RepositoryPath, upstreamShortName);
                if (success)
                {
                    await RefreshRepositoryAsync();
                    StatusMessage = "Push successful!";
                }
                else
                {
                    MessageBox.Show($"Push failed:\n{output}", "Git Push Error", MessageBoxButton.OK, MessageBoxImage.Error);
                }
            }
            finally
            {
                IsLoading = false;
            }
        }

        // Option 2 from git's own suggestion: push HEAD to a new branch of the same name on the
        // remote instead, and make that the branch's upstream going forward - same recovery as
        // the "no upstream yet" case, since the net effect (same-named remote branch, tracked)
        // is identical.
        [RelayCommand]
        public async Task ConfirmPushToSameNameBranchAsync()
        {
            IsPushBranchMismatchDialogOpen = false;
            if (string.IsNullOrEmpty(RepositoryPath)) return;

            IsLoading = true;
            StatusMessage = $"Publishing branch '{CurrentBranch}' to origin...";
            try
            {
                var (success, output) = await _gitService.PushSetUpstreamAsync(RepositoryPath, CurrentBranch);
                if (success)
                {
                    await RefreshRepositoryAsync();
                    StatusMessage = "Push successful!";
                }
                else
                {
                    MessageBox.Show($"Push failed:\n{output}", "Git Push Error", MessageBoxButton.OK, MessageBoxImage.Error);
                }
            }
            finally
            {
                IsLoading = false;
            }
        }

        [RelayCommand]
        public async Task ConfirmPushSetUpstreamAsync()
        {
            IsPushNoUpstreamDialogOpen = false;
            if (string.IsNullOrEmpty(RepositoryPath)) return;

            IsLoading = true;
            StatusMessage = $"Publishing branch '{CurrentBranch}' to origin...";
            try
            {
                var (success, output) = await _gitService.PushSetUpstreamAsync(RepositoryPath, CurrentBranch);
                if (success)
                {
                    await RefreshRepositoryAsync();
                    StatusMessage = "Push successful!";
                }
                else
                {
                    MessageBox.Show($"Push failed:\n{output}", "Git Push Error", MessageBoxButton.OK, MessageBoxImage.Error);
                }
            }
            finally
            {
                IsLoading = false;
            }
        }

        [RelayCommand]
        public async Task ConfirmPushRejectedPullMergeAsync()
        {
            IsPushRejectedDialogOpen = false;
            await PullThenPushAsync(rebase: false);
        }

        [RelayCommand]
        public async Task ConfirmPushRejectedPullRebaseAsync()
        {
            IsPushRejectedDialogOpen = false;
            await PullThenPushAsync(rebase: true);
        }

        private async Task PullThenPushAsync(bool rebase)
        {
            // Only retry the push once the pull actually landed clean - a conflict leaves the
            // conflict dialog open instead, and pushing a half-resolved merge/rebase would be
            // wrong, so this must not fire in that case.
            var pulled = await DoPullAsync(rebase);
            if (pulled)
            {
                await PushAsync();
            }
        }

        [RelayCommand]
        public async Task ConfirmForcePushWithLeaseAsync()
        {
            IsPushRejectedDialogOpen = false;
            if (string.IsNullOrEmpty(RepositoryPath)) return;

            var result = MessageBox.Show(
                "Force push with lease overwrites the remote branch with your local history.\n\n" +
                "Unlike a plain force push, this fails safely if someone else has pushed since your last fetch - " +
                "but it will still discard whatever they pushed if you proceed anyway.\n\nForce push now?",
                "Force Push With Lease",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);

            if (result != MessageBoxResult.Yes) return;

            IsLoading = true;
            StatusMessage = "Force pushing with lease...";
            try
            {
                var (success, output) = await _gitService.ForcePushWithLeaseAsync(RepositoryPath);
                if (success)
                {
                    await RefreshRepositoryAsync();
                    StatusMessage = "Force push successful!";
                }
                else
                {
                    MessageBox.Show($"Force push failed:\n{output}", "Git Push Error", MessageBoxButton.OK, MessageBoxImage.Error);
                }
            }
            finally
            {
                IsLoading = false;
            }
        }

        [RelayCommand]
        public async Task PushFromReviewAsync()
        {
            await PushAsync();
            UnpushedChanges.Close();
        }

        private const int RecentBranchLimit = 10;

        // Local branches that still exist, most recently checked out first, excluding the
        // current one. Read on demand (dropdown open) rather than on every refresh.
        public async Task<IReadOnlyList<string>> GetRecentBranchesAsync()
        {
            if (string.IsNullOrEmpty(RepositoryPath)) return Array.Empty<string>();

            var recent = await _gitService.GetRecentlyCheckedOutBranchesAsync(RepositoryPath);
            var localBranches = new HashSet<string>(
                BranchList.AllBranches.Where(b => !b.IsRemote).Select(b => b.Name),
                StringComparer.Ordinal);

            return recent
                .Where(name => localBranches.Contains(name) && name != CurrentBranch)
                .Take(RecentBranchLimit)
                .ToList();
        }

        [RelayCommand]
        public async Task SwitchToBranchAsync(string? branchName)
        {
            if (string.IsNullOrEmpty(branchName)) return;
            var branch = BranchList.AllBranches.FirstOrDefault(b => !b.IsRemote && b.Name == branchName);
            if (branch == null) return;
            await BranchList.CheckoutBranchAsync(branch);
        }

        [RelayCommand]
        public void OpenGitBash()
        {
            if (string.IsNullOrEmpty(RepositoryPath)) return;

            var gitBash = FindGitBash();
            if (gitBash == null)
            {
                StatusMessage = "Couldn't find git-bash.exe - is Git for Windows installed?";
                return;
            }

            try
            {
                // --cd rather than WorkingDirectory: CreateProcess rejects UNC paths (repos opened
                // from WSL or a network share) as a working directory, but git-bash handles them.
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = gitBash,
                    Arguments = $"--cd=\"{RepositoryPath}\"",
                    UseShellExecute = false
                });
            }
            catch (Exception ex)
            {
                StatusMessage = $"Couldn't open Git Bash: {ex.Message}";
            }
        }

        // git.exe on PATH lives in <install>\cmd, <install>\bin or <install>\mingw64\bin;
        // git-bash.exe sits in <install>. Fall back to the default install locations.
        private static string? FindGitBash()
        {
            var pathDirs = (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
                .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);

            foreach (var rawDir in pathDirs)
            {
                var dir = rawDir.Trim('"');
                try
                {
                    if (!File.Exists(Path.Combine(dir, "git.exe"))) continue;
                    for (var current = new DirectoryInfo(dir); current != null; current = current.Parent)
                    {
                        var candidate = Path.Combine(current.FullName, "git-bash.exe");
                        if (File.Exists(candidate)) return candidate;
                    }
                }
                catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
                {
                    // Malformed or inaccessible PATH entry - skip it.
                }
            }

            foreach (var root in new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs")
            })
            {
                if (string.IsNullOrEmpty(root)) continue;
                var candidate = Path.Combine(root, "Git", "git-bash.exe");
                if (File.Exists(candidate)) return candidate;
            }

            return null;
        }

        [RelayCommand]
        public void ToggleReviewBeforePush()
        {
            PushPillOpensReview = !PushPillOpensReview;
        }

        [RelayCommand]
        public async Task PushPillClickedAsync()
        {
            // Nothing to review against yet, publishing is the only thing to do
            if (RepoStatus is { IsUnpublished: true })
            {
                await PushAsync();
                return;
            }

            if (PushPillOpensReview)
            {
                await UnpushedChanges.OpenAsync();
            }
            else
            {
                await PushAsync();
            }
        }

        [RelayCommand]
        public async Task PullAsync()
        {
            if (string.IsNullOrEmpty(RepositoryPath)) return;

            // Diverged (commits on both sides) means a plain pull silently creates a merge
            // commit with no warning - offer the choice instead. A clean fast-forward pull
            // (nothing local to lose) just happens, same as before.
            if (RepoStatus?.HasUpstream == true && RepoStatus.AheadCount > 0 && RepoStatus.BehindCount > 0)
            {
                IsPullChoiceDialogOpen = true;
                return;
            }

            await DoPullAsync(rebase: false);
        }

        [RelayCommand]
        public async Task ConfirmPullMergeAsync()
        {
            IsPullChoiceDialogOpen = false;
            await DoPullAsync(rebase: false);
        }

        [RelayCommand]
        public async Task ConfirmPullRebaseAsync()
        {
            IsPullChoiceDialogOpen = false;
            await DoPullAsync(rebase: true);
        }

        [RelayCommand]
        public void CancelPullChoiceDialog()
        {
            IsPullChoiceDialogOpen = false;
        }

        // Returns whether the pull landed clean - false both for a hard failure and for a
        // conflict (which opens the conflict dialog instead of failing outright), so callers
        // that chain more work after a pull (see PullThenPushAsync) only proceed on a real
        // success.
        private async Task<bool> DoPullAsync(bool rebase)
        {
            IsLoading = true;
            StatusMessage = rebase ? "Pulling (rebase) from remote..." : "Pulling commits from remote...";

            try
            {
                var (success, output) = await _gitService.PullAsync(RepositoryPath, rebase);
                if (success)
                {
                    await RefreshRepositoryAsync();
                    StatusMessage = "Pull successful!";
                    return true;
                }

                // `git pull` is fetch+merge (or fetch+rebase) under the hood, so it can conflict
                // exactly like an explicit merge - route it through the same conflict dialog
                // instead of just dumping the raw git error, remembering which operation is
                // actually in progress so Abort/Continue run the right underlying commands.
                var conflicts = await _gitService.GetConflictedFilesAsync(RepositoryPath);
                if (conflicts.Count > 0)
                {
                    var incoming = RepoStatus?.UpstreamBranch is { Length: > 0 } upstream ? upstream : "remote";
                    OpenConflictDialog(rebase ? ConflictOperation.Rebase : ConflictOperation.Merge, conflicts, CurrentBranch, incoming);
                    StatusMessage = $"{(rebase ? "Rebase" : "Pull")} stopped - {conflicts.Count} file(s) have conflicts.";
                }
                else
                {
                    MessageBox.Show($"Pull failed:\n{output}", "Git Pull Error", MessageBoxButton.OK, MessageBoxImage.Error);
                }

                return false;
            }
            finally
            {
                IsLoading = false;
            }
        }

        [RelayCommand]
        public async Task FetchAllAsync()
        {
            if (string.IsNullOrEmpty(RepositoryPath)) return;

            IsLoading = true;
            StatusMessage = "Fetching all remotes...";

            try
            {
                // BranchList.FetchAllAsync already triggers a full RefreshRepositoryAsync (via
                // the onBranchChanged callback) once the fetch succeeds - calling it again here
                // duplicated every piece of refresh work (branches, status, commits, working
                // changes) on every single fetch, which is why fetch/refresh felt so slow.
                await BranchList.FetchAllAsync();
            }
            finally
            {
                IsLoading = false;
            }
        }

        [RelayCommand]
        public async Task OpenFolderPickerAsync()
        {
            var dialog = new OpenFolderDialog
            {
                Title = "Select Git Repository Directory"
            };

            if (dialog.ShowDialog() == true)
            {
                await OpenRepositoryAsync(dialog.FolderName);
            }
        }

        [RelayCommand]
        public async Task OpenRecentRepositoryAsync(string path)
        {
            if (!string.IsNullOrEmpty(path))
            {
                await OpenRepositoryAsync(path);
            }
        }

        [RelayCommand]
        public void ToggleTheme()
        {
            _themeService.ToggleTheme();
        }

        [RelayCommand]
        public async Task OpenSettingsAsync()
        {
            IsSettingsDialogOpen = true;
            await Settings.LoadGitIdentityAsync();
            await Settings.LoadMergeToolSettingsAsync();
        }

        [RelayCommand]
        public void CloseSettingsDialog()
        {
            IsSettingsDialogOpen = false;
        }

        // ================= CLIPBOARD COPY COMMANDS =================
        // Retry-on-transient-failure logic lives in ClipboardHelper.TrySetText (shared with
        // DiffViewerControl's "Copy Line(s)" - see that class for why the retry matters).

        [RelayCommand]
        public void CopyCommitSha(object? parameter)
        {
            var hash = (parameter as GitCommit)?.Hash ?? CommitHistory.SelectedCommit?.Hash;
            if (!string.IsNullOrEmpty(hash))
            {
                StatusMessage = ClipboardHelper.TrySetText(hash)
                    ? $"Copied SHA {hash[..Math.Min(7, hash.Length)]} to clipboard."
                    : "Could not copy to clipboard - it's in use by another app. Try again.";
            }
        }

        [RelayCommand]
        public void CopyCommitShortSha(object? parameter)
        {
            var shortHash = (parameter as GitCommit)?.ShortHash ?? CommitHistory.SelectedCommit?.ShortHash;
            if (!string.IsNullOrEmpty(shortHash))
            {
                StatusMessage = ClipboardHelper.TrySetText(shortHash)
                    ? $"Copied SHA {shortHash} to clipboard."
                    : "Could not copy to clipboard - it's in use by another app. Try again.";
            }
        }

        [RelayCommand]
        public void CopyCommitMessage(object? parameter)
        {
            var msg = (parameter as GitCommit)?.Subject ?? CommitHistory.SelectedCommit?.Subject;
            if (!string.IsNullOrEmpty(msg))
            {
                StatusMessage = ClipboardHelper.TrySetText(msg)
                    ? "Copied commit message to clipboard."
                    : "Could not copy to clipboard - it's in use by another app. Try again.";
            }
        }

        [RelayCommand]
        public void CopyCommitAuthor(object? parameter)
        {
            var commit = (parameter as GitCommit) ?? CommitHistory.SelectedCommit;
            if (commit != null)
            {
                var text = string.IsNullOrEmpty(commit.AuthorEmail)
                    ? commit.AuthorName
                    : $"{commit.AuthorName} <{commit.AuthorEmail}>";
                StatusMessage = ClipboardHelper.TrySetText(text)
                    ? $"Copied author '{text}' to clipboard."
                    : "Could not copy to clipboard - it's in use by another app. Try again.";
            }
        }

        [RelayCommand]
        public void CopyBranchName(object? parameter)
        {
            var name = (parameter as GitBranch)?.Name ?? (parameter as string) ?? CurrentBranch;
            if (!string.IsNullOrEmpty(name))
            {
                StatusMessage = ClipboardHelper.TrySetText(name)
                    ? $"Copied branch name '{name}' to clipboard."
                    : "Could not copy to clipboard - it's in use by another app. Try again.";
            }
        }

        // ================= REVERT & CHERRY-PICK =================
        [RelayCommand]
        public async Task RevertCommitAsync(object? parameter)
        {
            var commit = (parameter as GitCommit) ?? CommitHistory.SelectedCommit;
            if (commit == null || string.IsNullOrEmpty(RepositoryPath)) return;

            var result = MessageBox.Show(
                $"Are you sure you want to revert commit {commit.ShortHash}?\n\nSubject: {commit.Subject}\nAuthor: {commit.AuthorName}\n\nThis will create a new revert commit on branch '{CurrentBranch}'.",
                "Revert Commit",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);

            if (result != MessageBoxResult.Yes) return;

            // Local-only and quick - no busy overlay, same as commit/reset/cherry-pick.
            StatusMessage = $"Reverting commit {commit.ShortHash}...";

            var (success, output) = await _gitService.RevertCommitAsync(RepositoryPath, commit.Hash);
            if (success)
            {
                // A revert is itself a new commit - same local-splice treatment as a manual
                // commit rather than any kind of reload.
                var latest = await _gitService.GetCommitsAsync(RepositoryPath, maxCount: 1);
                if (latest.Count > 0)
                {
                    await CommitHistory.PrependLocalCommitAsync(latest[0]);
                }
                UpdateRepoStatusLocally(aheadDelta: RepoStatus.HasUpstream ? 1 : 0);
                StatusMessage = $"Reverted commit {commit.ShortHash} successfully.";
            }
            else
            {
                MessageBox.Show($"Failed to revert commit:\n{output}", "Revert Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        [RelayCommand]
        public async Task CherryPickCommitAsync(object? parameter)
        {
            var commit = (parameter as GitCommit) ?? CommitHistory.SelectedCommit;
            if (commit == null || string.IsNullOrEmpty(RepositoryPath)) return;

            var result = MessageBox.Show(
                $"Cherry-pick commit {commit.ShortHash} onto current branch '{CurrentBranch}'?\n\nSubject: {commit.Subject}\nAuthor: {commit.AuthorName}\n\nThis applies the change as a local, uncommitted change - you'll review and commit it yourself, same as any other edit.",
                "Cherry-Pick Commit",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);

            if (result != MessageBoxResult.Yes) return;

            // Local-only (--no-commit) and quick - no busy overlay, same as commit/reset.
            StatusMessage = $"Cherry-picking commit {commit.ShortHash}...";

            var (success, output) = await _gitService.CherryPickCommitAsync(RepositoryPath, commit.Hash);
            if (success)
            {
                // --no-commit lands the change as staged/uncommitted - the working tree is what
                // actually needs to be accurate here, not the (unchanged) commit graph.
                await RefreshPillsAndWorkingChangesAsync();
                StatusMessage = $"Cherry-picked commit {commit.ShortHash} - review and commit when ready.";
                await ShowWorkingChangesViewAsync();
            }
            else
            {
                MessageBox.Show($"Failed to cherry-pick commit:\n{output}", "Cherry-Pick Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        // ================= MERGE & REBASE =================
        [RelayCommand]
        public async Task MergeIntoCurrentBranchAsync(object? parameter)
        {
            await ExecuteMergeAsync(parameter, squash: false, noFf: false);
        }

        [RelayCommand]
        public async Task MergeSquashIntoCurrentBranchAsync(object? parameter)
        {
            await ExecuteMergeAsync(parameter, squash: true, noFf: false);
        }

        [RelayCommand]
        public async Task MergeNoFfIntoCurrentBranchAsync(object? parameter)
        {
            await ExecuteMergeAsync(parameter, squash: false, noFf: true);
        }

        // Gathers what a merge would actually do (incoming commits, changed files) and opens
        // the preview dialog for confirmation - replaces the previous bare Yes/No prompt, which
        // gave no idea what was about to land.
        private async Task ExecuteMergeAsync(object? parameter, bool squash, bool noFf)
        {
            var targetRef = parameter switch
            {
                GitCommit c => c.Hash,
                GitBranch b => b.Name,
                string s => s,
                _ => CommitHistory.SelectedCommit?.Hash
            };

            if (string.IsNullOrEmpty(targetRef) || string.IsNullOrEmpty(RepositoryPath)) return;

            var targetDisplay = parameter switch
            {
                GitCommit c => $"commit {c.ShortHash} ({c.Subject})",
                GitBranch b => $"branch '{b.DisplayName}'",
                _ => targetRef
            };

            _pendingMergeTargetRef = targetRef;
            _pendingMergeSquash = squash;
            _pendingMergeNoFf = noFf;

            MergePreviewSourceDisplay = targetDisplay;
            MergePreviewModeLabel = squash ? "Squash" : noFf ? "No Fast-Forward" : "Default";

            MergePreviewCommits.Clear();
            MergePreviewFiles.Clear();

            var commitsTask = _gitService.GetCommitsBetweenAsync(RepositoryPath, "HEAD", targetRef);
            var filesTask = _gitService.GetDiffStatBetweenAsync(RepositoryPath, "HEAD", targetRef);
            await Task.WhenAll(commitsTask, filesTask);

            foreach (var commit in await commitsTask) MergePreviewCommits.Add(commit);
            foreach (var file in await filesTask) MergePreviewFiles.Add(file);

            IsMergePreviewDialogOpen = true;
        }

        [RelayCommand]
        public void CancelMergePreviewDialog()
        {
            IsMergePreviewDialogOpen = false;
            _pendingMergeTargetRef = null;
        }

        [RelayCommand]
        public async Task ConfirmMergeAsync()
        {
            var targetRef = _pendingMergeTargetRef;
            IsMergePreviewDialogOpen = false;
            if (string.IsNullOrEmpty(targetRef) || string.IsNullOrEmpty(RepositoryPath)) return;

            // Local-only - no busy overlay, same as commit/reset/cherry-pick/revert.
            StatusMessage = $"Merging {targetRef} into {CurrentBranch}...";

            var (success, output) = await _gitService.MergeAsync(RepositoryPath, targetRef, _pendingMergeSquash, _pendingMergeNoFf);
            _pendingMergeTargetRef = null;

            if (success)
            {
                // A merge can introduce any number of commits from the other side - not safe to
                // splice locally like a single new commit, so the graph is the one thing left
                // stale here until F5/AutoRefresh. Working tree and pills still update.
                await RefreshPillsAndWorkingChangesAsync();
                StatusMessage = "Merged successfully.";
                return;
            }

            var conflicts = await _gitService.GetConflictedFilesAsync(RepositoryPath);
            if (conflicts.Count > 0)
            {
                // A commit merge has no branch name, so show its short hash instead
                var incoming = targetRef.Length == 40 && targetRef.All(Uri.IsHexDigit) ? targetRef[..8] : targetRef;
                OpenConflictDialog(ConflictOperation.Merge, conflicts, CurrentBranch, incoming);
                StatusMessage = $"Merge stopped - {conflicts.Count} file(s) have conflicts.";
            }
            else
            {
                MessageBox.Show($"Merge failed:\n{output}", "Merge Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }

            await RefreshPillsAndWorkingChangesAsync();
        }

        // ================= CONFLICT EDITOR =================
        // Rebase swaps git's stages: stage 2 ("ours") is the branch being rebased onto, and the
        // user's own commit is stage 3. Mine always means the user's work.
        private bool MineIsTheirsStage => _conflictOperation == ConflictOperation.Rebase;

        private async Task SwitchConflictFileAsync(MergeConflictFile? file)
        {
            // Leaving a fully resolved file saves it, same as Ctrl+S
            if (ConflictEditor.IsDirty && ConflictEditor.File is { } leaving && leaving != file)
            {
                await SaveConflictFileCoreAsync();
            }

            if (file == null)
            {
                ConflictEditor.Clear();
                return;
            }
            await ConflictEditor.LoadAsync(file, MineIsTheirsStage, OneSidedConflictMessage(file));
            if (_selectLastConflictAfterLoad)
            {
                _selectLastConflictAfterLoad = false;
                ConflictEditor.SelectFirstOrLastConflict(last: true);
            }
        }

        private bool _selectLastConflictAfterLoad;

        // Plain words for conflicts there's nothing to merge line by line in. git's "us" is
        // stage 2, which is the other branch during a rebase.
        private string? OneSidedConflictMessage(MergeConflictFile file)
        {
            var us = MineIsTheirsStage ? ConflictTheirsLabel : ConflictMineLabel;
            var them = MineIsTheirsStage ? ConflictMineLabel : ConflictTheirsLabel;
            return file.ConflictType switch
            {
                MergeConflictType.DeletedByUs => $"{us} deleted this file, {them} changed it.",
                MergeConflictType.DeletedByThem => $"{them} deleted this file, {us} changed it.",
                MergeConflictType.AddedByUs => $"{us} added this file, and it clashes with a change on {them}.",
                MergeConflictType.AddedByThem => $"{them} added this file, and it clashes with a change on {us}.",
                MergeConflictType.BothDeleted => "Both sides deleted this file.",
                _ => null
            };
        }

        private void OnConflictFileResolved(MergeConflictFile file)
        {
            file.IsResolved = true;
            file.UnresolvedCount = 0;
            CanContinueMerge = MergeConflictFiles.Count > 0 && MergeConflictFiles.All(f => f.IsResolved);
            UpdateConflictProgress();

            // Move straight on to the next file that still needs work. If there isn't one,
            // reload this one so the editor isn't left showing stale conflicts that a later
            // save would write over a whole-file pick.
            if (SelectedConflictFile == file && MergeConflictFiles.FirstOrDefault(f => !f.IsResolved) is { } next)
            {
                SelectedConflictFile = next;
            }
            else if (ConflictEditor.File == file)
            {
                _ = SwitchConflictFileAsync(file);
            }
            StatusMessage = CanContinueMerge
                ? $"All files resolved - {ContinueMergeButtonLabel} when ready."
                : $"Resolved {file.Path}.";
        }

        private async Task SaveConflictFileCoreAsync()
        {
            var file = ConflictEditor.File;
            var error = await ConflictEditor.SaveAsync();
            if (error != null)
            {
                ReportErrorAction(error, "Save");
                return;
            }
            if (file != null && file.IsResolved) OnConflictFileResolved(file);
        }

        [RelayCommand]
        public Task SaveConflictFileAsync() =>
            IsMergeConflictDialogOpen ? SaveConflictFileCoreAsync() : Task.CompletedTask;

        [RelayCommand]
        public Task KeepMineWholeFileAsync() => PickWholeFileAsync(mine: true);

        [RelayCommand]
        public Task TakeTheirsWholeFileAsync() => PickWholeFileAsync(mine: false);

        private async Task PickWholeFileAsync(bool mine)
        {
            if (ConflictEditor.File is not { } file || string.IsNullOrEmpty(RepositoryPath)) return;

            // During a rebase "mine" lives in git's --theirs stage
            var oursStage = mine != MineIsTheirsStage;
            var (success, output) = await _gitService.CheckoutConflictSideAsync(RepositoryPath, file.Path, oursStage);
            if (!success)
            {
                ReportErrorAction($"Couldn't take {(mine ? ConflictMineLabel : ConflictTheirsLabel)}'s version of {file.Path}:\n{output}", "Resolve File");
                return;
            }
            ConflictEditor.Forget(file.Path);
            ConflictEditor.IsDirty = false;
            OnConflictFileResolved(file);
        }

        [RelayCommand]
        public async Task KeepConflictedFileAsync()
        {
            if (ConflictEditor.File is not { } file || string.IsNullOrEmpty(RepositoryPath)) return;

            var (success, output) = await _gitService.StageFileAsync(RepositoryPath, file.Path);
            if (!success)
            {
                ReportErrorAction($"Couldn't keep {file.Path}:\n{output}", "Resolve File");
                return;
            }
            OnConflictFileResolved(file);
        }

        [RelayCommand]
        public async Task DeleteConflictedFileAsync()
        {
            if (ConflictEditor.File is not { } file || string.IsNullOrEmpty(RepositoryPath)) return;

            var (success, output) = await _gitService.RemoveConflictedFileAsync(RepositoryPath, file.Path);
            if (!success)
            {
                ReportErrorAction($"Couldn't delete {file.Path}:\n{output}", "Resolve File");
                return;
            }
            ConflictEditor.Forget(file.Path);
            OnConflictFileResolved(file);
        }

        // F8 / Shift+F8: next or previous unresolved conflict, rolling over into the next or
        // previous file that still has some.
        [RelayCommand]
        public void NextConflict()
        {
            if (IsMergeConflictDialogOpen) MoveToConflict(+1);
        }

        [RelayCommand]
        public void PreviousConflict()
        {
            if (IsMergeConflictDialogOpen) MoveToConflict(-1);
        }

        private void MoveToConflict(int direction)
        {
            if (ConflictEditor.MoveToConflict(direction)) return;

            var files = MergeConflictFiles.ToList();
            var start = SelectedConflictFile == null ? -1 : files.IndexOf(SelectedConflictFile);
            for (var step = 1; step <= files.Count; step++)
            {
                var index = ((start + direction * step) % files.Count + files.Count) % files.Count;
                var candidate = files[index];
                if (candidate.IsResolved || candidate == SelectedConflictFile) continue;

                // Setting the selection loads the file (OnSelectedConflictFileChanged). Going
                // backwards should land on that file's last conflict, not its first.
                _selectLastConflictAfterLoad = direction < 0;
                SelectedConflictFile = candidate;
                return;
            }
        }

        // Overridable so tests can auto-confirm without popping a real MessageBox - see
        // WorkingChangesViewModel.ConfirmStashAction for the same pattern.
        public Func<string, bool> ConfirmConfigureKDiff3Action { get; set; } =
            message => MessageBox.Show(message, "No Merge Tool Configured", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;

        // Overridable so tests that exercise the "declined kdiff3 offer" or "some other launch
        // failure" paths don't fall through to a real MessageBox.Show - see AIREADME.md #13:
        // a real, invisible-to-the-agent modal popped here on every such test run and is a
        // hang risk, not just noise.
        public Action<string> ReportMergeToolLaunchFailureAction { get; set; } =
            message => MessageBox.Show(message, "Open In Merge Tool", MessageBoxButton.OK, MessageBoxImage.Error);

        [RelayCommand]
        public async Task OpenConflictFileInEditorAsync(MergeConflictFile? file)
        {
            if (file == null || string.IsNullOrEmpty(RepositoryPath)) return;

            var (success, output) = await _gitService.LaunchMergeToolAsync(RepositoryPath, file.Path);

            // The single most common reason this fails at all: nothing is configured as
            // merge.tool - installing a tool like kdiff3 doesn't register it with git on its
            // own. Offer the one tool most people on Windows already have (or is what
            // GitExtensions itself is commonly pointed at) instead of just failing.
            //
            // The exact wording differs by git version: older git (the Perl/shell mergetool
            // script) says "'merge.tool' is not configured"; git 2.44+'s C builtin instead
            // prints just a usage synopsis ending in "Make sure a merge tool is configured
            // (git config merge.tool)." - match both so this still fires on current git.
            if (!success && (output.Contains("'merge.tool' is not configured") || output.Contains("Make sure a merge tool is configured")) &&
                ConfirmConfigureKDiff3Action("No merge tool is configured yet.\n\nConfigure kdiff3 as your merge tool and try again?"))
            {
                var (configured, configureOutput) = await _gitService.ConfigureKDiff3AsMergeToolAsync(RepositoryPath);
                if (!configured)
                {
                    MessageBox.Show(configureOutput, "Configure Merge Tool", MessageBoxButton.OK, MessageBoxImage.Error);
                    return;
                }

                (success, output) = await _gitService.LaunchMergeToolAsync(RepositoryPath, file.Path);
            }

            if (!success)
            {
                ReportMergeToolLaunchFailureAction(
                    $"Could not launch your merge tool for '{file.Path}':\n{output}\n\nMake sure a merge tool is configured (git config merge.tool).");
                return;
            }

            // The tool blocks until closed. git mergetool stages the file itself when the tool
            // says it's resolved, so if it's no longer conflicted it's done. Otherwise reload,
            // the tool may have changed things.
            ConflictEditor.Forget(file.Path);
            var stillConflicted = (await _gitService.GetConflictedFilesAsync(RepositoryPath)).Any(c => c.Path == file.Path);
            if (!stillConflicted)
            {
                OnConflictFileResolved(file);
            }
            else if (SelectedConflictFile == file)
            {
                await SwitchConflictFileAsync(file);
            }
        }

        // Always available regardless of git state - the merge/rebase this dialog was tracking
        // may have already been finished or aborted outside Girt (another tool, another
        // terminal), in which case Abort/Continue would just fail against a merge that no
        // longer exists and leave the dialog stuck with no way out.
        [RelayCommand]
        public void CloseMergeConflictDialog() => IsMergeConflictDialogOpen = false;

        [RelayCommand]
        public async Task MarkConflictFileResolvedAsync(MergeConflictFile? file)
        {
            if (file == null || string.IsNullOrEmpty(RepositoryPath)) return;

            var (success, output) = await _gitService.StageFileAsync(RepositoryPath, file.Path);
            if (success)
            {
                ConflictEditor.Forget(file.Path);
                OnConflictFileResolved(file);
            }
            else
            {
                ReportErrorAction($"Could not stage '{file.Path}':\n{output}", "Mark Resolved");
            }
        }

        private void OpenConflictDialog(ConflictOperation operation, IReadOnlyList<MergeConflictFile> conflicts, string mineLabel, string theirsLabel)
        {
            _conflictOperation = operation;
            _conflictedPathsThisOperation.Clear();
            ConflictEditor.ForgetAll();
            ConflictMineLabel = mineLabel;
            ConflictTheirsLabel = theirsLabel;
            (MergeConflictDialogTitle, ContinueMergeButtonLabel, AbortMergeButtonLabel) = operation switch
            {
                ConflictOperation.Rebase => ($"Rebasing {mineLabel} onto {theirsLabel}", "Continue Rebase", "Abort Rebase"),
                ConflictOperation.StashPop => ($"Restoring your stashed changes onto {mineLabel}", "Finish Restoring", "Abort (keep stash)"),
                _ => ($"Merging {theirsLabel} into {mineLabel}", "Finish Merge", "Abort Merge")
            };
            ReplaceConflictFiles(conflicts);
            IsMergeConflictDialogOpen = true;
        }

        private void ReplaceConflictFiles(IReadOnlyList<MergeConflictFile> conflicts)
        {
            MergeConflictFiles.Clear();
            foreach (var conflict in conflicts)
            {
                MergeConflictFiles.Add(conflict);
                _conflictedPathsThisOperation.Add(conflict.Path);
            }
            SelectedConflictFile = MergeConflictFiles.FirstOrDefault();
            CanContinueMerge = false;
            UpdateConflictProgress();
        }

        private string ConflictOperationNoun => _conflictOperation switch
        {
            ConflictOperation.Rebase => "rebase",
            ConflictOperation.StashPop => "stash restore",
            _ => "merge"
        };

        // Overridable so tests don't pop a real MessageBox (AIREADME #13).
        public Func<string, string, bool> ConfirmAbortConflictAction { get; set; } =
            (message, title) => MessageBox.Show(message, title, MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes;

        public Action<string, string> ReportErrorAction { get; set; } =
            (message, title) => MessageBox.Show(message, title, MessageBoxButton.OK, MessageBoxImage.Error);

        [RelayCommand]
        public async Task ContinueMergeAsync()
        {
            if (ConflictEditor.IsDirty) await SaveConflictFileCoreAsync();
            if (!CanContinueMerge || string.IsNullOrEmpty(RepositoryPath)) return;

            var operation = _conflictOperation;
            var (success, output) = operation switch
            {
                ConflictOperation.Rebase => await _gitService.ContinueRebaseAsync(RepositoryPath),
                ConflictOperation.StashPop => await FinishStashPopAsync(),
                _ => await _gitService.ContinueMergeAsync(RepositoryPath)
            };

            if (success)
            {
                // Captured first, a stash restore below can open the dialog again and reset it
                var resolvedPaths = _conflictedPathsThisOperation.ToList();
                IsMergeConflictDialogOpen = false;
                StatusMessage = operation switch
                {
                    ConflictOperation.Rebase => "Rebase completed.",
                    ConflictOperation.StashPop => "Your stashed changes are back.",
                    _ => "Merge completed."
                };
                if (operation == ConflictOperation.Merge) await RestorePendingAutoStashAsync();
                await OfferOrigCleanupAsync(resolvedPaths);
                await RefreshPillsAndWorkingChangesAsync();
                return;
            }

            // A rebase replays one commit at a time - the very next one can conflict again, so
            // re-check instead of treating this as a hard failure, or a multi-commit conflicted
            // rebase would dead-end after its first file is resolved.
            var conflicts = await _gitService.GetConflictedFilesAsync(RepositoryPath);
            if (conflicts.Count > 0)
            {
                // Next rebase step: the stages are a different commit now
                ConflictEditor.ForgetAll();
                ReplaceConflictFiles(conflicts);
                StatusMessage = $"{ConflictOperationNoun} stopped - {conflicts.Count} file(s) have conflicts.";
            }
            else
            {
                ReportErrorAction($"Could not complete the {ConflictOperationNoun}:\n{output}", ContinueMergeButtonLabel);
            }
        }

        // Every file is staged by now. Drop the stash git kept because of the conflict, then
        // unstage so the changes look like they did before they were stashed.
        private async Task<(bool Success, string Output)> FinishStashPopAsync()
        {
            if (_conflictStashHash != null)
            {
                var (dropped, dropOutput) = await _gitService.DropStashByHashAsync(RepositoryPath, _conflictStashHash);
                if (!dropped) return (false, dropOutput);
                _conflictStashHash = null;
            }
            return await _gitService.UnstageAllAsync(RepositoryPath);
        }

        [RelayCommand]
        public async Task AbortMergeAsync()
        {
            if (string.IsNullOrEmpty(RepositoryPath)) return;

            var operation = _conflictOperation;
            var message = operation == ConflictOperation.StashPop
                ? "Stop restoring your stashed changes?\n\nThe conflicted files go back to how they were, and your changes stay safe in the stash."
                : $"Abort the {ConflictOperationNoun} and discard all conflict resolution progress?\n\nYour branch will be restored to how it was before the {ConflictOperationNoun} started.";
            if (!ConfirmAbortConflictAction(message, AbortMergeButtonLabel)) return;

            var (success, output) = operation switch
            {
                ConflictOperation.Rebase => await _gitService.AbortRebaseAsync(RepositoryPath),
                ConflictOperation.StashPop => await _gitService.AbortStashPopAsync(RepositoryPath),
                _ => await _gitService.AbortMergeAsync(RepositoryPath)
            };

            if (success)
            {
                IsMergeConflictDialogOpen = false;
                _conflictStashHash = null;
                StatusMessage = operation switch
                {
                    ConflictOperation.Rebase => "Rebase aborted.",
                    ConflictOperation.StashPop => "Stash restore stopped - your changes are still in the stash.",
                    _ => "Merge aborted."
                };
                // The branch is back where it was, so the auto-stash belongs back on it too
                if (operation == ConflictOperation.Merge) await RestorePendingAutoStashAsync();
                await RefreshPillsAndWorkingChangesAsync();
            }
            else
            {
                ReportErrorAction($"Could not abort the {ConflictOperationNoun}:\n{output}", AbortMergeButtonLabel);
            }
        }

        // ================= .ORIG CLEANUP =================
        // Merge tools (kdiff3, git mergetool with keepBackup) leave <file>.orig behind. Once a
        // conflicted operation finishes, offer to get rid of the ones next to the files that
        // conflicted - nothing else in the repo is touched.
        [ObservableProperty]
        private bool _isOrigCleanupDialogOpen;

        [ObservableProperty]
        private bool _origCleanupDontAskAgain;

        public ObservableCollection<string> OrigCleanupFiles { get; } = new();

        // Recycle Bin rather than a hard delete. Overridable for tests. Returns how many went.
        public Func<IReadOnlyList<string>, (int Deleted, string? Error)> DeleteFilesAction { get; set; } = fullPaths =>
        {
            var deleted = 0;
            try
            {
                foreach (var path in fullPaths)
                {
                    if (!File.Exists(path)) continue;
                    Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(path,
                        Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                        Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
                    deleted++;
                }
                return (deleted, null);
            }
            catch (Exception ex)
            {
                return (deleted, ex.Message);
            }
        };

        private async Task OfferOrigCleanupAsync(IReadOnlyCollection<string> conflictedPaths)
        {
            if (conflictedPaths.Count == 0 || string.IsNullOrEmpty(RepositoryPath) ||
                Settings.OrigFileCleanup == OrigFileCleanup.Keep) return;

            var backups = await _gitService.GetUntrackedOrigBackupsAsync(RepositoryPath, conflictedPaths);
            if (backups.Count == 0) return;

            if (Settings.OrigFileCleanup == OrigFileCleanup.AlwaysDelete)
            {
                DeleteOrigBackups(backups);
                return;
            }

            OrigCleanupFiles.Clear();
            foreach (var backup in backups) OrigCleanupFiles.Add(backup);
            OrigCleanupDontAskAgain = false;
            IsOrigCleanupDialogOpen = true;
        }

        private void DeleteOrigBackups(IReadOnlyList<string> relativePaths)
        {
            var (deleted, error) = DeleteFilesAction(relativePaths.Select(p => Path.Combine(RepositoryPath, p)).ToList());
            StatusMessage = error == null
                ? $"Deleted {deleted} .orig file(s)."
                : $"Deleted {deleted} of {relativePaths.Count} .orig file(s): {error}";
        }

        [RelayCommand]
        public async Task ConfirmOrigCleanupDeleteAsync()
        {
            IsOrigCleanupDialogOpen = false;
            if (OrigCleanupDontAskAgain) Settings.OrigFileCleanup = OrigFileCleanup.AlwaysDelete;
            DeleteOrigBackups(OrigCleanupFiles.ToList());
            OrigCleanupFiles.Clear();
            await RefreshPillsAndWorkingChangesAsync();
        }

        [RelayCommand]
        public void ConfirmOrigCleanupKeep()
        {
            IsOrigCleanupDialogOpen = false;
            if (OrigCleanupDontAskAgain) Settings.OrigFileCleanup = OrigFileCleanup.Keep;
            OrigCleanupFiles.Clear();
        }

        // ================= UPDATE FROM BRANCH =================
        // "Bring the latest develop into my branch" in one go: stash anything uncommitted,
        // fast-forward the local copy of the branch from its remote (no checkout), merge it in,
        // then put the stash back. Popping after the merge means the merge always starts clean.
        public const string AutoStashMessagePrefix = "girt: auto-stash before updating from ";

        private static readonly string[] UpdateFromCandidateNames = { "develop", "main", "master", "trunk" };

        // The branch the toolbar button updates from. Null hides the button: no candidate
        // branch, detached HEAD, or already on one of the candidates.
        [ObservableProperty]
        private string? _updateFromBranchName;

        // An auto-stash left behind (Girt closed mid-update, or the merge finished outside
        // Girt). Offered back via a pill, never popped on its own.
        [ObservableProperty]
        private GitStashEntry? _orphanedAutoStash;

        private string? _dismissedOrphanedAutoStashHash;

        private void RefreshUpdateFromBranchName()
        {
            var current = CurrentBranch;
            var localNames = BranchList.AllBranches.Where(b => !b.IsRemote).Select(b => b.Name).ToList();
            if (string.IsNullOrEmpty(current) || current == "-" || current == "Detached HEAD" ||
                UpdateFromCandidateNames.Contains(current, StringComparer.OrdinalIgnoreCase))
            {
                UpdateFromBranchName = null;
                return;
            }

            UpdateFromBranchName = UpdateFromCandidateNames
                .Select(candidate => localNames.FirstOrDefault(n => n.Equals(candidate, StringComparison.OrdinalIgnoreCase)))
                .FirstOrDefault(n => n != null);
        }

        [RelayCommand]
        public Task UpdateFromTrunkAsync() =>
            UpdateFromBranchName is { } branch ? MergeLatestIntoCurrentAsync(branch) : Task.CompletedTask;

        [RelayCommand]
        public async Task MergeLatestIntoCurrentAsync(object? parameter)
        {
            var branchName = parameter switch
            {
                GitBranch { IsRemote: false } b => b.Name,
                string s => s,
                _ => null
            };
            if (string.IsNullOrEmpty(branchName) || string.IsNullOrEmpty(RepositoryPath) || branchName == CurrentBranch) return;

            if (_pendingAutoStashHash != null)
            {
                ReportErrorAction("An earlier update is still waiting on its merge to be finished or aborted.\n\nFinish that one first.", "Update Branch");
                return;
            }

            var targetBranch = CurrentBranch;
            IsLoading = true;
            try
            {
                StatusMessage = "Saving your uncommitted changes...";
                var (stashed, stashHash, stashOutput) = await _gitService.StashPushAllAsync(RepositoryPath, AutoStashMessagePrefix + branchName);
                if (!stashed)
                {
                    ReportErrorAction($"Couldn't stash your uncommitted changes, so nothing was changed.\n\n{stashOutput}", "Update Branch");
                    return;
                }

                StatusMessage = $"Fetching latest {branchName}...";
                var (ffResult, ffOutput) = await _gitService.FastForwardBranchFromUpstreamAsync(RepositoryPath, branchName);
                if (ffResult is FastForwardResult.Diverged or FastForwardResult.Failed)
                {
                    await RestoreAutoStashAsync(stashHash);
                    var reason = ffResult == FastForwardResult.Diverged
                        ? $"Your local {branchName} has commits that aren't on its remote, so it can't be updated automatically. Nothing was merged."
                        : $"Couldn't fetch {branchName}, so nothing was merged.";
                    ReportErrorAction($"{reason}\n\n{ffOutput}", "Update Branch");
                    await DoRefreshRepositoryAsync(allowSkipUnchangedCommits: true);
                    return;
                }

                StatusMessage = $"Merging {branchName} into {targetBranch}...";
                var (merged, mergeOutput) = await _gitService.MergeAsync(RepositoryPath, branchName);
                if (!merged)
                {
                    var conflicts = await _gitService.GetConflictedFilesAsync(RepositoryPath);
                    if (conflicts.Count > 0)
                    {
                        // The stash waits until the merge is finished or aborted
                        _pendingAutoStashHash = stashHash;
                        OpenConflictDialog(ConflictOperation.Merge, conflicts, targetBranch, branchName);
                        await DoRefreshRepositoryAsync(allowSkipUnchangedCommits: true);
                        StatusMessage = $"Merge stopped - {conflicts.Count} file(s) have conflicts.";
                        return;
                    }

                    await RestoreAutoStashAsync(stashHash);
                    ReportErrorAction($"Merging {branchName} failed:\n{mergeOutput}", "Update Branch");
                    await DoRefreshRepositoryAsync(allowSkipUnchangedCommits: true);
                    return;
                }

                var restored = await RestoreAutoStashAsync(stashHash);
                await DoRefreshRepositoryAsync(allowSkipUnchangedCommits: true);

                var noRemote = ffResult == FastForwardResult.NoUpstream ? $" ({branchName} has no remote, used the local copy)" : "";
                if (restored)
                {
                    StatusMessage = mergeOutput.Contains("Already up to date")
                        ? $"Already up to date with {branchName}{noRemote}."
                        : $"Merged latest {branchName} into {targetBranch}{noRemote}.";
                }
            }
            finally
            {
                IsLoading = false;
            }
        }

        private async Task RestorePendingAutoStashAsync()
        {
            var hash = _pendingAutoStashHash;
            _pendingAutoStashHash = null;
            await RestoreAutoStashAsync(hash);
        }

        // Returns true once the changes are back (or there was nothing to restore). A conflicted
        // pop opens the conflict dialog, and git keeps the stash until that's resolved.
        private async Task<bool> RestoreAutoStashAsync(string? stashHash)
        {
            if (stashHash == null || string.IsNullOrEmpty(RepositoryPath)) return true;

            StatusMessage = "Restoring your uncommitted changes...";
            var (popped, output) = await _gitService.StashPopByHashAsync(RepositoryPath, stashHash);
            if (popped) return true;

            var conflicts = await _gitService.GetConflictedFilesAsync(RepositoryPath);
            if (conflicts.Count > 0)
            {
                _conflictStashHash = stashHash;
                OpenConflictDialog(ConflictOperation.StashPop, conflicts, CurrentBranch, "your stashed changes");
                StatusMessage = $"Restoring your changes hit {conflicts.Count} conflict(s).";
                return false;
            }

            ReportErrorAction(
                $"Your uncommitted changes are still safe in the stash, but couldn't be put back automatically:\n\n{output}",
                "Restore Changes");
            return false;
        }

        // Cheap (one `stash list`), and only checks merge state when there's a candidate.
        private async Task RefreshOrphanedAutoStashAsync()
        {
            if (string.IsNullOrEmpty(RepositoryPath) || _pendingAutoStashHash != null || _conflictStashHash != null || IsMergeConflictDialogOpen)
            {
                OrphanedAutoStash = null;
                return;
            }

            var stashes = await _gitService.GetStashesAsync(RepositoryPath);
            var candidate = stashes.FirstOrDefault(s =>
                s.Message.Contains(AutoStashMessagePrefix, StringComparison.Ordinal) &&
                s.Hash != _dismissedOrphanedAutoStashHash);

            if (candidate != null && await _gitService.IsMergeOrRebaseInProgressAsync(RepositoryPath))
            {
                candidate = null;
            }
            OrphanedAutoStash = candidate;
        }

        [RelayCommand]
        public async Task RestoreOrphanedAutoStashAsync()
        {
            var stash = OrphanedAutoStash;
            if (stash == null) return;

            OrphanedAutoStash = null;
            if (await RestoreAutoStashAsync(stash.Hash))
            {
                StatusMessage = "Your stashed changes are back.";
            }
            await RefreshPillsAndWorkingChangesAsync();
        }

        [RelayCommand]
        public void DismissOrphanedAutoStash()
        {
            _dismissedOrphanedAutoStashHash = OrphanedAutoStash?.Hash;
            OrphanedAutoStash = null;
        }

        [RelayCommand]
        public async Task RebaseCurrentBranchOnAsync(object? parameter)
        {
            var targetRef = parameter switch
            {
                GitCommit c => c.Hash,
                GitBranch b => b.Name,
                string s => s,
                _ => CommitHistory.SelectedCommit?.Hash
            };

            if (string.IsNullOrEmpty(targetRef) || string.IsNullOrEmpty(RepositoryPath)) return;

            var targetDisplay = parameter switch
            {
                GitCommit c => $"commit {c.ShortHash} ({c.Subject})",
                GitBranch b => $"branch '{b.DisplayName}'",
                _ => targetRef
            };

            var result = MessageBox.Show(
                $"Rebase current branch '{CurrentBranch}' on {targetDisplay}?\n\nWarning: This will replay local commits on top of {targetRef}.",
                "Confirm Rebase",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);

            if (result != MessageBoxResult.Yes) return;

            // Local-only - no busy overlay, same as commit/reset/cherry-pick/revert/merge.
            StatusMessage = $"Rebasing {CurrentBranch} on {targetRef}...";

            var (success, output) = await _gitService.RebaseAsync(RepositoryPath, targetRef);
            if (success)
            {
                // A rebase replays potentially several commits with new hashes - not safe to
                // splice locally, so the graph is left stale here until F5/AutoRefresh. Working
                // tree and pills still update.
                await RefreshPillsAndWorkingChangesAsync();
                StatusMessage = $"Rebased successfully.";
            }
            else
            {
                MessageBox.Show($"Rebase encountered conflicts or failed:\n{output}", "Rebase Error", MessageBoxButton.OK, MessageBoxImage.Error);
                await RefreshPillsAndWorkingChangesAsync();
            }
        }

        // Branch Creation Modal
        [RelayCommand]
        public void ShowCreateBranchDialog()
        {
            NewBranchName = string.Empty;
            IsCreateBranchDialogOpen = true;
        }

        [RelayCommand]
        public void CancelCreateBranchDialog()
        {
            IsCreateBranchDialogOpen = false;
        }

        [RelayCommand]
        public async Task ConfirmCreateBranchAsync()
        {
            var branchName = NewBranchName?.Trim();
            if (string.IsNullOrEmpty(branchName)) return;

            IsCreateBranchDialogOpen = false;
            // Local-only and near-instant - no busy overlay, same as commit/reset/cherry-pick.
            StatusMessage = $"Creating branch '{branchName}'...";

            var (success, output) = await _gitService.CreateBranchAsync(RepositoryPath, branchName);
            if (success)
            {
                // No working-tree change and no new commit - just the branch list needs it.
                await RefreshPillsAndBranchesAsync();
            }
            else
            {
                MessageBox.Show($"Failed to create branch:\n{output}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        // Reset HEAD Modal
        [RelayCommand]
        public void ShowResetDialog(object? parameter = null)
        {
            if (parameter is GitCommit commit)
            {
                ResetTargetRef = commit.Hash;
                ResetTargetDescription = $"Commit {commit.ShortHash}: {commit.Subject}";
            }
            else if (parameter is GitBranch branch)
            {
                ResetTargetRef = branch.Name;
                ResetTargetDescription = $"Branch {branch.DisplayName}";
            }
            else
            {
                ResetTargetRef = "HEAD~1";
                ResetTargetDescription = "Undo last commit (HEAD~1)";
            }

            ResetMode = GitResetMode.Soft;
            IsResetDialogOpen = true;
        }

        [RelayCommand]
        public void SetResetMode(string modeStr)
        {
            if (Enum.TryParse<GitResetMode>(modeStr, true, out var mode))
            {
                ResetMode = mode;
            }
        }

        [RelayCommand]
        public void CancelResetDialog()
        {
            IsResetDialogOpen = false;
        }

        // Coarse "undo everything unpushed" shortcut from the review-before-push dialog -
        // always targets the upstream branch (exactly what that dialog is comparing against).
        // For resetting to a specific commit/branch instead, ShowResetDialog (the main "↺ Reset
        // HEAD" toolbar button) is the nuanced path.
        [RelayCommand]
        public async Task ResetToUpstreamAsync(string modeStr)
        {
            if (!Enum.TryParse<GitResetMode>(modeStr, true, out var mode)) return;
            if (string.IsNullOrEmpty(RepositoryPath) || RepoStatus?.HasUpstream != true) return;

            var commitWord = RepoStatus.AheadCount == 1 ? "commit" : "commits";
            var message = mode == GitResetMode.Hard
                ? $"Hard reset to {RepoStatus.UpstreamBranch}?\n\nThis permanently discards {RepoStatus.AheadCount} unpushed {commitWord} AND their changes. This cannot be undone."
                : $"Soft reset to {RepoStatus.UpstreamBranch}?\n\nThis undoes {RepoStatus.AheadCount} unpushed {commitWord}, but keeps their changes staged so nothing is lost.";

            var result = MessageBox.Show(
                message,
                mode == GitResetMode.Hard ? "Hard Reset" : "Soft Reset",
                MessageBoxButton.YesNo,
                mode == GitResetMode.Hard ? MessageBoxImage.Warning : MessageBoxImage.Question);
            if (result != MessageBoxResult.Yes) return;

            UnpushedChanges.Close();
            ResetTargetRef = "@{u}";
            ResetMode = mode;
            await ConfirmResetAsync();
        }

        [RelayCommand]
        public async Task ConfirmResetAsync()
        {
            if (string.IsNullOrEmpty(RepositoryPath)) return;

            var target = ResetTargetRef?.Trim();
            if (string.IsNullOrEmpty(target)) return;

            IsResetDialogOpen = false;
            StatusMessage = $"Resetting HEAD ({ResetMode}) to {target}...";

            // Reset is a fast, local operation like commit - no busy overlay. It can drop an
            // arbitrary number of commits though, so (unlike a single new commit) the graph
            // isn't safe to patch up locally - it's left stale here until F5/AutoRefresh, while
            // pills and working changes (soft/mixed leave the reset commits' changes uncommitted;
            // hard leaves the tree clean) update right away.
            var (success, output) = await _gitService.ResetHeadAsync(RepositoryPath, target, ResetMode);
            if (success)
            {
                await RefreshPillsAndWorkingChangesAsync();
            }
            else
            {
                MessageBox.Show($"Failed to reset HEAD:\n{output}", "Reset Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private async Task OnBranchChangedAsync()
        {
            await RefreshRepositoryAsync();
        }

        private async Task OnWorkingChangesUpdatedAsync(bool isNewCommit)
        {
            if (isNewCommit)
            {
                // The commit already succeeded (WorkingChangesViewModel only calls this after
                // git confirms it did) - "git log -1" fetches just that one commit's real data
                // (hash/author/date/parent), which PrependLocalCommitAsync splices straight into
                // the already-loaded graph. No branches/working-changes/full-log reload at all.
                var latest = await _gitService.GetCommitsAsync(RepositoryPath, maxCount: 1);
                if (latest.Count > 0)
                {
                    await CommitHistory.PrependLocalCommitAsync(latest[0]);
                }

                UpdateRepoStatusLocally(aheadDelta: RepoStatus.HasUpstream ? 1 : 0);

                if (WorkingChanges.PushAfterCommit)
                {
                    // Push is a real network round-trip, so it's the one place a full refresh
                    // still makes sense once it completes.
                    await PushAsync();
                }
            }
            else
            {
                // Stage/unstage/discard already update WorkingChanges' own lists optimistically
                // (see WorkingChangesViewModel) - derive the uncommitted count from those
                // instead of asking git again for something we already know.
                UpdateRepoStatusLocally(aheadDelta: 0);
            }
        }

        // Rebuilds RepoStatus from what's already known locally, rather than a git round-trip:
        // uncommitted count comes straight from WorkingChanges' own (already-optimistic) lists,
        // and aheadDelta lets a caller that just committed bump the push count by exactly what
        // it knows changed. RepoStatus has no change notification of its own, so this has to
        // reassign the whole object for the "{Binding RepoStatus.AheadCount}"-style bindings to
        // actually see the update.
        private void UpdateRepoStatusLocally(int aheadDelta)
        {
            RepoStatus = new GitRepoStatus
            {
                UncommittedCount = WorkingChanges.StagedFiles.Count + WorkingChanges.UnstagedFiles.Count,
                AheadCount = Math.Max(0, RepoStatus.AheadCount + aheadDelta),
                BehindCount = RepoStatus.BehindCount,
                HasUpstream = RepoStatus.HasUpstream,
                UpstreamBranch = RepoStatus.UpstreamBranch
            };
        }

        private void OnCommitSelected(GitCommit? commit)
        {
            _ = CommitDetail.SetCommitAsync(commit);
        }
    }
}
