using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using FlickSnap.Drawing.Graphics;

namespace FlickSnap.Drawing.Tools
{
    internal class ToolText : ToolBase
    {
        // Alignment fudge so the TextBox text lines up with the rendered GraphicText body (re-tuned in
        // WP15). WPF needed -2 because its TextBox kept a 2px internal inset even with Style=null;
        // Avalonia's chrome-less ControlTheme below (Padding 0, template = ScrollViewer+TextPresenter)
        // has no inset, so the correct value here is 0 — measured empirically by diffing rendered vs.
        // edit-mode frames (leftmost text ink matched exactly; Y needed no fudge in either port).
        internal const double TEXTBOX_ALIGN_X = 0;

        private GraphicText _newText;
        private GraphicText _editText;
        private TextBox _txtBox;
        private TextBoxEditCaret _editCaret;
        private string _oldText;
        private TextStyleRun[] _oldRuns;
        private InlineTextEdit _inlineEdit;
        private WindowBase _topLevel;
        private EventHandler _deactivatedHandler;

        private static ControlTheme _editTextBoxTheme;

        public ToolText(Func<Cursor> cursorFn = null, SnapMode snapMode = SnapMode.None) : base(cursorFn ?? (() => CursorResources.Text), snapMode)
        { }

        /// <summary>The graphic a press creates.</summary>
        protected virtual GraphicText CreateGraphic(DrawingCanvas canvas, Point pt) => new GraphicText(canvas, pt);

        /// <summary>Places the new graphic at the pointer while the press drags it around.</summary>
        protected virtual void PlaceGraphic(GraphicText graphic, Point pt)
        {
            graphic.Left = pt.X;
            graphic.Top = pt.Y;
            graphic.Normalize();
        }

        protected override void OnMouseDownImpl(DrawingCanvas canvas, Point pt)
        {
            _newText = CreateGraphic(canvas, pt);
            _newText.IsSelected = true;
            canvas.GraphicsList.Add(_newText);
            OnMouseMoveImpl(canvas, pt);
        }

        protected override void OnMouseMoveImpl(DrawingCanvas canvas, Point pt)
        {
            if (_newText != null)
                PlaceGraphic(_newText, pt);
        }

        protected override void OnMouseUpImpl(DrawingCanvas canvas)
        {
            if (_newText != null)
            {
                CreateTextBox(_newText, canvas, true);
                _newText = null;
            }
        }

