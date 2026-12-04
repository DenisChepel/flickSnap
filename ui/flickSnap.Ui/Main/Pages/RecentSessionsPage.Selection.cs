using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.VisualTree;
using FlickSnap.Localization;
using FlickSnap.UI.Controls;
using FlickSnap.UI.Dialogs;
using FlickSnap.UI.Helpers;

namespace FlickSnap.UI
{
    /// <summary>
    /// The Recent list's selection, Explorer style: a click selects one row, Ctrl (Cmd on macOS)
    /// toggles a row, Shift selects the run from the last clicked row, and Ctrl+Shift adds that run.
    /// Every date group is its own ListBox, so no one list can hold a selection that spans them: the
    /// page keeps it here, in row order across all groups, and writes it into each list. While two or
    /// more rows are selected the header shows a button that deletes all of them.
    /// </summary>
    public partial class RecentSessionsPage
    {
        private readonly HashSet<SessionInfo> _selected = new(ReferenceEqualityComparer.Instance);

        // where a Shift range starts: the last row clicked without Shift. Also the row the
        // selection is restored around after a rebuild.
        private SessionInfo _anchor;

        // set while the page writes _selected into the lists, whose SelectionChanged would otherwise
        // read their own partial view back as the whole selection.
        private bool _syncingSelection;

        // set from a mouse press on a row until its release: the ListBox does its own (single-list)
        // selection on that click, which the page then writes over with the one it worked out.
        private bool _pointerSelecting;

        private readonly DockPanel _header;
        private Button _deleteSelectedButton;
        private Button _clearSelectionButton;
        private TextBlock _deleteSelectedLabel;
        private StackPanel _selectionActions;

        private DockPanel BuildHeader()
        {
            var deleteIcon = new PathIcon { Width = 14, Height = 14 };
            deleteIcon.Bind(PathIcon.DataProperty, deleteIcon.GetResourceObservable("IconDelete"));
            _deleteSelectedLabel = new TextBlock { VerticalAlignment = VerticalAlignment.Center };

            _deleteSelectedButton = new Button
            {
                Classes = { "Danger" },
                VerticalAlignment = VerticalAlignment.Center,
                MinHeight = 0,
                Padding = new Thickness(12, 0),
                FontSize = 13,
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 6,
                    Children = { deleteIcon, _deleteSelectedLabel },
                },
            };
            _deleteSelectedButton.Click += DeleteSelectedClicked;

            var clearIcon = new PathIcon { Width = 12, Height = 12 };
            clearIcon.Bind(PathIcon.DataProperty, clearIcon.GetResourceObservable("IconClose"));
            // the header lives in the window, outside this page's styles, so nothing from
            // Button.rowAction reaches it.
            _clearSelectionButton = new Button
            {
                VerticalAlignment = VerticalAlignment.Center,
                MinHeight = 0,
                Padding = new Thickness(8, 0),
                Content = clearIcon,
            };
            _clearSelectionButton.Click += (s, e) => SetSelection(Array.Empty<SessionInfo>());

            _selectionActions = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 4,
                Margin = new Thickness(0, 0, 12, 0),
                VerticalAlignment = VerticalAlignment.Center,
                IsVisible = false,
                Children = { _deleteSelectedButton, _clearSelectionButton },
            };
            DockPanel.SetDock(_selectionActions, Dock.Left);

            // the buttons take the filter strip's own height: anything taller would grow the
            // window's header row the moment they appear and shift the whole page down.
            _filterBar.PropertyChanged += (s, e) =>
            {
                if (e.Property == BoundsProperty)
                    MatchFilterBarHeight();
            };
            MatchFilterBarHeight();

            RefreshSelectionUi();

