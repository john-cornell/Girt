# AI README — Performance Architecture (do not regress)

This file documents the performance work done on Girt so it doesn't get silently undone by a
future change. If you're about to touch `GitCliService`, `MainViewModel`, `CommitHistoryViewModel`,
`BranchListViewModel`, or `WorkingChangesViewModel`, read this first.

The explicit product direction from the user: **assume local git actions succeeded and update the
UI immediately; only roll back on failure; only do a full repository refresh when the user asks
(F5) or when `AutoRefresh` is on.** Git Extensions is the performance bar. Every rule below exists
to keep Girt at or below that bar.

## 1. Never let a background await resume on the UI thread by accident

Every internal `await` inside `GitCliService` ends in `.ConfigureAwait(false)`. Without it, WPF's
`DispatcherSynchronizationContext` bounces execution back to the UI thread after every git-process
await, so all the string parsing that follows a git call runs on the UI thread even though the
process itself was async. **Any new method added to `GitCliService` must `.ConfigureAwait(false)`
every internal `await`.** The outer ViewModel-level awaits (in `MainViewModel`, etc.) deliberately
do NOT use `ConfigureAwait(false)` — they need to resume on the UI thread to touch
bound properties/collections.

## 2. Never `Clear()` + re-add into an `ObservableCollection` bound to a virtualized list

`ObservableCollection.Clear()` raises a `NotifyCollectionChangedAction.Reset`, which forces a
virtualized `ListBox`/`ListView` to tear down and regenerate every visible row's container
(bindings, templates, context menus — all of it). This was the root cause of most of the "lag"
in this app before it was fixed:
- Branch pin toggle: fixed by using `ObservableCollection.Move` instead of Clear+ReAdd.
- Commit graph prepend after a local commit/revert: fixed by `FilteredCommits.Insert(0, ...)`
  instead of rebuilding the whole filtered list (see `CommitHistoryViewModel.PrependLocalCommit`).

**Rule: if you're updating one or a few items in a collection bound to a virtualized control,
use `Insert`/`Remove`/`Move` on the exact indices. Only `Clear()` when the whole list is genuinely
being replaced (e.g. a real full reload).**

## 3. `GitCommit` has identity — don't lose it

`GitCommit.Equals`/`GetHashCode` are overridden by `Hash`. Every reload builds entirely new
`GitCommit` instances from a fresh `git log` parse, so without this, selection-tracking code
comparing by reference always thinks the previously-selected commit is "gone", resets
`SelectedCommit` to the top commit, and re-triggers an unwanted diff reload — on every single
refresh, including silent background ones. If you add a new model type that gets rebuilt on every
reload and is used for selection tracking, give it the same treatment.

## 4. Commit graph layout is incremental — don't force a full relayout

`GitGraphLayoutEngine.ComputeGraphLayout` returns the final `activeLanes` state so it's resumable.
`CommitHistoryViewModel.TryBuildIncrementalCommitList` reuses the unchanged tail of the previous
commit list and only lays out the new prefix, verifying the splice is correct before trusting it
(falls back to a full relayout on any verification failure — never a wrong-but-plausible result).
`PrependLocalCommit` is the fast path for "we know exactly one new commit was added locally"
(Commit, Revert). **Don't add a new code path that calls `ComputeGraphLayout` on the full list
when only the top of the list changed** — use or extend the incremental path instead.

## 5. Fast local git actions must NOT trigger a full `RefreshRepositoryAsync`

Reset HEAD, Merge, Rebase, Cherry-pick, Revert, Create-Branch, and Commit are local and don't need
a full 4-part refresh + full commit reload. `MainViewModel` has targeted helpers instead:
- `RefreshPillsOnlyAsync()` — status + current branch only (used by the external-change watcher
  when `AutoRefresh` is off).