        public void CreateTextBox(GraphicText graphicsText, DrawingCanvas drawingCanvas, bool newGraphic = false)
        {
            if (_txtBox != null || _editText != null)
                AbortOperation(drawingCanvas);

            graphicsText.Editing = true;
            _editText = graphicsText;

            _txtBox = new TextBox();
            // decision #40: WPF "Style = null" → minimal local ControlTheme (transparent chrome, Padding 0)
            _txtBox.Theme = GetEditTextBoxTheme();
            _txtBox.FontFamily = FontUtil.CreateSafe(graphicsText.FontName);
            _txtBox.FontSize = graphicsText.FontSize;
            _txtBox.FontStretch = graphicsText.FontStretch;
            _txtBox.FontStyle = graphicsText.FontStyle;
            _txtBox.FontWeight = graphicsText.FontWeight;
            _txtBox.Width = Double.NaN;
            _txtBox.Height = Double.NaN;
            _txtBox.Background = Brushes.Transparent;
            _txtBox.Text = graphicsText.Body;
            _txtBox.BorderThickness = new Thickness(0, 0, 0, 0);
            _txtBox.BorderBrush = Brushes.Transparent;
            _txtBox.Tag = graphicsText;
            _txtBox.AcceptsReturn = true;

            // type in the color the committed text will be drawn in (it contrasts with the fill)
            var textBrush = new SolidColorBrush(graphicsText.TextColor);
            _txtBox.Foreground = textBrush;
            _txtBox.CaretBrush = textBrush;

            _oldText = newGraphic ? "" : graphicsText.Body;
            _oldRuns = graphicsText.InlineStyles;

            if (!drawingCanvas.IsOverlayMode && graphicsText is not (GraphicStickyNote or GraphicCount))
            {
                var initialStyle = drawingCanvas.NewInlineTextStyle;
                var inlineEdit = new InlineTextEdit(_txtBox, graphicsText,
                    newGraphic && initialStyle.Mask != InlineTextStyle.None ? initialStyle : null);
                _inlineEdit = inlineEdit;
                drawingCanvas.ActiveInlineTextTool = this;
                _txtBox.IsUndoEnabled = false;
                _txtBox.TemplateApplied += (_, e) =>
                    inlineEdit.Presenter = e.NameScope.Find<InlineTextPresenter>("PART_TextPresenter");
                _txtBox.PropertyChanged += (_, e) =>
                {
                    if (e.Property == TextBox.SelectionStartProperty || e.Property == TextBox.SelectionEndProperty)
                        drawingCanvas.NotifyInlineTextStyleChanged();
                };
                _txtBox.AddHandler(InputElement.PointerPressedEvent, (_, _) => inlineEdit.ClearTypingStyle(),
                    RoutingStrategies.Tunnel);
                _txtBox.PastingFromClipboard += async (sender, e) =>
                {
                    if (sender is not TextBox editor || TopLevel.GetTopLevel(editor)?.Clipboard is not { } clipboard)
                        return;
                    e.Handled = true;
                    var (text, runs) = await InlineTextClipboard.ReadAsync(clipboard).ConfigureAwait(true);
                    if (!ReferenceEquals(editor, _txtBox) || string.IsNullOrEmpty(text))
                        return;
                    if (runs == null)
                        editor.SelectedText = text;
                    else
                    {
                        inlineEdit.Paste(text, runs);
                        RefreshInlineEdit(drawingCanvas);
                    }
                };
            }

            if (graphicsText is GraphicTextSquare)
            {
                var caret = new TextBoxEditCaret(_txtBox);
                _editCaret = caret;
                _txtBox.TemplateApplied += (_, e) =>
                    caret.SetPresenter(e.NameScope.Find<TextPresenter>("PART_TextPresenter"));
            }
            drawingCanvas.Children.Add(_txtBox);
            if (_editCaret != null)
                drawingCanvas.Children.Add(_editCaret);
            drawingCanvas.SetTextEditing(true);
            drawingCanvas.NotifyInlineTextStyleChanged();

            if (graphicsText is GraphicStickyNote note)
            {
                // a sticky note centers and wraps its text, refits the font size and grows as it
                // fills up, so the editor does the same and follows the note on every keystroke
                _txtBox.TextAlignment = TextAlignment.Center;
                _txtBox.TextWrapping = TextWrapping.Wrap;
                _txtBox.RenderTransformOrigin = new RelativePoint(0, 0, RelativeUnit.Relative);
                PlaceOverNote(note);
            }
            else
            {
                _txtBox.TextWrapping = TextWrapping.Wrap;
                _txtBox.RenderTransformOrigin = new RelativePoint(0, 0, RelativeUnit.Relative);
                PlaceOverText(graphicsText);
            }

            Dispatcher.UIThread.Post(() =>
            {
                if (_txtBox == null)
                    return;
                _txtBox.Focus();
                // all text starts selected, for new graphics and double-click edits alike
                _txtBox.SelectAll();
            });

            // decision #39: WPF LostFocus + LostKeyboardFocus → LostFocus once + TopLevel.Deactivated
            _txtBox.LostFocus += (_, _) => FinishEdit(drawingCanvas);
            _topLevel = TopLevel.GetTopLevel(drawingCanvas) as WindowBase;
            if (_topLevel != null)
            {
                _deactivatedHandler = (_, _) => FinishEdit(drawingCanvas);
                _topLevel.Deactivated += _deactivatedHandler;
            }

            // decision #38: WPF PreviewKeyDown → tunnel KeyDown handler
            _txtBox.AddHandler(InputElement.KeyDownEvent, (sender, e) =>
            {
                if (_inlineEdit != null && HandleInlineKey(drawingCanvas, e))
                    e.Handled = true;
                else if (e.Key == Key.Escape)
                {
                    e.Handled = true;
                    AbortOperation(drawingCanvas);
                }

                // Enter without modifiers - Shift+Enter should be available for new-lines.
                else if (e.Key == Key.Return && e.KeyModifiers == KeyModifiers.None)
                {
                    e.Handled = true;
                    FinishEdit(drawingCanvas);
                }
            }, RoutingStrategies.Tunnel);

            _txtBox.TextChanging += (sender, e) =>
            {
                if (!ReferenceEquals(sender, _txtBox))
                    return;
                var text = _txtBox.Text ?? "";
                if (_inlineEdit is { } inline)
                {
                    if (inline.Restoring)
                        return;
                    inline.UpdateText(text);
                    RefreshInlineEdit(drawingCanvas);
                    return;
                }
                graphicsText.Body = text;
                if (graphicsText is GraphicStickyNote stickyNote)
                    PlaceOverNote(stickyNote);
                else
                    PlaceOverText(graphicsText);
            };

            // Notes:
            // TextBox context menu is set to null
            // The reason I did this is the following:
            // I must hide textbox when user clicks anywhere
            // outside of textbox, outside of this program window,
            // or any other window pops up and steals focus.
            // The only function which works for all these cases for 100%
            // is the lost-focus handling. However, focus loss
            // is raised also when textbox context menu is shown, and this
            // breaks all logic. To keep things consistent, I don't allow
            // showing context menu.
            _txtBox.ContextFlyout = null;
            _txtBox.ContextMenu = null;
        }

