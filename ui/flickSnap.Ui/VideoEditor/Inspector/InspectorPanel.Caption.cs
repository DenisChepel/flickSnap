using System;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using FlickSnap.Drawing.Graphics;
using FlickSnap.Drawing.Tools;
using FlickSnap.VideoSDK.Model;

namespace FlickSnap.UI.VideoEditor.Inspector
{
    public partial class InspectorPanel
    {
        private const InlineTextStyle AllCaptionStyles =
            InlineTextStyle.Bold | InlineTextStyle.Italic | InlineTextStyle.Underline;

        private Guid _captionId;
        private string _captionText;
        private TextStyleRun[] _captionRuns;
        private InlineTextPresenter _captionPresenter;
        private InlineTextEdit _captionEdit;
        private bool _syncCaption;

        private void InitializeCaptionEditor()
        {
            txtText.Bind(TextBox.CaretBrushProperty, new Binding(nameof(TextBox.Foreground)) { Source = txtText });
            txtText.TemplateApplied += (_, e) =>
            {
                _captionPresenter = e.NameScope.Find<InlineTextPresenter>("PART_TextPresenter");
                if (_captionPresenter == null || e.NameScope.Find<Panel>("captionCaretLayer") is not { } layer
                    || e.NameScope.Find<ScrollViewer>("PART_ScrollViewer") is not { } scroll)
                    return;
                var caret = new TextBoxEditCaret(txtText, () => scroll.Viewport.Width + 2);
                layer.Children.Add(caret);
                caret.SetPresenter(_captionPresenter);
                scroll.ScrollChanged += (_, _) => caret.InvalidateVisual();
                RefreshCaptionControls();
            };
            txtText.TextChanging += (_, _) =>
            {
                if (!_syncCaption && _captionEdit is { Restoring: false } edit)
                    edit.UpdateText(txtText.Text ?? "");
            };
            txtText.PropertyChanged += (_, e) =>
            {
                if (e.Property == TextBox.SelectionStartProperty || e.Property == TextBox.SelectionEndProperty)
                    RefreshCaptionButtons();
            };
            txtText.AddHandler(InputElement.KeyDownEvent, CaptionKeyDown, RoutingStrategies.Tunnel);
            txtText.AddHandler(InputElement.PointerPressedEvent, (_, _) => _captionEdit?.ClearTypingStyle(),
                RoutingStrategies.Tunnel);
            txtText.PastingFromClipboard += PasteCaption;
            txtText.CopyingToClipboard += CopyCaption;
            txtText.CuttingToClipboard += CopyCaption;
            captionBold.Click += (_, _) => ToggleCaptionStyle(InlineTextStyle.Bold);
            captionItalic.Click += (_, _) => ToggleCaptionStyle(InlineTextStyle.Italic);
            captionUnderline.Click += (_, _) => ToggleCaptionStyle(InlineTextStyle.Underline);
        }

        private void SyncCaptionEditor()
        {
            var (id, text, styles) = _vm?.Caption ?? default;
            var current = ToCaptionStyles(_captionRuns);
            if (id == _captionId && text == _captionText && current.AsSpan().SequenceEqual(styles))
                return;

            _syncCaption = true;
            try
            {
                _captionId = id;
                _captionText = text;
                _captionRuns = styles?.Select(run => new TextStyleRun(run.Start, run.Length,
                    new TextStyle(AllCaptionStyles, (InlineTextStyle)run.Style))).ToArray();
                _captionEdit = id == Guid.Empty ? null : new InlineTextEdit(
                    txtText, () => _captionText, () => _captionRuns, WriteCaption);
                txtText.Text = text ?? "";
                RefreshCaptionControls();
            }
            finally
            {
                _syncCaption = false;
            }
        }

        private static CaptionStyleRun[] ToCaptionStyles(TextStyleRun[] runs) =>
            runs?.Where(run => run.Style.Resolve(InlineTextStyle.None) != InlineTextStyle.None)
                .Select(run => new CaptionStyleRun(run.Start, run.Length,
                    (CaptionStyle)run.Style.Resolve(InlineTextStyle.None))).ToArray();

