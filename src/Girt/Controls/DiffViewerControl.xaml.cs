using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Girt.Models;
using Girt.Services;
using Girt.ViewModels;

namespace Girt.Controls
{
    public partial class DiffViewerControl : UserControl
    {
        // Click-and-drag range selection state. _dragBaselineSelected is whatever was already
        // selected before this drag started (empty for a plain drag, the existing selection for
        // a Ctrl-drag) - every recompute during the drag is "baseline plus whatever's in the
        // live drag range", so moving the mouse back and forth correctly re-excludes lines that
        // fall back out of range without disturbing a prior, separate selection.
        private DiffLine? _dragAnchorLine;
        private HashSet<DiffLine> _dragBaselineSelected = new();
        private bool _isDragging;

        // Shift-click (no drag) extends from here to the newly clicked line - kept separate
        // from the drag anchor since it should survive across separate clicks/drags, not just
        // within one gesture.
        private DiffLine? _lastAnchorLine;

        // Find-in-diff state. _searchMatches is in file order and includes lines still hidden in
        // collapsed sections, so the count is the real one, not just what's expanded.
        private List<DiffLine> _searchMatches = new();
        private int _currentMatchIndex = -1;
        private ObservableCollection<DiffLine>? _observedDiffLines;
        private bool _isSearchRefreshQueued;

        public DiffViewerControl()
        {
            InitializeComponent();
            DataContextChanged += OnDataContextChanged;
        }

        private bool IsSearchOpen => SearchBar.Visibility == Visibility.Visible;

        private DiffLine? CurrentMatch =>
            _currentMatchIndex >= 0 && _currentMatchIndex < _searchMatches.Count ? _searchMatches[_currentMatchIndex] : null;

        // ================= FIND IN DIFF =================

        // Watch the diff so the matches follow a new file being picked, a refresh, or a section
        // being expanded/collapsed
        private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (_observedDiffLines != null) _observedDiffLines.CollectionChanged -= OnDiffLinesChanged;
            _observedDiffLines = (DataContext as IDiffLineHost)?.DiffLines;
            if (_observedDiffLines != null) _observedDiffLines.CollectionChanged += OnDiffLinesChanged;
            QueueSearchRefresh();
        }

        // A diff loads one Add at a time, so this fires thousands of times in a row. Only queue
        // one re-search, run once the loading has finished.
        private void OnDiffLinesChanged(object? sender, NotifyCollectionChangedEventArgs e) => QueueSearchRefresh();