        internal InlineTextStyle CurrentInlineStyle => _inlineEdit?.CurrentStyle ?? InlineTextStyle.None;

        internal void ToggleInlineStyle(DrawingCanvas canvas, InlineTextStyle style)
        {
            if (_inlineEdit == null || style is not (InlineTextStyle.Bold or InlineTextStyle.Italic or InlineTextStyle.Underline))
                return;
            _inlineEdit.Toggle(style);
            RefreshInlineEdit(canvas);
        }

        private void RefreshInlineEdit(DrawingCanvas canvas)
        {
            _inlineEdit.Presenter?.RefreshStyles();
            PlaceOverText(_editText);
            canvas.NotifyInlineTextStyleChanged();
        }

        private bool HandleInlineKey(DrawingCanvas canvas, KeyEventArgs e)
        {
            _inlineEdit.Backspacing = e.Key == Key.Back;
            if (e.Key is Key.Left or Key.Right or Key.Up or Key.Down or Key.Home or Key.End
                or Key.PageUp or Key.PageDown)
                _inlineEdit.ClearTypingStyle();

            var primary = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
            if (e.Key == Key.A && (e.KeyModifiers == KeyModifiers.Control || e.KeyModifiers == primary))
            {
                _inlineEdit.ClearTypingStyle();
                _txtBox.SelectAll();
                return true;
            }
            if (e.KeyModifiers == primary)
            {
                var style = e.Key switch
                {
                    Key.B => InlineTextStyle.Bold,
                    Key.I => InlineTextStyle.Italic,
                    Key.U => InlineTextStyle.Underline,
                    _ => InlineTextStyle.None,
                };
                if (style != InlineTextStyle.None)
                {
                    ToggleInlineStyle(canvas, style);
                    return true;
                }
            }
            if ((e.Key == Key.Z && (e.KeyModifiers == primary || e.KeyModifiers == (primary | KeyModifiers.Shift)))
                || (e.Key == Key.Y && e.KeyModifiers == primary))
            {
                _inlineEdit.Undo(e.Key == Key.Y || e.KeyModifiers.HasFlag(KeyModifiers.Shift));
                RefreshInlineEdit(canvas);
                return true;
            }
            return false;
        }

        private void PlaceOverText(GraphicText text)
        {
            var width = text.TextLayoutWidth;
            _txtBox.MaxWidth = width;
            _txtBox.Width = text.BoxWidth > 0 || text is GraphicTextSquare ? width : double.NaN;
            var origin = new Point(text.Left + text.Padding + TEXTBOX_ALIGN_X, text.Top + text.Padding) + text.TextOffset;
            Canvas.SetLeft(_txtBox, origin.X);
            Canvas.SetTop(_txtBox, origin.Y);

            var center = text.CenterOfRotation;
            _txtBox.RenderTransform = text.Angle == 0 ? null : new RotateTransform(text.Angle,
                center.X - origin.X, center.Y - origin.Y);
            if (_editCaret != null)
            {
                Canvas.SetLeft(_editCaret, origin.X);
                Canvas.SetTop(_editCaret, origin.Y);
                _editCaret.Width = Math.Max(0, text.Right - text.Padding - origin.X);
                _editCaret.Height = Math.Max(0, text.Bottom - origin.Y);
                _editCaret.RenderTransformOrigin = _txtBox.RenderTransformOrigin;
                _editCaret.RenderTransform = _txtBox.RenderTransform;
            }
        }