        private void WriteCaption(string text, TextStyleRun[] runs)
        {
            _captionText = text;
            _captionRuns = runs;
            var styles = ToCaptionStyles(runs);
            _vm?.EditCaption(_captionId, text, styles is { Length: > 0 } ? styles : null);
            RefreshCaptionControls();
        }

        private void RefreshCaptionControls()
        {
            _captionPresenter?.SetStyles(_captionRuns);
            RefreshCaptionButtons();
        }

        private void RefreshCaptionButtons()
        {
            var style = _captionEdit?.CurrentStyle ?? InlineTextStyle.None;
            captionBold.IsChecked = style.HasFlag(InlineTextStyle.Bold);
            captionItalic.IsChecked = style.HasFlag(InlineTextStyle.Italic);
            captionUnderline.IsChecked = style.HasFlag(InlineTextStyle.Underline);
        }

        private void ToggleCaptionStyle(InlineTextStyle style)
        {
            if (_captionEdit == null)
                return;
            _captionEdit.Toggle(style);
            txtText.Focus();
            RefreshCaptionButtons();
        }

        private void CaptionKeyDown(object sender, KeyEventArgs e)
        {
            if (_captionEdit is not { } edit)
                return;

            edit.Backspacing = e.Key == Key.Back;
            if (e.Key is Key.Left or Key.Right or Key.Up or Key.Down or Key.Home or Key.End
                or Key.PageUp or Key.PageDown or Key.Escape)
                edit.ClearTypingStyle();

            var primary = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
            if (e.Key == Key.A && (e.KeyModifiers == primary || e.KeyModifiers == KeyModifiers.Control))
            {
                edit.ClearTypingStyle();
                txtText.SelectAll();
                e.Handled = true;
                return;
            }

            if ((e.Key == Key.Z && (e.KeyModifiers == primary || e.KeyModifiers == (primary | KeyModifiers.Shift)))
                || (e.Key == Key.Y && e.KeyModifiers == primary))
            {
                edit.Undo(e.Key == Key.Y || e.KeyModifiers.HasFlag(KeyModifiers.Shift));
                e.Handled = true;
                return;
            }

            var style = e.KeyModifiers == primary ? e.Key switch
            {
                Key.B => InlineTextStyle.Bold,
                Key.I => InlineTextStyle.Italic,
                Key.U => InlineTextStyle.Underline,
                _ => InlineTextStyle.None,
            } : InlineTextStyle.None;
            if (style != InlineTextStyle.None)
            {
                ToggleCaptionStyle(style);
                e.Handled = true;
            }
        }

        private async void PasteCaption(object sender, RoutedEventArgs e)
        {
            if (_captionEdit is not { } edit || TopLevel.GetTopLevel(txtText)?.Clipboard is not { } clipboard)
                return;
            e.Handled = true;
            var (text, runs) = await InlineTextClipboard.ReadAsync(clipboard);
            if (!ReferenceEquals(edit, _captionEdit) || string.IsNullOrEmpty(text))
                return;
            if (runs == null)
                txtText.SelectedText = text;
            else
                edit.Paste(text, runs);
        }

        private async void CopyCaption(object sender, RoutedEventArgs e)
        {
            if (_captionEdit is not { } edit || TopLevel.GetTopLevel(txtText)?.Clipboard is not { } clipboard)
                return;
            var (text, runs) = edit.GetSelectedFragment();
            if (string.IsNullOrEmpty(text))
                return;
            e.Handled = true;
            var start = txtText.SelectionStart;
            var end = txtText.SelectionEnd;
            var body = _captionText;
            if (await InlineTextClipboard.WriteAsync(clipboard, text, runs)
                && e.RoutedEvent == TextBox.CuttingToClipboardEvent
                && ReferenceEquals(edit, _captionEdit) && body == _captionText
                && start == txtText.SelectionStart && end == txtText.SelectionEnd)
                txtText.SelectedText = "";
        }
    }
}
