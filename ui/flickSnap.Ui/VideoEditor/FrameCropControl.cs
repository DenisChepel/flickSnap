using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using FlickSnap.VideoSDK.Composition;
using FlickSnap.VideoSDK.Model;

namespace FlickSnap.UI.VideoEditor
{
    /// <summary>
    /// The frame crop's "Draw crop" surface: laid over the whole preview while the uncropped canvas
    /// is on show, it dims what the crop cuts away and offers a handle on every edge and corner of
    /// the kept region. Dragging one moves that edge (a corner moves two); the canvas behind it
    /// does not move or rescale. Nothing is written while the pointer is down: the release raises
    /// <see cref="Committed"/> with the new insets, which is one undo entry.
    /// </summary>
    public sealed class FrameCropControl : Control
    {
        [Flags]
        private enum Edge
        {
            None = 0,
            Left = 1,
            Top = 2,
            Right = 4,
            Bottom = 8,
        }

        /// <summary>How far from an edge a press still grabs it, in DIPs.</summary>
        private const double GrabPad = 8;

        private static readonly Cursor WestEast = new Cursor(StandardCursorType.SizeWestEast);
        private static readonly Cursor NorthSouth = new Cursor(StandardCursorType.SizeNorthSouth);
        private static readonly Cursor TopLeft = new Cursor(StandardCursorType.TopLeftCorner);
        private static readonly Cursor TopRight = new Cursor(StandardCursorType.TopRightCorner);
        private static readonly Cursor BottomLeft = new Cursor(StandardCursorType.BottomLeftCorner);
        private static readonly Cursor BottomRight = new Cursor(StandardCursorType.BottomRightCorner);

        private CropRect _crop = new CropRect();
        private Edge _dragEdge;
        private IPointer _dragPointer;
        private Point _dragStart;
        private CropRect _dragOrigin;

        public FrameCropControl()
        {
            Focusable = true;
        }

        /// <summary>The whole (uncropped) output canvas on screen, in this control's
        /// coordinates.</summary>
        public Rect CanvasRect { get; set; }

        /// <summary>The canvas size in pixels, for the size readout.</summary>
        public Size CanvasPixelSize { get; set; }

        /// <summary>Raised on release with the insets the drag produced (fractions of the
        /// canvas).</summary>
        public event EventHandler<CropRect> Committed;

        /// <summary>Whether a drag is in flight.</summary>
        public bool IsDragging => _dragPointer != null;

        /// <summary>Shows <paramref name="crop"/> (null for none) unless a drag is in flight, which
        /// keeps its own until it lands.</summary>
        public void SetCrop(CropRect crop)
        {
            if (IsDragging)
                return;

            _crop = crop?.Clone() ?? new CropRect();
            InvalidateVisual();
        }

        /// <summary>Drops a drag in flight without committing it.</summary>
        public void Cancel()
        {
            var pointer = _dragPointer;
            _dragPointer = null;
            _dragEdge = Edge.None;
            if (_dragOrigin != null)
                _crop = _dragOrigin;
            _dragOrigin = null;
            if (pointer?.Captured == this)
                pointer.Capture(null);
            InvalidateVisual();
        }

        private Rect KeptRect(CropRect crop)
        {
            var c = CanvasRect;
            return new Rect(
                c.X + crop.Left * c.Width,
                c.Y + crop.Top * c.Height,
                Math.Max(0, c.Width * (1 - crop.Left - crop.Right)),
                Math.Max(0, c.Height * (1 - crop.Top - crop.Bottom)));
        }

        private Edge HitEdge(Point p)
        {
            var r = KeptRect(_crop);
            if (r.Width <= 0 || r.Height <= 0)
                return Edge.None;

            // a small region keeps its middle for nothing, so both edges stay grabbable
            double pad = Math.Min(GrabPad, Math.Min(r.Width, r.Height) / 3);
            bool inX = p.X >= r.Left - pad && p.X <= r.Right + pad;
            bool inY = p.Y >= r.Top - pad && p.Y <= r.Bottom + pad;
            if (!inX || !inY)
                return Edge.None;

            var edge = Edge.None;
            if (Math.Abs(p.X - r.Left) <= pad)
                edge |= Edge.Left;
            else if (Math.Abs(p.X - r.Right) <= pad)
                edge |= Edge.Right;
            if (Math.Abs(p.Y - r.Top) <= pad)
                edge |= Edge.Top;
            else if (Math.Abs(p.Y - r.Bottom) <= pad)
                edge |= Edge.Bottom;
            return edge;
        }