        private void PlaceOverNote(GraphicStickyNote note)
        {
            var bounds = note.TextRect;
            _txtBox.FontSize = note.FittedFontSize;
            PlaceEditor(bounds, note);
        }

        private void PlaceEditor(Rect bounds, GraphicText text)
        {
            _txtBox.Width = bounds.Width;
            Canvas.SetLeft(_txtBox, bounds.Left);
            Canvas.SetTop(_txtBox, bounds.Top);

            // Rotate around the graphic's center, with the editor's origin at its top-left.
            var center = text.CenterOfRotation;
            _txtBox.RenderTransform = new RotateTransform(text.Angle, center.X - bounds.Left, center.Y - bounds.Top);
        }

        public override void AbortOperation(DrawingCanvas canvas)
        {
            if (_newText != null)
            {
                canvas.GraphicsList.Remove(_newText);
                _newText = null;
            }

            if (_editText != null)
            {
                if (String.IsNullOrEmpty(_oldText))
                {
                    // if this textbox is brand new, remove it
                    canvas.GraphicsList.Remove(_editText);
                }
                else
                {
                    // otherwise, revert it to it's previous text
                    _editText.Editing = false;
                    _editText.InlineStyles = _oldRuns;
                    _editText.Body = _oldText;
                    _editText.Normalize();
                    // the overlay leaves nothing selected, unless the edit came from its select tool
                    _editText.IsSelected = !canvas.IsOverlayMode || canvas.Tool == ToolType.Pointer;
                }

                _editText = null;
            }

            if (_txtBox != null)
            {
                // null the field before removal so re-entrant LostFocus (fired by removing the focused
                // control) cannot run FinishEdit/AbortOperation against a half-torn-down state.
                var txtBox = _txtBox;
                _txtBox = null;
                EndInlineEdit(canvas);
                DetachDeactivated();
                RemoveEditCaret(canvas);
                canvas.Children.Remove(txtBox);
                canvas.SetTextEditing(false);
            }

            // This enables back all ApplicationCommands,
            // which are disabled while textbox is active.
            canvas.Focus();
        }

        private void FinishEdit(DrawingCanvas drawingCanvas)
        {
            if (_txtBox == null || _editText == null || String.IsNullOrWhiteSpace(_txtBox.Text))
            {
                AbortOperation(drawingCanvas);
                return;
            }

            var newText = _txtBox.Text.Trim();
            if (_inlineEdit != null)
            {
                _inlineEdit.UpdateText(_txtBox.Text);
                _inlineEdit.Trim(_txtBox.Text);
            }
            else
                _editText.Body = newText;

            _editText.Editing = false;
            _editText.Normalize();
            if (newText != _oldText || !_oldRuns.AsSpan().SequenceEqual(_editText.InlineStyles))
            {
                drawingCanvas.AddCommandToHistory(false);
            }

            // the overlay leaves nothing selected, unless the edit came from its select tool
            _editText.IsSelected = !drawingCanvas.IsOverlayMode || drawingCanvas.Tool == ToolType.Pointer;

            // null the fields before removal so re-entrant LostFocus is a no-op (see AbortOperation)
            var txtBox = _txtBox;
            _txtBox = null;
            _editText = null;
            EndInlineEdit(drawingCanvas);
            DetachDeactivated();
            RemoveEditCaret(drawingCanvas);
            drawingCanvas.Children.Remove(txtBox);
            drawingCanvas.SetTextEditing(false);

            // This enables back all ApplicationCommands,
            // which are disabled while textbox is active.
            drawingCanvas.Focus();
        }

        private void EndInlineEdit(DrawingCanvas canvas)
        {
            if (_inlineEdit == null)
                return;
            _inlineEdit = null;
            canvas.ActiveInlineTextTool = null;
            canvas.NotifyInlineTextStyleChanged();
        }

        private void RemoveEditCaret(DrawingCanvas canvas)
        {
            if (_editCaret == null)
                return;
            canvas.Children.Remove(_editCaret);
            _editCaret = null;
        }