- `RefreshPillsAndWorkingChangesAsync()` — status + working-tree (Cherry-pick, Merge, Rebase,
  Reset — history can change in ways that aren't safe to splice locally).
- `RefreshPillsAndBranchesAsync()` — status + branch list (Create-Branch).
- `UpdateRepoStatusLocally(aheadDelta)` — reconstructs `RepoStatus` from
  `WorkingChanges.StagedFiles.Count + UnstagedFiles.Count` and a known ahead/behind delta, with
  zero git calls (used after Commit/Revert alongside `PrependLocalCommit`).
- `RefreshRepositorySilentlyAsync()` / `DoRefreshRepositoryAsync()` — the full refresh, reserved
  for F5, `AutoRefresh`-on external changes, and Pull/Push (which can bring in an unbounded number
  of remote changes that can't be synthesized locally).

**If you add a new command that mutates the repo, pick the narrowest helper above that's actually
safe for what that command can do — don't reach for the full refresh by default.**

## 6. Computed properties driven by a collection need their own change notification

`WorkingChangesViewModel.TotalChangesCount` / `HasStagedFiles` / `HasUnstagedFiles` are computed
from `StagedFiles`/`UnstagedFiles`. They used to only get `OnPropertyChanged` raised manually
inside the old `LoadChangesAsync()`. Once Stage/Unstage/Discard/Commit became fully optimistic
(mutating the collections directly, never calling `LoadChangesAsync()`), those properties went
stale — the lists were right, the header count wasn't. Fixed by subscribing both collections'
`CollectionChanged` in the constructor. **Any new computed property that derives from a mutable
collection needs the same treatment — don't rely on some other method happening to call
`OnPropertyChanged` for it.**

## 7. Destructive/surprising git actions get a confirmation, always

`DiscardChangesAsync`, `StashPopAsync`, `StashApplyAsync` all confirm before running. Stash
pop/apply in particular applies the *top* stash to whatever branch is currently checked out —
with several stashes stacked up from different branches (a real, common state — see `git stash
list` in a long-lived repo), popping the wrong one silently drops unrelated changes onto the
current branch. `ConfirmStashAction` is an overridable `Func<string,bool>` on
`WorkingChangesViewModel` so tests can bypass the real `MessageBox.Show` — **if you add a new
confirmation, follow this pattern (injectable delegate, default = real MessageBox) instead of
calling `MessageBox.Show` directly inline, or a test that exercises the success path will hang.**

## 8. `AutoRefresh` gates the external-change watcher, nothing else

`AutoRefresh` (off by default) only controls what the `.git`-folder `FileSystemWatcher` does when
it sees an external change: full silent refresh if on, pills-only if off. It has no bearing on
what happens after the user's own actions (commit, stage, etc.) — those always follow rule 5,
regardless of `AutoRefresh`.

## 9. Rebuilding a *root-level* collection with `Clear()`+`ReAdd()` is fine

Rule 2 is about virtualized lists with many visible rows. `BranchListViewModel.RebuildBranchTree`
(the folder-grouped branch `TreeView`'s data source) still does `target.Clear()` + re-add on every
filter/pin/reload — but only at the **root** level (a handful of top folders/branches), never the
full depth of the tree. Nested `BranchTreeItem.Children` collections are never cleared/rebuilt in
place; each rebuild constructs entirely new child collections from scratch and swaps them in via
the root Add, so already-rendered nested `TreeViewItem`s for *unaffected* subtrees just get GC'd
and regenerated - there's no live nested collection getting a spurious `Reset`. If you find
yourself wanting to `Clear()` a large or deeply-nested collection, that's the rule-2 case; a small
root-level list is not.

## 10. `TreeView.IsExpanded` must be explicitly bound in `ItemContainerStyle`

`BranchTreeViewItemStyle` sets `Setter Property="IsExpanded" Value="{Binding IsExpanded, Mode=TwoWay}"`
on the `TreeViewItem` itself. This was missing in an early version of this style: the custom
expander `ToggleButton` inside the `ControlTemplate` bound to `{RelativeSource TemplatedParent},
Path=IsExpanded` (i.e. the *container's* `IsExpanded`), which visually worked (rows expanded and
collapsed fine) but silently never round-tripped to the underlying `BranchTreeItem.IsExpanded`
data property - so `RebuildBranchTree`'s expand-state snapshot/restore across rebuilds was
reading a value that never changed. If you re-template `TreeViewItem` again, keep the
`ItemContainerStyle` Setter as the single place `IsExpanded` reaches the data model; don't rely on
the template's internal toggle alone.

## 11. Settings that both a dialog and other code (tray icon, window chrome) touch need one
owner

`SettingsViewModel.MinimizeToTray`/`MinimizeOnClose` are the single source of truth for both the
Settings dialog and the tray icon's own context menu checkboxes - `MainWindow.xaml.cs` no longer
keeps its own `_minimizeToTray`/`_minimizeOnClose` fields, it reads `_viewModel.Settings.*`
directly and subscribes to `Settings.PropertyChanged` to keep the Forms tray menu's `.Checked`
in sync when the Settings dialog changes it. If a setting is editable from more than one place in
the UI, route both through the same ViewModel property rather than letting each surface keep its
own copy - that's exactly the class of bug rule 6 covers, just for settings instead of counts.

## 12. `Command` + `RelativeSource AncestorType=Window` through a `ContextMenu` is UNRELIABLE —
this has now bitten us at least 4 separate times

**Do not bind `Command` on a `MenuItem` inside a `ContextMenu` via
`RelativeSource FindAncestor, AncestorType=Window`.** A `ContextMenu` renders in its own `Popup`,
and that binding path has silently failed to resolve — no error, no crash, the click just does
nothing — for real, shipped menu items in this exact codebase, repeatedly:

1. `TogglePinBranchCommand` (branch tree pin/unpin) — fixed via `OnTogglePinBranchClicked`.
2. `ToggleGroupBranchesIntoFoldersCommand` (flat/folder view toggle) — fixed via
   `OnToggleGroupBranchesIntoFoldersClicked`.
3. The "Add folder to .gitignore" submenu's `IgnoreFolderCommand` (a nested `ItemsSource`-generated
   submenu, so a second hop deeper) — fixed via `OnIgnoreFolderInWorkingChangesClicked` /
   `OnIgnoreFolderInCommitDetailClicked`.
4. `DeleteBranchCommand` in the branch tree's context menu — worked in the old flat-ListBox tree
   rendering, broke silently after the TreeView conversion (rule 10) despite looking identical to
   sibling items (`MergeIntoCurrentBranchCommand`, `RebaseCurrentBranchOnCommand`,
   `CopyBranchNameCommand`, `CheckoutBranchCommand`) that still appear to work with the exact same
   binding syntax — fixed via `OnDeleteBranchClicked`.
5. `DimToForkCommand` / `HideToForkCommand` ("Dim/Hide to Trunk Fork") in all four branch
   context menus (local/remote, flat/folder) — clicking did nothing. Fixed via
   `OnDimToForkClicked` / `OnHideToForkClicked`.

That last one is the important lesson: **this is not consistently reproducible**. Some menu items
using this exact pattern work; others silently don't; and one that worked can silently break after
an unrelated change elsewhere (like re-templating the containing control). Don't treat "it looks
identical to a working one" as proof it's fine, and don't spend time trying to find the precise
Popup/visual-tree condition that makes it fail — the fix is always the same and always cheap:

```csharp
private void OnXClicked(object sender, RoutedEventArgs e)
{
    if (sender is not MenuItem menuItem) return;
    var branch = menuItem.DataContext switch
    {
        GitBranch b => b,
        BranchTreeItem { IsFolder: false } item => item.Branch,
        _ => null
    };
    if (branch != null) _viewModel.BranchList.SomeCommand.Execute(branch);
}
```
`Click="OnXClicked"` in XAML, resolve whatever the command needs off `menuItem.DataContext`
in code-behind, call `.Execute(...)` directly. This works because it never needs to walk back out
through the Popup boundary at all.

**If a `ContextMenu` item's Command silently does nothing when clicked — even if it "should" work,
even if a sibling item with identical-looking binding works fine — convert it to this pattern
first.** Don't assume it's a different bug (a guard, a `CanExecute`, stale state) until you've
ruled this out, since it's now the single most common cause of "the button doesn't work" reports
in this app's whole history. The existing Command+RelativeSource items that still work
(Merge/Rebase/Reset/Copy/Checkout as of this writing) are not proof the pattern is safe — they may
simply not have been hit by whatever timing/nesting condition triggers the failure yet. Per the
"no speculative abstractions" project rule (CLAUDE.md), don't proactively convert them until one
actually breaks — but when one does, this is the fix, immediately, no further investigation
needed.

## 13. A test that calls a command hitting a real, non-injectable `MessageBox.Show` is a hang risk, not just "slow"

A test that exercises `MainViewModel.PushAsync`'s generic error path (a plain `MessageBox.Show`
with no test override) was timed at 3 seconds on one run and **1 minute 46 seconds** on the very
next run of the exact same suite, with no code change in between — under `vstest.console.exe` via
WSL→Windows interop, `MessageBox.Show` really does render a real, invisible-to-the-agent modal on
the Windows desktop, and how long it takes to resolve on its own (however that happens - focus
loss, a "not responding" timeout, something else) is apparently non-deterministic. There is no
reason to believe it can't eventually just hang forever on some run.

**The fix is never "let it ride, it passed once."** Either:
- The dialog is already behind an injectable delegate (`ConfirmStashAction` on
  `WorkingChangesViewModel`, `ConfirmNothingToPushAction` / `ConfirmConfigureKDiff3Action` /
  `ReportMergeToolLaunchFailureAction` on `MainViewModel`) — set it in the test before calling the
  command, same as any other test in this codebase already does.
- It isn't injectable (most plain error-reporting `MessageBox.Show(...)` calls aren't, and adding
  a delegate for every single one would be its own kind of over-engineering) — then don't call the
  command end-to-end in a test. Verify the surrounding logic (a classification helper, a guard
  condition, a status message set *before* the `MessageBox.Show` line) some other way, or drop the
  test. A model class of what NOT to do: `MainViewModel_PushRejected_OtherFailure_...` was written,
  passed once at 3s, then hung the whole suite for 1m46s on the very next run - it was deleted
  rather than "fixed" once this was understood, since the positive-detection sibling test already
  covers the actual regression risk.