        private static Cursor CursorFor(Edge edge) => edge switch
        {
            Edge.Left or Edge.Right => WestEast,
            Edge.Top or Edge.Bottom => NorthSouth,
            Edge.Left | Edge.Top => TopLeft,
            Edge.Right | Edge.Bottom => BottomRight,
            Edge.Right | Edge.Top => TopRight,
            Edge.Left | Edge.Bottom => BottomLeft,
            _ => Cursor.Default,
        };

        protected override void OnPointerPressed(PointerPressedEventArgs e)
        {
            base.OnPointerPressed(e);
            if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || IsDragging)
                return;

            e.Handled = true; // the canvas underneath stays still while the frame is cropped
            var p = e.GetPosition(this);
            var edge = HitEdge(p);
            if (edge == Edge.None || CanvasRect.Width <= 0 || CanvasRect.Height <= 0)
                return;

            _dragEdge = edge;
            _dragPointer = e.Pointer;
            _dragStart = p;
            _dragOrigin = _crop.Clone();
            e.Pointer.Capture(this);
        }

        protected override void OnPointerMoved(PointerEventArgs e)
        {
            base.OnPointerMoved(e);
            var p = e.GetPosition(this);
            if (e.Pointer != _dragPointer)
            {
                Cursor = CursorFor(HitEdge(p));
                return;
            }

            var origin = _dragOrigin;
            double dx = (p.X - _dragStart.X) / CanvasRect.Width;
            double dy = (p.Y - _dragStart.Y) / CanvasRect.Height;
            var next = origin.Clone();
            double max = Project.MaxFrameCropSum;
            if (_dragEdge.HasFlag(Edge.Left))
                next.Left = Math.Clamp(origin.Left + dx, 0, max - origin.Right);
            if (_dragEdge.HasFlag(Edge.Right))
                next.Right = Math.Clamp(origin.Right - dx, 0, max - origin.Left);
            if (_dragEdge.HasFlag(Edge.Top))
                next.Top = Math.Clamp(origin.Top + dy, 0, max - origin.Bottom);
            if (_dragEdge.HasFlag(Edge.Bottom))
                next.Bottom = Math.Clamp(origin.Bottom - dy, 0, max - origin.Top);

            _crop = next;
            e.Handled = true;
            InvalidateVisual();
        }

        protected override void OnPointerReleased(PointerReleasedEventArgs e)
        {
            base.OnPointerReleased(e);
            if (e.Pointer != _dragPointer || e.InitialPressMouseButton != MouseButton.Left)
                return;

            var result = _crop.Clone();
            _dragPointer = null;
            _dragEdge = Edge.None;
            _dragOrigin = null;
            e.Pointer.Capture(null);
            e.Handled = true;
            InvalidateVisual();
            Committed?.Invoke(this, result);
        }

        protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
        {
            base.OnPointerCaptureLost(e);
            if (e.Pointer == _dragPointer)
                Cancel();
        }