            // a DockPanel rather than a StackPanel: the filter strip collapses into a dropdown when
            // it runs out of width, which it only finds out if it is measured against what is left.
            return new DockPanel
            {
                LastChildFill = true,
                Children = { _selectionActions, _filterBar },
            };
        }

        private void MatchFilterBarHeight()
        {
            var height = _filterBar.Bounds.Height;
            if (height <= 0)
                return;

            _deleteSelectedButton.Height = height;
            _clearSelectionButton.Height = height;
        }

        /// <summary>Shows the delete button for two or more selected rows, with the count on it.</summary>
        private void RefreshSelectionUi()
        {
            if (_selectionActions == null)
                return;

            _selectionActions.IsVisible = _selected.Count >= 2;
            if (!_selectionActions.IsVisible)
                return;

            // read on every change rather than once, so a language switch reaches them too.
            _deleteSelectedLabel.Text = Loc.T("Recent_DeleteSelected", _selected.Count);
            ToolTip.SetTip(_deleteSelectedButton, Loc.T("Recent_DeleteSelectedTip"));
            var clear = Loc.T("Recent_ClearSelection");
            ToolTip.SetTip(_clearSelectionButton, clear);
            Avalonia.Automation.AutomationProperties.SetName(_clearSelectionButton, clear);
        }

        private void HookSelectionInput()
        {
            // tunnel: the page decides the selection before the row's ListBox makes its own.
            AddHandler(PointerPressedEvent, RowPointerPressed, RoutingStrategies.Tunnel);
            // handledEventsToo: the ListBoxItem marks the press handled once it has selected.
            AddHandler(PointerPressedEvent, RowPointerSettled, RoutingStrategies.Bubble, handledEventsToo: true);
            AddHandler(PointerReleasedEvent, RowPointerReleased, RoutingStrategies.Bubble, handledEventsToo: true);
            AddHandler(PointerCaptureLostEvent, (s, e) => EndPointerSelection(), RoutingStrategies.Bubble, handledEventsToo: true);
            AddHandler(KeyDownEvent, SelectAllKeyDown, RoutingStrategies.Tunnel);
        }

        private IEnumerable<ListBox> SessionLists()
        {
            return this.GetVisualDescendants().OfType<ListBox>().Where(l => l.Classes.Contains("sessions"));
        }

        /// <summary>Every row on the page, top to bottom across all groups: the order a Shift range
        /// runs in.</summary>
        private List<SessionInfo> AllRows()
        {
            return Groups.SelectMany(g => g.Items).ToList();
        }

        private List<SessionInfo> SelectedInRowOrder()
        {
            return AllRows().Where(_selected.Contains).ToList();
        }

        private void SelectOnly(SessionInfo session)
        {
            _anchor = session;
            SetSelection(new[] { session });
        }

        private void SetSelection(IEnumerable<SessionInfo> sessions)
        {
            _selected.Clear();
            foreach (var session in sessions)
            {
                if (session != null)
                    _selected.Add(session);
            }

            ApplySelectionToLists();
            RefreshSelectionUi();
        }

        /// <summary>Drops whatever a rebuild left off the page. Run before the lists are thrown
        /// away; the new ones get the selection back from <see cref="RestoreSelection"/>.</summary>
        private void PruneSelection(IEnumerable<SessionInfo> rows)
        {
            var onPage = new HashSet<SessionInfo>(rows, ReferenceEqualityComparer.Instance);
            _selected.IntersectWith(onPage);
            if (_anchor != null && !onPage.Contains(_anchor))
                _anchor = null;

            RefreshSelectionUi();
        }

        /// <summary>Puts the selection back into a freshly rebuilt page. A pulse still waiting for
        /// its row (see <see cref="FocusSession"/>) runs from here once the rebuild that delayed it
        /// is done.</summary>
        private void RestoreSelection()
        {
            var focus = _pulseSession != null && _selected.Contains(_pulseSession) ? _pulseSession : _anchor;
            if (focus == null || !TrySelectSession(focus, scrollIntoView: false))
                ApplySelectionToLists();
        }

        /// <summary>Writes <see cref="_selected"/> into every group's ListBox.</summary>
        private void ApplySelectionToLists()
        {
            _syncingSelection = true;
            try
            {
                foreach (var list in SessionLists())
                {
                    if (list.ItemsSource is not IList<SessionInfo> items)
                        continue;

                    // a list scrolls its newly selected row into view on its own, and a range that
                    // spans several groups would have each of them pull the page somewhere else. The
                    // scrolls the page does want (FocusSession) are explicit.
                    var autoScroll = list.AutoScrollToSelectedItem;
                    list.AutoScrollToSelectedItem = false;

                    var model = list.Selection;
                    model.BeginBatchUpdate();
                    try
                    {
                        model.Clear();
                        for (var i = 0; i < items.Count; i++)
                        {
                            if (_selected.Contains(items[i]))
                                model.Select(i);
                        }

                        // keyboard Shift+arrows extend from the anchor, so it follows the click.
                        if (_anchor != null && _selected.Contains(_anchor))
                        {
                            var anchorIndex = items.IndexOf(_anchor);
                            if (anchorIndex >= 0)
                                model.AnchorIndex = anchorIndex;
                        }
                    }
                    finally
                    {
                        model.EndBatchUpdate();
                        list.AutoScrollToSelectedItem = autoScroll;
                    }
                }
            }
            finally
            {
                _syncingSelection = false;
            }
        }

        /// <summary>Works out what a mouse press on a row selects. A press on one of the row's own
        /// buttons belongs to that button and selects nothing, as before. Touch is left to the
        /// ListBox, which selects on release so a swipe can scroll.</summary>
        private void RowPointerPressed(object sender, PointerPressedEventArgs e)
        {
            if (e.Pointer.Type == PointerType.Touch || e.Source is not Visual source)
                return;

            var container = source.FindAncestorOfType<ListBoxItem>(includeSelf: true);
            if (container?.DataContext is not SessionInfo session
                || container.FindAncestorOfType<ListBox>() is not { } list
                || !list.Classes.Contains("sessions"))
            {
                return;
            }

            if (source.FindAncestorOfType<Button>(includeSelf: true) is { } button && container.IsVisualAncestorOf(button))
                return;

            var point = e.GetCurrentPoint(container).Properties;
            if (!point.IsLeftButtonPressed && !point.IsRightButtonPressed)
                return;

            var command = CommandModifiers();
            var toggle = (e.KeyModifiers & command) != 0;
            var range = e.KeyModifiers.HasFlag(KeyModifiers.Shift);

            if (point.IsRightButtonPressed)
            {
                // the context menu acts on the selection it was opened over; a row outside it
                // becomes the selection, as in Explorer.
                if (!_selected.Contains(session))
                    SelectOnly(session);
            }
            else if (range && _anchor != null)
            {
                var rows = AllRows();
                var from = rows.IndexOf(_anchor);
                var to = rows.IndexOf(session);
                if (from < 0 || to < 0)
                {
                    SelectOnly(session);
                }
                else
                {
                    var run = rows.GetRange(Math.Min(from, to), Math.Abs(to - from) + 1);
                    SetSelection(toggle ? _selected.Concat(run).ToList() : run);
                }
            }
            else if (toggle)
            {
                _anchor = session;
                if (!_selected.Remove(session))
                    _selected.Add(session);

                ApplySelectionToLists();
                RefreshSelectionUi();
            }
            else
            {
                SelectOnly(session);
            }

            _pointerSelecting = true;
        }

        /// <summary>The row's ListBox has made its own selection by now; this puts the page's back.</summary>
        private void RowPointerSettled(object sender, PointerPressedEventArgs e)
        {
            if (_pointerSelecting)
                ApplySelectionToLists();
        }

        private void RowPointerReleased(object sender, PointerReleasedEventArgs e)
        {
            EndPointerSelection();
        }

        private void EndPointerSelection()
        {
            if (!_pointerSelecting)
                return;

            // a ListBox that selects on release rather than on press has just done so.
            ApplySelectionToLists();
            _pointerSelecting = false;
        }

        private KeyModifiers CommandModifiers()
        {
            var config = this.GetPlatformSettings()?.HotkeyConfiguration;
            return config?.CommandModifiers ?? KeyModifiers.Control;
        }

        /// <summary>Ctrl+A in the list selects every row on the page, not just the focused group's.</summary>
        private void SelectAllKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Source is not Visual source
                || source.FindAncestorOfType<ListBox>(includeSelf: true) is not { } list
                || !list.Classes.Contains("sessions"))
            {
                return;
            }

            var gestures = this.GetPlatformSettings()?.HotkeyConfiguration.SelectAll;
            var isSelectAll = gestures != null
                ? gestures.Any(g => g.Matches(e))
                : e.Key == Key.A && e.KeyModifiers == KeyModifiers.Control;
            if (!isSelectAll)
                return;

            e.Handled = true;
            var rows = AllRows();
            _anchor ??= rows.FirstOrDefault();
            SetSelection(rows);
        }

        /// <summary>A list changed its own selection — the keyboard (arrows, Shift+arrows) or a
        /// touch tap. That list's selection becomes the page's, and the other groups clear.</summary>
        private void SessionSelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_syncingSelection || _pointerSelecting)
                return;

            // a list emptied by a rebuild or by its rows being deleted is not the user deselecting.
            if (sender is not ListBox list || list.SelectedItems is not { Count: > 0 } items)
                return;

            var picked = items.OfType<SessionInfo>().ToList();
            if (picked.Count == 1)
                _anchor = picked[0];

            SetSelection(picked);
        }

        private async void DeleteSelectedClicked(object sender, RoutedEventArgs e)
        {
            var sessions = SelectedInRowOrder();
            if (sessions.Count > 0)
                await DeleteManyWithConfirmation(sessions);
        }

        /// <summary>
        /// Deletes several entries behind one confirmation. Follows <see cref="DeleteWithConfirmation"/>
        /// entry by entry: a GIF conversion or render still being written is canceled, an entry open
        /// in an editor is skipped, and when any entry keeps its file outside its session directory
        /// the user chooses between keeping those files and deleting them as well.
        /// </summary>
        private async Task DeleteManyWithConfirmation(IReadOnlyList<SessionInfo> sessions)
        {
            if (sessions.Count == 1)
            {
                await DeleteWithConfirmation(sessions[0]);
                return;
            }

            var inFlight = sessions.Where(s => s.ActiveGifConversion != null || s.ActiveRender != null).ToList();
            var open = sessions.Where(s => !inFlight.Contains(s) && s.OpenEditor != null).ToList();
            var finished = sessions.Where(s => !inFlight.Contains(s) && s.OpenEditor == null).ToList();

            var count = inFlight.Count + finished.Count;
            if (count == 0)
            {
                await NiceDialog.ShowNoticeAsync(this, NiceDialogIcon.Information, Loc.T("Recent_DeleteManyAllOpen"));
                return;
            }

            // only one left once the open ones are set aside: its own dialog says more about it.
            if (count == 1)
            {
                await DeleteWithConfirmation(inFlight.Concat(finished).Single());
                return;
            }

            var skipped = open.Count > 0 ? " " + Loc.T("Recent_DeleteManySkipped", open.Count) : "";
            var title = Loc.T("Recent_DeleteManyTitle", count);

            var external = new Dictionary<SessionInfo, string>(ReferenceEqualityComparer.Instance);
            foreach (var session in finished)
            {
                if (GetExternalContentPath(session) is { } path)
                    external[session] = path;
            }

            var deleteFiles = false;
            if (external.Count == 0)
            {
                if (!await NiceDialog.ShowDialogAsync(this, NiceDialogIcon.Warning,
                        Loc.T("Recent_DeleteManyStored") + skipped, title,
                        Loc.T("Recent_Delete"), Loc.T("Recent_Cancel")))
                {
                    return;
                }
            }
            else
            {
                var choice = await NiceDialog.ShowThreeWayPromptAsync(this, NiceDialogIcon.Warning,
                    Loc.T("Recent_DeleteManyExternal", external.Count) + skipped, title,
                    Loc.T("Recent_RemoveFromRecents"), Loc.T("Recent_DeleteBoth"), Loc.T("Recent_Cancel"));

                if (choice == MessageDialogChoice.Cancel)
                    return;

                deleteFiles = choice == MessageDialogChoice.Alternate;
            }

            foreach (var session in inFlight)
            {
                // canceling is what removes these rows (see DeleteWithConfirmation).
                if (session.ActiveGifConversion is { } conversion)
                    conversion.Cancel();
                else
                    session.ActiveRender?.Cancel();
            }

            var failed = new List<string>();
            foreach (var session in finished)
            {
                // an editor opened while the dialog was up: that entry stays, as it would have been
                // skipped had it been open before.
                if (session.OpenEditor != null)
                    continue;

                if (deleteFiles && external.TryGetValue(session, out var path))
                {
                    try
                    {
                        File.Delete(path);
                    }
                    catch (Exception ex)
                    {
                        // the entry still goes, as in the single delete; the file is reported below.
                        System.Diagnostics.Debug.WriteLine("Delete session file failed: " + ex);
                        SentryConfig.CaptureHandled(ex, "recents.delete-file");
                        failed.Add(path);
                    }
                }

                SessionManager.Current.DeleteSession(session);
            }

            if (failed.Count > 0)
            {
                await NiceDialog.ShowNoticeAsync(this, NiceDialogIcon.Error,
                    Loc.T("Recent_DeleteFilesFailed", String.Join(Environment.NewLine, failed)),
                    Loc.T("Recent_DeleteFailed"));
            }
        }
    }
}