If a new interactive confirmation is genuinely worth unit-testing (not just a one-line error
`MessageBox.Show`), add the injectable-delegate pattern for it *at the same time* you write the
first test that would otherwise hit it directly - don't discover this the hard way per-command.

## 14. Stashes are tracked by hash, never by `stash@{0}`

"Update from develop" (`MergeLatestIntoCurrentAsync`) auto-stashes with the message prefix
`MainViewModel.AutoStashMessagePrefix` and pops it back with `StashPopByHashAsync`. Anything else
can push a stash in between (the user in a terminal, another tool), so `stash@{0}` is not "ours".
Same rule for dropping (`DropStashByHashAsync`). The stash waits while a merge is conflicted
(`_pendingAutoStashHash`) and goes back on finish *or* abort. If it's ever left behind, the
toolbar offers it back (`OrphanedAutoStash`) - **never pop one automatically.**

The local trunk is updated with `git fetch <remote> <merge>:refs/heads/<branch>`, not a checkout +
pull. fetch only fast-forwards a refspec like that, so a trunk with its own unpushed commits comes
back as `FastForwardResult.Diverged` instead of being rewritten.

## 15. The conflict editor: "mine" is always the user's work, and bytes must round-trip

- Rebase swaps git's stages (stage 2 "ours" = the branch being rebased onto, stage 3 = the
  user's commit). Everything goes through `MineIsTheirsStage` in `MainViewModel`, including the
  whole-file `checkout --ours/--theirs` pick. Pane labels are branch names, never ours/theirs.
