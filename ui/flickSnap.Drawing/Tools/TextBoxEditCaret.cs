using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace FlickSnap.Drawing.Tools
{
    /// <summary>Keeps the visible caret inside a Text Box even when the layout gives trailing
    /// whitespace an advance beyond the box. Text indices and selection still belong to Avalonia.</summary>
    public sealed class TextBoxEditCaret : Control
    {
        private readonly TextBox _editor;
        private readonly Func<double> _rightLimit;
        private TextPresenter _presenter;
        private readonly DispatcherTimer _blinkTimer = new();
        private bool _showCaret;
        private bool _attached;

        public TextBoxEditCaret(TextBox editor, Func<double> rightLimit = null)
        {
            _editor = editor;
            _rightLimit = rightLimit;
            IsHitTestVisible = false;
            _blinkTimer.Tick += (_, _) =>
            {
                _showCaret = !_showCaret;
                InvalidateVisual();
            };
        }

        protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
        {
            base.OnAttachedToVisualTree(e);
            _attached = true;
            _editor.PropertyChanged += EditorPropertyChanged;
            if (_presenter != null)
                _presenter.CaretBoundsChanged += PresenterCaretBoundsChanged;
            ResetCaretBlink();
        }

        protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
        {
            _editor.PropertyChanged -= EditorPropertyChanged;
            if (_presenter != null)
                _presenter.CaretBoundsChanged -= PresenterCaretBoundsChanged;
            _attached = false;
            _blinkTimer.Stop();
            base.OnDetachedFromVisualTree(e);
        }

        public void SetPresenter(TextPresenter presenter)
        {
            if (_attached && _presenter != null)
                _presenter.CaretBoundsChanged -= PresenterCaretBoundsChanged;
            _presenter = presenter;
            if (_attached && _presenter != null)
                _presenter.CaretBoundsChanged += PresenterCaretBoundsChanged;
            InvalidateVisual();
        }

        private void PresenterCaretBoundsChanged(object sender, EventArgs e) => InvalidateVisual();

        private void EditorPropertyChanged(object sender, AvaloniaPropertyChangedEventArgs e)
        {
            if (e.Property == TextBox.CaretBrushProperty)
                InvalidateVisual();
            else if (e.Property == IsFocusedProperty || e.Property == TextBox.CaretIndexProperty
                || e.Property == TextBox.SelectionStartProperty || e.Property == TextBox.SelectionEndProperty
                || e.Property == TextBox.CaretBlinkIntervalProperty)
                ResetCaretBlink();
        }

        private void ResetCaretBlink()
        {
            _blinkTimer.Stop();
            _showCaret = _editor.IsFocused;
            if (_showCaret && _editor.CaretBlinkInterval > TimeSpan.Zero)
            {
                _blinkTimer.Interval = _editor.CaretBlinkInterval;
                _blinkTimer.Start();
            }
            InvalidateVisual();
        }

        public override void Render(DrawingContext context)
        {
            if (!_showCaret || _editor.SelectionStart != _editor.SelectionEnd || _editor.CaretBrush is not { } brush
                || _presenter == null)
                return;

            var caret = _presenter.CursorRectangle;
            if (_presenter.TranslatePoint(caret.Position, this) is not { } position)
                return;

            // Round outward from the text and leave the entire one-unit stroke inside the box.
            var right = Math.Min(Bounds.Width, _rightLimit?.Invoke() ?? Bounds.Width);
            var x = Math.Clamp(Math.Ceiling(position.X) + 0.5, 0.5, Math.Max(0.5, right - 0.5));
            context.DrawLine(new Pen(brush), new Point(x, position.Y), new Point(x, position.Y + caret.Height));
        }
    }
}