        private void DetachDeactivated()
        {
            if (_topLevel != null && _deactivatedHandler != null)
                _topLevel.Deactivated -= _deactivatedHandler;
            _topLevel = null;
            _deactivatedHandler = null;
        }

        private static ControlTheme GetEditTextBoxTheme()
        {
            if (_editTextBoxTheme != null)
                return _editTextBoxTheme;

            // Minimal TextBox theme: transparent chrome in every state, Padding 0, black text/caret.
            // The template is just a ScrollViewer + TextPresenter (the required template parts), so none of
            // the Fluent pseudo-class backgrounds/borders ever appear.
            var theme = new ControlTheme(typeof(TextBox));
            theme.Setters.Add(new Setter(TemplatedControl.BackgroundProperty, Brushes.Transparent));
            theme.Setters.Add(new Setter(TemplatedControl.BorderBrushProperty, Brushes.Transparent));
            theme.Setters.Add(new Setter(TemplatedControl.BorderThicknessProperty, new Thickness(0)));
            theme.Setters.Add(new Setter(TemplatedControl.PaddingProperty, new Thickness(0)));
            theme.Setters.Add(new Setter(TemplatedControl.ForegroundProperty, Brushes.Black));
            theme.Setters.Add(new Setter(Layoutable.MinWidthProperty, 0d));
            theme.Setters.Add(new Setter(Layoutable.MinHeightProperty, 0d));
            // bound through to the template's ScrollViewer: TextBox coerces it to Disabled while
            // wrapping (a sticky note's editor), which hands the text the editor's width to wrap at —
            // a fixed Hidden would keep measuring it unbounded, all on one line
            theme.Setters.Add(new Setter(ScrollViewer.HorizontalScrollBarVisibilityProperty, ScrollBarVisibility.Hidden));
            theme.Setters.Add(new Setter(TextBox.CaretBrushProperty, Brushes.Black));
            theme.Setters.Add(new Setter(TextBox.SelectionBrushProperty, new SolidColorBrush(Color.FromArgb(0x80, 0x33, 0x99, 0xFF))));
            theme.Setters.Add(new Setter(TemplatedControl.TemplateProperty, new FuncControlTemplate<TextBox>((tb, ns) =>
            {
                var presenter = tb.Tag is GraphicText graphic && tb.IsUndoEnabled == false
                    ? new InlineTextPresenter(graphic)
                    : new TextPresenter();
                presenter.Name = "PART_TextPresenter";
                presenter[!TextPresenter.TextProperty] = new TemplateBinding(TextBox.TextProperty) { Mode = BindingMode.TwoWay };
                presenter[!TextPresenter.CaretIndexProperty] = new TemplateBinding(TextBox.CaretIndexProperty);
                presenter[!TextPresenter.SelectionStartProperty] = new TemplateBinding(TextBox.SelectionStartProperty);
                presenter[!TextPresenter.SelectionEndProperty] = new TemplateBinding(TextBox.SelectionEndProperty);
                presenter[!TextPresenter.TextAlignmentProperty] = new TemplateBinding(TextBox.TextAlignmentProperty);
                presenter[!TextPresenter.TextWrappingProperty] = new TemplateBinding(TextBox.TextWrappingProperty);
                presenter[!TextPresenter.SelectionBrushProperty] = new TemplateBinding(TextBox.SelectionBrushProperty);
                presenter[!TextPresenter.SelectionForegroundBrushProperty] = new TemplateBinding(TextBox.SelectionForegroundBrushProperty);
                presenter[!Layoutable.MarginProperty] = new TemplateBinding(TemplatedControl.PaddingProperty);
                presenter.RegisterInNameScope(ns);

                var scrollViewer = new ScrollViewer
                {
                    Name = "PART_ScrollViewer",
                    [!ScrollViewer.HorizontalScrollBarVisibilityProperty] = new TemplateBinding(ScrollViewer.HorizontalScrollBarVisibilityProperty),
                    VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
                    Content = presenter,
                };
                scrollViewer.RegisterInNameScope(ns);

                if (tb.Tag is GraphicTextSquare)
                    presenter.CaretBrush = Brushes.Transparent;
                else
                    presenter[!TextPresenter.CaretBrushProperty] = new TemplateBinding(TextBox.CaretBrushProperty);
                return scrollViewer;
            })));

            _editTextBoxTheme = theme;
            return theme;
        }
    }
}