- File content is read with `RunGitForBytesAsync` (raw stdout), **not** the line-based text runner,
  which rewrites line endings. `ConflictDocument` keeps the BOM, the encoding (strict UTF-8, else
  Latin-1 so untouched bytes survive), and each block's own line ending. Only text the user
  *typed* gets its line endings normalised.
- `git merge-file --diff3 --marker-size=32` makes the conflict regions, so the parser never
  depends on the user's `merge.conflictStyle`, and a `=======` line in a markdown file can't be
  mistaken for a separator.
- Picks in a half-resolved file live only in `ConflictEditorViewModel`'s per-path cache (a
  half-resolved file can't be written without markers). Forget a path whenever it's resolved
  some other way (whole-file pick, merge tool, Mark Resolved), and forget everything when a new
  conflict session or rebase step starts - the stages are different then.

## 16. `.orig` cleanup only ever touches untracked `<conflicted path>.orig`

`GetUntrackedOrigBackupsAsync` checks exactly those paths, and `ls-files` decides "untracked".
Deletes go to the Recycle Bin via the injectable `DeleteFilesAction`. The setting
(`OrigFileCleanup`) has one owner, `SettingsViewModel`, which the prompt's "Don't ask again"
writes to (rule 11).

## 17. Batch git writes into one command, never a loop of commands

Any git command that writes the index (`restore`, `add`, `checkout --`) takes `.git/index.lock`.
So does `git diff`, which opportunistically refreshes stat info. Removing a selected file from a
list moves the selection, which starts a fire-and-forget `git diff` for the next file. In a
per-file loop that diff lands between the writes and every one after the first dies on
"index.lock: File exists". Multi-file actions pass all paths to one git call
(`--pathspec-from-file` + `--pathspec-file-nul`, with `--literal-pathspecs`) and update the list
**after** git returns. "Discard Selected" does this. "Stage Selected" still loops and is a
candidate for the same fix.

## 18. Background reloads of Changed Files must not move the reader

The working-tree watcher reloads Changed Files whenever any non-ignored file in the repo is
touched, which is often (gitignored tool folders like `.codeidx/` or `.scratch/` aren't skipped
unless they're in `CandidateNoisyDirNames`). `LoadChangesAsync` therefore patches the lists with
`SyncFileList` (surviving files keep their object, so the ListBox selection stays) and refreshes
the open diff with `RefreshShownDiffInPlaceAsync` (identical diff = untouched, changed diff =
`PatchDiffLines` swaps only the differing middle). A `Clear()` in either place nulls the selection
or resets the diff scroll and you get thrown back to the first file at the top.

---

**Before shipping a change to any of the files above:** rebuild, run the full test suite (currently
157 tests, should stay green), and actually feel the app for lag on a large real repo — the tests
lock in correctness, not perceived speed. If you introduce a `Clear()` on a virtualized list's
bound collection, a `RefreshRepositoryAsync()` call after a fast local action, or drop a
`ConfigureAwait(false)` from `GitCliService`, you are reintroducing a bug that was deliberately
fixed. Grep for these patterns if you're unsure.