        public override void Render(DrawingContext context)
        {
            base.Render(context);

            // hit-testable everywhere, so a press on the letterbox is ours too
            context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));

            var canvas = CanvasRect;
            if (canvas.Width <= 0 || canvas.Height <= 0)
                return;

            var kept = KeptRect(_crop);

            // dim what the crop cuts away, so the kept frame reads at a glance
            var shade = new SolidColorBrush(Colors.Black, 0.6);
            using (context.PushClip(canvas))
            {
                context.FillRectangle(shade, new Rect(canvas.Left, canvas.Top, canvas.Width, kept.Top - canvas.Top));
                context.FillRectangle(shade, new Rect(canvas.Left, kept.Bottom, canvas.Width, canvas.Bottom - kept.Bottom));
                context.FillRectangle(shade, new Rect(canvas.Left, kept.Top, kept.Left - canvas.Left, kept.Height));
                context.FillRectangle(shade, new Rect(kept.Right, kept.Top, canvas.Right - kept.Right, kept.Height));
            }

            // the canvas's own extent, so the user sees how much there is to give back
            var dash = new DashStyle(new double[] { 4, 3 }, 0);
            context.DrawRectangle(null, new Pen(new SolidColorBrush(Colors.White, 0.35), 1) { DashStyle = dash }, canvas);

            var accent = new SolidColorBrush(AppStyles.AccentColor);
            context.DrawRectangle(null, new Pen(new SolidColorBrush(Colors.Black, 0.5), 3), kept);
            context.DrawRectangle(null, new Pen(accent, 1.5), kept);

            // thirds, as a framing aid
            var thirds = new Pen(new SolidColorBrush(Colors.White, 0.25), 1);
            for (int i = 1; i < 3; i++)
            {
                double x = kept.Left + kept.Width * i / 3;
                double y = kept.Top + kept.Height * i / 3;
                context.DrawLine(thirds, new Point(x, kept.Top), new Point(x, kept.Bottom));
                context.DrawLine(thirds, new Point(kept.Left, y), new Point(kept.Right, y));
            }

            DrawHandles(context, kept);
            DrawSizeLabel(context, kept);
        }

        private static void DrawHandles(DrawingContext context, Rect r)
        {
            var fill = Brushes.White;
            var outline = new Pen(new SolidColorBrush(Colors.Black, 0.55), 1);
            const double bar = 22, thick = 5, corner = 14;

            void Box(Rect box) => context.DrawRectangle(fill, outline, box, 2, 2);

            // edge bars, centered on each side
            Box(new Rect(r.Center.X - bar / 2, r.Top - thick / 2, bar, thick));
            Box(new Rect(r.Center.X - bar / 2, r.Bottom - thick / 2, bar, thick));
            Box(new Rect(r.Left - thick / 2, r.Center.Y - bar / 2, thick, bar));
            Box(new Rect(r.Right - thick / 2, r.Center.Y - bar / 2, thick, bar));

            // corner brackets
            foreach (var (x, y, sx, sy) in new[]
            {
                (r.Left, r.Top, 1.0, 1.0), (r.Right, r.Top, -1.0, 1.0),
                (r.Left, r.Bottom, 1.0, -1.0), (r.Right, r.Bottom, -1.0, -1.0),
            })
            {
                double ox = x - thick / 2, oy = y - thick / 2;
                Box(new Rect(sx > 0 ? ox : ox - corner + thick, oy, corner, thick));
                Box(new Rect(ox, sy > 0 ? oy : oy - corner + thick, thick, corner));
            }
        }

        private void DrawSizeLabel(DrawingContext context, Rect kept)
        {
            if (CanvasPixelSize.Width <= 0 || CanvasPixelSize.Height <= 0)
                return;

            var output = new OutputSettings
            {
                WidthPx = (int)CanvasPixelSize.Width,
                HeightPx = (int)CanvasPixelSize.Height,
                Crop = _crop,
            };
            var window = FrameCrop.Resolve(output);
            var text = new FormattedText($"{window.Width} × {window.Height}",
                System.Globalization.CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                Typeface.Default, 12, Brushes.White);

            var pad = new Thickness(6, 3);
            var box = new Rect(kept.Center.X - (text.Width / 2) - pad.Left,
                kept.Top + 10, text.Width + pad.Left + pad.Right, text.Height + pad.Top + pad.Bottom);
            if (box.Bottom > kept.Bottom - 4)
                return; // no room inside the kept region

            context.DrawRectangle(new SolidColorBrush(Colors.Black, 0.65), null, box, 4, 4);
            context.DrawText(text, new Point(box.X + pad.Left, box.Y + pad.Top));
        }
    }
}