        private void QueueSearchRefresh()
        {
            if (!IsSearchOpen || _isSearchRefreshQueued) return;
            _isSearchRefreshQueued = true;
            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                _isSearchRefreshQueued = false;
                RunSearch(jumpToFirst: false);
            }));
        }

        private void OpenSearch()
        {
            SearchBar.Visibility = Visibility.Visible;
            SearchBox.Focus();
            SearchBox.SelectAll();
            RunSearch(jumpToFirst: true);
        }

        private void CloseSearch()
        {
            SearchBar.Visibility = Visibility.Collapsed;
            RunSearch(jumpToFirst: false);
            Focus();
        }

        // Re-runs the search and re-marks the matching lines. Typing jumps to the first match
        // like a browser's find. A background refresh (new file, section expanded) stays on the
        // same line if it's still a match and never scrolls on its own.
        private void RunSearch(bool jumpToFirst)
        {
            var previous = CurrentMatch;

            foreach (var line in _searchMatches)
            {
                line.IsSearchMatch = false;
                line.IsCurrentSearchMatch = false;
            }

            _searchMatches = IsSearchOpen && DataContext is IDiffLineHost host
                ? DiffParser.FindSearchMatches(host.DiffLines, SearchBox.Text)
                : new List<DiffLine>();

            foreach (var line in _searchMatches) line.IsSearchMatch = true;

            _currentMatchIndex = -1;
            if (jumpToFirst)
            {
                if (_searchMatches.Count > 0) GoToMatch(0);
            }
            else if (previous != null)
            {
                _currentMatchIndex = _searchMatches.IndexOf(previous);
                if (CurrentMatch is { } current) current.IsCurrentSearchMatch = true;
            }

            UpdateSearchCount();
        }

        private void StepMatch(int direction)
        {
            if (!IsSearchOpen)
            {
                OpenSearch();
                return;
            }
            if (_searchMatches.Count == 0) return;

            var next = _currentMatchIndex < 0
                ? (direction > 0 ? 0 : _searchMatches.Count - 1)
                : (_currentMatchIndex + direction + _searchMatches.Count) % _searchMatches.Count;
            GoToMatch(next);
            UpdateSearchCount();
        }

        private void GoToMatch(int index)
        {
            if (CurrentMatch is { } old) old.IsCurrentSearchMatch = false;
            _currentMatchIndex = index;
            if (CurrentMatch is not { } line || DataContext is not IDiffLineHost host) return;

            line.IsCurrentSearchMatch = true;

            // The match may be inside a collapsed section, open that section first
            if (DiffParser.FindCollapsedPlaceholderFor(host.DiffLines, line) is { } placeholder)
            {
                host.ToggleDiffSection(placeholder);
            }

            ScrollLineToMiddle(host.DiffLines.IndexOf(line));
        }

        // ItemsControl has no ScrollIntoView, so get the virtualizing panel to build the row,
        // then nudge the scroll so the row sits mid-view rather than hugging the edge
        private void ScrollLineToMiddle(int index)
        {
            if (index < 0) return;

            DiffLinesItemsControl.UpdateLayout();
            var panel = FindVisualChild<VirtualizingStackPanel>(DiffLinesItemsControl);
            var scrollViewer = FindVisualChild<ScrollViewer>(DiffLinesItemsControl);
            if (panel == null || scrollViewer == null) return;

            panel.BringIndexIntoViewPublic(index);
            DiffLinesItemsControl.UpdateLayout();

            if (DiffLinesItemsControl.ItemContainerGenerator.ContainerFromIndex(index) is FrameworkElement row)
            {
                var top = row.TransformToAncestor(scrollViewer).Transform(new Point(0, 0)).Y;
                var offset = scrollViewer.VerticalOffset + top - (scrollViewer.ViewportHeight - row.ActualHeight) / 2;
                scrollViewer.ScrollToVerticalOffset(Math.Max(0, offset));
            }
        }

        private static T? FindVisualChild<T>(DependencyObject parent) where T : DependencyObject
        {
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                if (child is T match) return match;
                if (FindVisualChild<T>(child) is { } nested) return nested;
            }
            return null;
        }

        private void UpdateSearchCount()
        {
            SearchCountText.Text = string.IsNullOrEmpty(SearchBox.Text)
                ? string.Empty
                : _searchMatches.Count == 0
                    ? "No matches"
                    : _currentMatchIndex < 0
                        ? $"{_searchMatches.Count} matches"
                        : $"{_currentMatchIndex + 1} of {_searchMatches.Count}";
        }

        private void OnSearchTextChanged(object sender, TextChangedEventArgs e)
        {
            if (IsSearchOpen) RunSearch(jumpToFirst: true);
        }

        private void OnSearchBoxPreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                StepMatch(Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? -1 : 1);
                e.Handled = true;
            }
        }

        // Clicking in the diff gives this control keyboard focus, so Ctrl+F / F3 reach it
        private void OnPreviewMouseDown(object sender, MouseButtonEventArgs e)
        {
            if (!SearchBar.IsMouseOver && !IsKeyboardFocusWithin) Focus();
        }

        private void OnPreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
            {
                OpenSearch();
                e.Handled = true;
            }
            else if (e.Key == Key.F3)
            {
                StepMatch(Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? -1 : 1);
                e.Handled = true;
            }
            else if (e.Key == Key.Escape && IsSearchOpen)
            {
                CloseSearch();
                e.Handled = true;
            }
        }

        private void OnFindInDiffClicked(object sender, RoutedEventArgs e) => OpenSearch();
        private void OnSearchNextClicked(object sender, RoutedEventArgs e) => StepMatch(1);
        private void OnSearchPreviousClicked(object sender, RoutedEventArgs e) => StepMatch(-1);
        private void OnSearchCloseClicked(object sender, RoutedEventArgs e) => CloseSearch();

        // Driven by code-behind rather than a Command bound through the context menu's
        // RelativeSource, which proved unreliable for reaching a UserControl ancestor's
        // DataContext from inside a popup.
        private void OnToggleDiffSectionClicked(object sender, RoutedEventArgs e)
        {
            if (sender is MenuItem { DataContext: DiffLine line })
            {
                (DataContext as IDiffLineHost)?.ToggleDiffSection(line);
            }
        }

        private void OnExpandAllDiffSectionsClicked(object sender, RoutedEventArgs e)
        {
            (DataContext as IDiffLineHost)?.ExpandAllDiffSections();
        }

        // Selection (click/drag/shift-click) works against any diff view - copying lines is
        // useful everywhere (commit history, unpushed review, merge-conflict Ours/Theirs), not
        // just the unstaged diff. Only the *revert* action itself stays gated to
        // WorkingChangesViewModel (see OnRevertSelectedLinesClicked) - reverting into a
        // read-only historical diff makes no sense, but selecting/copying its lines does.
        private void OnDiffLineMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (sender is not Border { DataContext: DiffLine line } border) return;
            if (DataContext is not IDiffLineHost host) return;

            var modifiers = Keyboard.Modifiers;

            if (modifiers.HasFlag(ModifierKeys.Shift) && _lastAnchorLine != null)
            {
                // One-shot range from the last anchor - not a drag, so no mouse capture.
                ApplyRangeSelection(host.DiffLines, _lastAnchorLine, line, new HashSet<DiffLine>());
                e.Handled = true;
                return;
            }

            _dragBaselineSelected = modifiers.HasFlag(ModifierKeys.Control)
                ? host.DiffLines.Where(l => l.IsSelected).ToHashSet()
                : new HashSet<DiffLine>();

            if (!modifiers.HasFlag(ModifierKeys.Control))
            {
                foreach (var l in host.DiffLines) l.IsSelected = false;
            }

            _dragAnchorLine = line;
            _lastAnchorLine = line;
            _isDragging = true;
            ApplyRangeSelection(host.DiffLines, line, line, _dragBaselineSelected);

            border.CaptureMouse();
            e.Handled = true;
        }

        private void OnDiffLineMouseMove(object sender, MouseEventArgs e)
        {
            if (!_isDragging || _dragAnchorLine == null) return;

            if (e.LeftButton != MouseButtonState.Pressed)
            {
                EndDrag(sender as IInputElement);
                return;
            }

            if (DataContext is not IDiffLineHost host) return;

            // The mouse is captured on the row where the drag started, so `sender`'s own
            // DataContext never changes during the drag - hit-test against the whole
            // ItemsControl to find whichever row is actually under the cursor right now.
            var hitLine = FindDiffLineUnderCursor(e);
            if (hitLine == null) return;

            ApplyRangeSelection(host.DiffLines, _dragAnchorLine, hitLine, _dragBaselineSelected);
        }

        private void OnDiffLineMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            EndDrag(sender as IInputElement);
        }

        private void EndDrag(IInputElement? capturedElement)
        {
            _isDragging = false;
            _dragAnchorLine = null;
            capturedElement?.ReleaseMouseCapture();
        }

        // The list shares a single ContextMenu (see the XAML) - point it at the line under the
        // cursor so the menu items' bindings and click handlers see that DiffLine, exactly as
        // they did when every row carried its own menu. Right-clicking empty space shows nothing.
        private void OnDiffContextMenuOpening(object sender, ContextMenuEventArgs e)
        {
            var line = FindDiffLineAt(Mouse.GetPosition(DiffLinesItemsControl));
            if (line == null || DiffLinesItemsControl.ContextMenu == null)
            {
                e.Handled = true;
                return;
            }
            DiffLinesItemsControl.ContextMenu.DataContext = line;
        }

        private DiffLine? FindDiffLineUnderCursor(MouseEventArgs e)
        {
            return FindDiffLineAt(e.GetPosition(DiffLinesItemsControl));
        }

        private DiffLine? FindDiffLineAt(Point position)
        {
            var hit = VisualTreeHelper.HitTest(DiffLinesItemsControl, position)?.VisualHit;
            while (hit != null)
            {
                if (hit is FrameworkElement { DataContext: DiffLine line }) return line;
                hit = VisualTreeHelper.GetParent(hit);
            }
            return null;
        }

        // Sets IsSelected for every line to (already selected before this drag) OR (within the
        // [anchor,current] range AND actually selectable) - re-evaluated on every call so
        // dragging back and forth during a single gesture correctly adds and removes lines from
        // just this drag's own tentative range without touching a separate prior selection.
        // Context lines are selectable (copying a range often wants the unchanged lines around
        // an edit too) - only Header/CollapsedContext rows, which carry no real file content,
        // are excluded.
        private static void ApplyRangeSelection(IList<DiffLine> diffLines, DiffLine anchor, DiffLine current, HashSet<DiffLine> baseline)
        {
            var anchorIndex = diffLines.IndexOf(anchor);
            var currentIndex = diffLines.IndexOf(current);
            if (anchorIndex < 0 || currentIndex < 0) return;

            var (start, end) = anchorIndex <= currentIndex ? (anchorIndex, currentIndex) : (currentIndex, anchorIndex);

            for (var i = 0; i < diffLines.Count; i++)
            {
                var line = diffLines[i];
                var inDragRange = i >= start && i <= end && line.Type is DiffLineType.Added or DiffLineType.Deleted or DiffLineType.Context;
                line.IsSelected = baseline.Contains(line) || inDragRange;
            }
        }

        private void OnRevertSelectedLinesClicked(object sender, RoutedEventArgs e)
        {
            if (DataContext is WorkingChangesViewModel { CanRevertSelectedLines: true } vm)
            {
                vm.RevertSelectedLinesCommand.Execute(null);
            }
        }

        // Copies the current selection if there is one, otherwise just the line that was
        // right-clicked - matches the common "act on the line under the cursor when nothing's
        // selected" convention. Strips each line's leading +/-/space diff marker so what lands
        // on the clipboard is the actual code, not diff syntax.
        private void OnCopyLinesClicked(object sender, RoutedEventArgs e)
        {
            if (DataContext is not IDiffLineHost host) return;
            if (sender is not MenuItem { DataContext: DiffLine clickedLine }) return;

            var selected = host.DiffLines.Where(l => l.IsSelected).ToList();
            var linesToCopy = selected.Count > 0 ? selected : new List<DiffLine> { clickedLine };

            var text = string.Join(Environment.NewLine, linesToCopy
                .Where(l => l.Type is DiffLineType.Added or DiffLineType.Deleted or DiffLineType.Context)
                .Select(l => l.Text.Length > 0 ? l.Text.Substring(1) : l.Text));

            if (!string.IsNullOrEmpty(text) && !ClipboardHelper.TrySetText(text))
            {
                MessageBox.Show(
                    "Could not copy to clipboard - it's in use by another app. Try again.",
                    "Copy Line(s)", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
    }
}
