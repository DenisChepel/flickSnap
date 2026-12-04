using System;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using FlickSnap.VideoSDK.Composition;
using FlickSnap.VideoSDK.Editing;
using FlickSnap.VideoSDK.Model;
using FlickSnap.VideoSDK.Playback;

namespace FlickSnap.UI.VideoEditor
{
    /// <summary>
    /// The letterboxed preview surface. It computes the video rectangle by hand (the
    /// Stretch.Uniform math) rather than letting an Image do it, because the composed picture and
    /// the transform gizmo must both be positioned against the *video* rectangle, not the control
    /// bounds. The picture itself is drawn by <see cref="PreviewDrawOperation"/> — the whole
    /// project composed by the SDK's <c>FrameComposer</c>, which is the same code the render runs,
    /// so the preview is WYSIWYG by construction.
    ///
    /// Hosts, in z-order: the composed video (this control's own render), an optional poster image
    /// (shown until the first decoded frame lands) and the <see cref="Gizmo"/> (or, for a zoom
    /// item or a line, the <see cref="ZoomFocus"/> reticle or the <see cref="ShapeHandles"/>),
    /// which is re-positioned on every layout pass, and the preview re-runs that pass on every project
    /// change, selection change and playhead move. That is what keeps gizmo drags, the inspector's
    /// numerics and the composed picture in lockstep: all three read the one model in
    /// <see cref="Session"/>, and none of them caches an item.
    ///
    /// A press that reaches the panel itself (not the gizmo) selects whatever item is composed under
    /// the pointer at the playhead, or clears the selection on bare canvas.
    /// </summary>
    public sealed class VideoPreviewControl : Panel
    {
        private readonly PreviewGpuState _gpu = new PreviewGpuState();
        private CompositionPlayer _player;
        private EditorSession _session;
        private Project _project;

        /// <summary>While a crop is being drawn: the item it is drawn on, and the isolated copy of
        /// <see cref="_project"/> the picture is composed from instead (see
        /// <see cref="CropDrawMath.BuildIsolatedProject"/>). Empty / null otherwise.</summary>
        private Guid _cropDrawItemId;
        private Project _cropDrawProject;

        /// <summary>Whether the current snapshot holds a looping wallpaper on a visible row — the
        /// preview's repaint gate for the playhead (see <see cref="PositionTicks"/>).</summary>
        private bool _animatedBackground;

        /// <summary>The size of what is on show, in video pixels: the frame crop's window, or the
        /// whole canvas while the frame crop is being edited.</summary>
        private Size _videoPixelSize;

        /// <summary>The output canvas, and the frame crop's window into it, in canvas
        /// pixels.</summary>
        private Size _canvasPixelSize;
        private Rect _frameWindowPx;
        private bool _frameCropEditing;
        private long _positionTicks;
        private int _renderPending;
        private bool _sawFirstFrame;

        private readonly PreviewSurface _surface;
        private double _previewZoom = 1;
        private Point _zoomAnchorInFrame;
        private Point _zoomAnchorInView;
        private Vector _previewPan;
        private static readonly Cursor PanCursor = new Cursor(StandardCursorType.SizeAll);
        private IDisposable[] _panCursors;
        private IPointer _panPointer;
        private Point _panPosition;

        static VideoPreviewControl()
        {
            AffectsArrange<VideoPreviewControl>(FitToWindowProperty);
        }

        public VideoPreviewControl()
        {
            // hit-testable background so a click on the letterbox (not the gizmo) can deselect
            Background = Brushes.Transparent;

            // the gizmo follows the composed picture, which the composer does NOT bound to the
            // frame (see ResolveGizmoRect), so an item taller than the frame really is arranged
            // past this control's edges — clip it here rather than letting the chrome draw over
            // the timeline and the sidebar.
            ClipToBounds = true;

            // Panel.Render is sealed, so the composed picture is drawn by a dedicated (bottom)
            // child rather than by the panel itself.
            _surface = new PreviewSurface(this) { IsHitTestVisible = false };
            PosterImage = new Image { Stretch = Stretch.Uniform };
            Gizmo = new TransformGizmoControl();
            ZoomFocus = new ZoomFocusControl();
            ShapeHandles = new ShapeHandlesControl();
            CropDraw = new CropDrawControl { IsVisible = false };
            FrameCrop = new FrameCropControl { IsVisible = false };

            Children.Add(_surface);
            Children.Add(PosterImage);
            Children.Add(Gizmo);
            Children.Add(ZoomFocus);
            Children.Add(ShapeHandles); // on top: its handles may sit past the video rect's edge
            Children.Add(CropDraw);
            Children.Add(FrameCrop);
            AddHandler(PointerPressedEvent, BeginSpacePan, RoutingStrategies.Tunnel);

            PointerPressed += OnCanvasPressed;
            AddHandler(PointerWheelChangedEvent, OnPreviewWheel, RoutingStrategies.Tunnel);
        }

        /// <summary>Poster/loading image shown until the first decoded frame lands.</summary>
        public Image PosterImage { get; }

        /// <summary>The transform gizmo (outline + handles only — the picture is composed). It has
        /// no geometry of its own: this control resolves the selected item's composed rect and
        /// arranges the gizmo onto it, or onto nothing when there is no gizmo to show.</summary>
        public TransformGizmoControl Gizmo { get; }

        /// <summary>The zoom effect's focal-point reticle, shown (over the whole video rect, in
        /// place of the gizmo) while a zoom item is selected with the playhead inside its span —
        /// the zoom overlay's answer to the gizmo, resolved the same way on every layout pass.</summary>
        public ZoomFocusControl ZoomFocus { get; }

        /// <summary>The start, end and bend handles of a selected line, arrow or double arrow,
        /// shown (over the whole preview, in place of the gizmo) while one is selected with the
        /// playhead inside its span: a line's geometry is its endpoints, not a box.</summary>
        public ShapeHandlesControl ShapeHandles { get; }

        /// <summary>The "Draw crop" surface, up (over the whole preview) only while
        /// <see cref="CropDrawItemId"/> names an item.</summary>
        public CropDrawControl CropDraw { get; }

        /// <summary>The frame crop's edge handles, up (over the whole preview) only while
        /// <see cref="FrameCropEditing"/>.</summary>
        public FrameCropControl FrameCrop { get; }

        /// <summary>
        /// While true the whole uncropped canvas is on show and <see cref="FrameCrop"/> takes the
        /// presses: the frame crop is edited by dragging its edges, the dimmed band showing what
        /// is cut. The other overlays stand down. Pure view state.
        /// </summary>
        public bool FrameCropEditing
        {
            get => _frameCropEditing;
            set
            {
                if (_frameCropEditing == value)
                    return;

                _frameCropEditing = value;
                if (!value)
                    FrameCrop.Cancel();
                FrameCrop.IsVisible = value;
                UpdateShownSize();
                InvalidateArrange();
                RequestRender();
            }
        }

        /// <summary>The whole output canvas on screen as of the last arrange, in local
        /// coordinates: <see cref="VideoRect"/> is the part of it that is on show (the frame
        /// crop's window), and every overlay places items against this one, because item geometry
        /// is measured against the canvas, not the cropped frame.</summary>
        public Rect CanvasRect { get; private set; }

        /// <summary>
        /// The item a crop is being drawn on, or <see cref="Guid.Empty"/> for the normal preview.
        /// While set, the picture is composed from an isolated copy of the project — that item's row
        /// alone, unzoomed, its whole source picture shown — the gizmo and the other overlays stand
        /// down, and <see cref="CropDraw"/> takes the presses. Pure view state: nothing in the
        /// project changes until a drag finishes.
        /// </summary>
        public Guid CropDrawItemId
        {
            get => _cropDrawItemId;
            set
            {
                if (_cropDrawItemId == value)
                    return;

                _cropDrawItemId = value;
                _cropDrawProject = CropDrawMath.BuildIsolatedProject(_project, value);
                CropDraw.Reset();
                CropDraw.IsVisible = value != Guid.Empty;
                UpdateShownSize(); // the whole canvas is on show while a crop is drawn
                InvalidateArrange();
                RequestRender();
            }
        }

        /// <summary>The letterboxed video rectangle from the last arrange, in local coordinates.</summary>
        public Rect VideoRect { get; private set; }

        public static readonly StyledProperty<bool> FitToWindowProperty =
            AvaloniaProperty.Register<VideoPreviewControl, bool>(nameof(FitToWindow), false);

        /// <summary>
        /// Sets the baseline for preview zoom and clears manual zoom when toggled. Fit fills
        /// the padded preview while preserving aspect ratio. With Fit off, the baseline also
        /// caps magnification at 100% so a small recording can be shown at its native resolution.
        /// </summary>
        public bool FitToWindow
        {
            get => GetValue(FitToWindowProperty);
            set => SetValue(FitToWindowProperty, value);
        }

        protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
        {
            base.OnPropertyChanged(change);
            if (change.Property == FitToWindowProperty)
            {
                _previewZoom = 1;
                _previewPan = default;
            }
        }

        /// <summary>Device pixels per video pixel as of the last arrange — 1.0 is 100%. Zero until
        /// the frame size is known. Changes raise <see cref="ZoomChanged"/>.</summary>
        public double ZoomScale { get; private set; }

        /// <summary>Raised (off the layout pass) when <see cref="ZoomScale"/> changes, so the top
        /// bar's readout can follow wheel zoom, resize, Fit or an output-resolution change.</summary>
        public event EventHandler ZoomChanged;

        /// <summary>
        /// The editing session the gizmo and the click hit-test read. The preview follows its
        /// project and selection changes itself (the window only feeds it composed snapshots and the
        /// playhead), because gizmo placement depends on all three.
        /// </summary>
        public EditorSession Session
        {
            get => _session;
            set
            {
                if (ReferenceEquals(_session, value))
                    return;

                if (_session != null)
                {
                    _session.ProjectChanged -= Session_ProjectChanged;
                    _session.SelectionChanged -= Session_SelectionChanged;
                }

                _session = value;

                if (_session != null)
                {
                    _session.ProjectChanged += Session_ProjectChanged;
                    _session.SelectionChanged += Session_SelectionChanged;
                }

                Gizmo.Session = value;
                ZoomFocus.Session = value;
                ShapeHandles.Session = value;
                InvalidateArrange();
            }
        }

        /// <summary>The playhead, in timeline ticks — the gizmo only shows while the selected item's
        /// span covers it (an item that is not on screen must not be draggable on screen). Pushed by
        /// the window's position readout, which is the one funnel every position change passes
        /// through.</summary>
        public long PositionTicks
        {
            get => _positionTicks;
            set
            {
                if (_positionTicks == value)
                    return;

                _positionTicks = value;
                InvalidateArrange();

                // An animated wallpaper is the one thing on the canvas whose picture changes with
                // the playhead alone. Everything else that moves does so because a decoded frame
                // arrived, and OnFrameArrived is what repaints for it — so a project that is only a
                // backdrop (or a stretch of one with no footage under it) would play and scrub with
                // a frozen loop without this. Gated on the project rather than repainting on every
                // position change, because that is thirty full composes a second bought for nothing
                // when there is no wallpaper to move.
                if (_animatedBackground)
                    RequestRender();
            }
        }

        /// <summary>Attaches the player whose frames and clock the preview composes. Frame arrivals
        /// (decode threads) schedule a render pass.</summary>
        public void AttachPlayer(CompositionPlayer player)
        {
            if (ReferenceEquals(_player, player))
                return;

            if (_player != null)
            {
                _player.FrameSource.FrameArrived -= OnFrameArrived;
                _player.StateChanged -= OnPlayerStateChanged;
            }

            _player = player;

            if (_player != null)
            {
                _player.FrameSource.FrameArrived += OnFrameArrived;
                _player.StateChanged += OnPlayerStateChanged;
            }

            RequestRender();
        }

        /// <summary>Points the preview at the current project snapshot (every edit produces a
        /// fresh one).</summary>
        public void SetProject(Project project)
        {
            _project = project;
            _cropDrawProject = _cropDrawItemId == Guid.Empty ? null
                : CropDrawMath.BuildIsolatedProject(project, _cropDrawItemId);
            // read once per snapshot rather than per playhead move: every edit hands us a fresh
            // project, so this is exactly as current as the picture is
            _animatedBackground = BackgroundCatalog.ProjectHasAnimatedBackground(project);
            RequestRender();
        }

        /// <summary>Schedules a compose pass. Safe to call from any thread and self-coalescing —
        /// frames arrive from decode threads far faster than the display refreshes.</summary>
        public void RequestRender()
        {
            if (Interlocked.Exchange(ref _renderPending, 1) == 1)
                return;

            Dispatcher.UIThread.Post(() =>
            {
                Interlocked.Exchange(ref _renderPending, 0);
                _surface.InvalidateVisual();
            }, DispatcherPriority.Render);
        }

        private void OnFrameArrived()
        {
            if (!_sawFirstFrame)
            {
                _sawFirstFrame = true;
                Dispatcher.UIThread.Post(() => PosterImage.IsVisible = false);
            }

            RequestRender();
        }

        /// <summary>The poster normally leaves with the first decoded frame, but a project whose
        /// every video track is hidden (a session saved that way) opens with no video pipeline at
        /// all, so no frame ever arrives — the poster would sit there as a phantom of the hidden
        /// picture, at the recording's own size rather than the item's. Once the open lands,
        /// a player with nothing to decode retires the poster itself.</summary>
        private void OnPlayerStateChanged(object sender, PlayerState state)
        {
            if (_sawFirstFrame || !ReferenceEquals(sender, _player))
                return;
            if (state is PlayerState.Idle or PlayerState.Opening or PlayerState.Failed)
                return;
            if (_player.FrameSource.HasVideoStreams)
                return;

            _sawFirstFrame = true;
            Dispatcher.UIThread.Post(() => PosterImage.IsVisible = false);
        }

        /// <summary>Sets the output canvas size in pixels, with no frame crop.</summary>
        public void SetVideo(Size pixelSize) =>
            SetVideo(pixelSize, new Rect(pixelSize));

        /// <summary>Sets the output canvas size and the frame crop's window into it, both in
        /// canvas pixels.</summary>
        public void SetVideo(Size canvasPixelSize, Rect frameWindowPx)
        {
            if (frameWindowPx.Width <= 0 || frameWindowPx.Height <= 0)
                frameWindowPx = new Rect(canvasPixelSize);
            if (_canvasPixelSize == canvasPixelSize && _frameWindowPx == frameWindowPx)
                return;

            _canvasPixelSize = canvasPixelSize;
            _frameWindowPx = frameWindowPx;
            UpdateShownSize();
            InvalidateArrange();
            RequestRender();
        }

        /// <summary>The window on show: the frame crop's, or the whole canvas while it is being
        /// edited or while a crop is drawn on one item (whose picture may reach past the frame
        /// crop, and must not be cut blind).</summary>
        private Rect ShownWindowPx => _frameCropEditing || _cropDrawItemId != Guid.Empty
            ? new Rect(_canvasPixelSize)
            : _frameWindowPx;

        private void UpdateShownSize() => _videoPixelSize = ShownWindowPx.Size;

        /// <summary>The whole canvas on screen, given the shown window's on-screen rect.</summary>
        private Rect CanvasRectFor(Rect videoRect)
        {
            var window = ShownWindowPx;
            if (window.Width <= 0 || window.Height <= 0 || videoRect.Width <= 0 || videoRect.Height <= 0
                || window == new Rect(_canvasPixelSize))
                return videoRect; // no crop on show: the canvas is the frame, exactly

            double sx = videoRect.Width / window.Width;
            double sy = videoRect.Height / window.Height;
            return new Rect(videoRect.X - window.X * sx, videoRect.Y - window.Y * sy,
                _canvasPixelSize.Width * sx, _canvasPixelSize.Height * sy);
        }

        // ====================================================================
        // Session reactions
        // ====================================================================

        /// <summary>Any change can move the selected item, resize it, mask it or delete it — and an
        /// undo can do all four — so the gizmo is re-resolved from the model on every one, including
        /// mid-gesture previews (that is how a drag's own writes come back to it, and how the
        /// inspector and the gizmo stay in step during either one's drag).</summary>
        private void Session_ProjectChanged(object sender, ProjectChangedEventArgs e)
        {
            Gizmo.RefreshChrome(); // a mask change alone does not move the gizmo
            InvalidateArrange();
        }

        private void Session_SelectionChanged(object sender, EventArgs e) => InvalidateArrange();

        internal void SetSpacePanMode(bool active)
        {
            if (active == (_panCursors != null))
                return;

            if (active)
            {
                // Change the cursor of the existing hit target. A new overlay would only
                // become the active target when Avalonia next processes pointer movement.
                _panCursors = new[]
                {
                    SetValue(CursorProperty, PanCursor, BindingPriority.Animation),
                    Gizmo.SetValue(CursorProperty, PanCursor, BindingPriority.Animation),
                    ZoomFocus.SetValue(CursorProperty, PanCursor, BindingPriority.Animation),
                    ShapeHandles.SetValue(CursorProperty, PanCursor, BindingPriority.Animation),
                    CropDraw.SetValue(CursorProperty, PanCursor, BindingPriority.Animation),
                    FrameCrop.SetValue(CursorProperty, PanCursor, BindingPriority.Animation),
                };
                return;
            }

            EndSpacePan();
            foreach (var cursor in _panCursors)
                cursor.Dispose();
            _panCursors = null;
        }

        private void BeginSpacePan(object sender, PointerPressedEventArgs e)
        {
            if (_panCursors == null || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
                return;

            e.Handled = true;
            if (_panPointer != null || _session?.IsGestureActive == true
                || _videoPixelSize.Width <= 0 || _videoPixelSize.Height <= 0)
                return;

            _panPointer = e.Pointer;
            _panPosition = e.GetPosition(this);
            _panPointer.Capture(this);
        }

        protected override void OnPointerMoved(PointerEventArgs e)
        {
            base.OnPointerMoved(e);
            if (e.Pointer != _panPointer)
                return;

            var position = e.GetPosition(this);
            PanPreview(position - _panPosition, allowLetterbox: true);
            _panPosition = position;
            e.Handled = true;
        }

        protected override void OnPointerReleased(PointerReleasedEventArgs e)
        {
            base.OnPointerReleased(e);
            if (e.Pointer == _panPointer && e.InitialPressMouseButton == MouseButton.Left)
            {
                EndSpacePan();
                e.Handled = true;
            }
        }

        protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
        {
            base.OnPointerCaptureLost(e);
            if (e.Pointer == _panPointer)
                _panPointer = null;
        }

        private void EndSpacePan()
        {
            var pointer = _panPointer;
            _panPointer = null;
            if (pointer?.Captured == this)
                pointer.Capture(null);
        }

        private void OnPreviewWheel(object sender, PointerWheelEventArgs e)
        {
            var zooming = (e.KeyModifiers & KeyModifiers.Control) != 0;
            var horizontal = (e.KeyModifiers & KeyModifiers.Shift) != 0;
            var vertical = (e.KeyModifiers & KeyModifiers.Alt) != 0;
            var delta = !zooming && e.Delta.Y == 0 ? e.Delta.X : e.Delta.Y;
            if ((!zooming && !horizontal && !vertical) || delta == 0 || !double.IsFinite(delta)
                || _videoPixelSize.Width <= 0 || _videoPixelSize.Height <= 0
                || Bounds.Width <= 0 || Bounds.Height <= 0)
                return;

            e.Handled = true;
            if (_session?.IsGestureActive == true || e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
                return;

            if (!zooming)
            {
                var step = delta * 48;
                PanPreview(horizontal ? new Vector(step, 0) : new Vector(0, step), allowLetterbox: false);
                return;
            }

            // Use the pending view, too, when several wheel events arrive before arrange.
            var current = ComputeVideoRect(Bounds.Size, out _);
            var zoom = Math.Clamp(_previewZoom * Math.Pow(1.25, delta), 0.25, 8);
            if (Math.Abs(zoom - 1) < 1e-9)
                zoom = 1;
            if (zoom == _previewZoom)
                return;

            var mouse = e.GetPosition(this);
            var anchorX = Math.Clamp(mouse.X, current.Left, current.Right);
            var anchorY = Math.Clamp(mouse.Y, current.Top, current.Bottom);
            _zoomAnchorInView = new Point(anchorX, anchorY);
            _zoomAnchorInFrame = new Point((anchorX - current.Left) / current.Width,
                (anchorY - current.Top) / current.Height);
            _previewZoom = zoom;
            _previewPan = default;
            InvalidateArrange();
        }

        /// <summary>Click-to-select: a press reaches the panel when the gizmo did not claim it —
        /// either it landed outside the gizmo, or the gizmo declined it because another item is
        /// composed over it there (a full-frame selection must not swallow a click aimed at an
        /// overlay). It then selects the topmost item composed under the pointer at the playhead,
        /// and clears the selection when it lands on bare canvas.</summary>
        private void OnCanvasPressed(object sender, PointerPressedEventArgs e)
        {
            if (_session == null || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
                return;

            var videoRect = VideoRect;
            var canvasRect = CanvasRect;
            if (videoRect.Width <= 0 || videoRect.Height <= 0 || canvasRect.Width <= 0 || canvasRect.Height <= 0)
                return;

            // what the frame crop cuts away is not on screen, so nothing there can be clicked
            var p = e.GetPosition(this);
            var hit = videoRect.Contains(p)
                ? ItemPlacement.HitTest(_session.Project, ComposedTicks(_session.Project),
                    p.X - canvasRect.X, p.Y - canvasRect.Y, canvasRect.Width, canvasRect.Height)
                : null;

            if (hit != null)
                _session.Select(hit.Id);
            else
                _session.ClearSelection();
        }

        /// <summary>The instant the preview is composing: the playhead, held one tick inside the
        /// last item at the very end of the timeline — items are half-open, so composing at the
        /// duration itself would draw nothing (see <see cref="PreviewDrawOperation"/>, which holds
        /// the same frame).</summary>
        private long ComposedTicks(Project project)
        {
            var duration = project?.GetDurationTicks() ?? 0;
            return duration > 0 && _positionTicks >= duration ? duration - 1 : _positionTicks;
        }

        /// <summary>The composed picture, drawn under the poster and the gizmo. It reads the
        /// preview's current player/project/video rect at render time — the draw operation itself
        /// then carries that snapshot to the render thread.</summary>
        private sealed class PreviewSurface : Control
        {
            private readonly VideoPreviewControl _owner;

            public PreviewSurface(VideoPreviewControl owner)
            {
                _owner = owner;
            }

            public override void Render(DrawingContext context)
            {
                base.Render(context);

                var player = _owner._player;
                // drawing a crop composes the isolated copy; an item that has gone (an undo under
                // the mode) falls back to the whole project rather than a blank frame
                var project = _owner._cropDrawProject ?? _owner._project;
                if (player == null || project == null)
                    return;

                var videoRect = _owner.VideoRect;
                var canvasRect = _owner.CanvasRect;
                if (videoRect.Width < 1 || videoRect.Height < 1 || canvasRect.Width < 1 || canvasRect.Height < 1)
                    return;

                context.Custom(new PreviewDrawOperation(
                    new Rect(Bounds.Size), canvasRect, videoRect, _owner._gpu, player, project));
            }
        }

        protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
        {
            base.OnDetachedFromVisualTree(e);

            if (_player != null)
            {
                _player.FrameSource.FrameArrived -= OnFrameArrived;
                _player.StateChanged -= OnPlayerStateChanged;
                _player = null;
            }

            SetSpacePanMode(false);
            Session = null;

            // drops the control's reference; the last draw operation Avalonia disposes releases
            // the textures on its own thread.
            _gpu.Shutdown();
        }

        protected override Size MeasureOverride(Size availableSize)
        {
            foreach (var child in Children)
                child.Measure(availableSize);

            return new Size(
                Double.IsInfinity(availableSize.Width) ? 0 : availableSize.Width,
                Double.IsInfinity(availableSize.Height) ? 0 : availableSize.Height);
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            var full = new Rect(finalSize);
            _surface.Arrange(full);

            var videoRect = ComputeVideoRect(finalSize, out var zoom);
            SetZoomScale(zoom);

            var canvasRect = CanvasRectFor(videoRect);

            // the poster is the recording's own first frame, so it goes exactly where the composed
            // picture will — including the letterbox gap, or it would jump on the first frame —
            // cut to the frame crop's window like the picture is.
            PosterImage.Arrange(canvasRect);
            PosterImage.Clip = canvasRect == videoRect ? null
                : new RectangleGeometry(new Rect(videoRect.X - canvasRect.X, videoRect.Y - canvasRect.Y,
                    videoRect.Width, videoRect.Height));

            if (videoRect != VideoRect || canvasRect != CanvasRect)
            {
                // the surface's own bounds do not change when only the letterbox does (a Fit
                // toggle), so nothing else would repaint the picture into its new rectangle.
                VideoRect = videoRect;
                CanvasRect = canvasRect;
                RequestRender();
            }

            // the overlays place items against the whole canvas (item geometry is canvas-relative);
            // while the frame crop is edited they all stand down
            var overlayRect = _frameCropEditing ? default : canvasRect;

            Gizmo.CanvasRect = canvasRect;
            // the selection is drawn and hit only over the part of the canvas on show
            Gizmo.VisibleRect = canvasRect == videoRect ? null : videoRect;
            Gizmo.Arrange(ResolveGizmoRect(overlayRect));

            ZoomFocus.CanvasRect = canvasRect;
            ZoomFocus.Arrange(ResolveZoomFocusRect(overlayRect));

            ShapeHandles.CanvasRect = canvasRect;
            ShapeHandles.Arrange(ResolveShapeHandlesRect(finalSize, overlayRect));

            CropDraw.CanvasRect = canvasRect;
            ResolveCropDrawTarget(canvasRect);
            CropDraw.Arrange(_cropDrawItemId != Guid.Empty ? full : new Rect(0, 0, 0, 0));

            FrameCrop.CanvasRect = canvasRect;
            FrameCrop.CanvasPixelSize = _canvasPixelSize;
            FrameCrop.SetCrop(_session?.Project?.Output?.Crop);
            FrameCrop.Arrange(_frameCropEditing ? full : new Rect(0, 0, 0, 0));
            FrameCrop.InvalidateVisual();

            return finalSize;
        }

        /// <summary>Gap left between the picture and every edge of the preview area, so the checker
        /// behind it always shows on all four sides — that band is what tells the user the whole
        /// frame is on screen rather than cropped by the window.</summary>
        private const double LetterboxPadding = 12;

        /// <summary>Stretch.Uniform of the video frame into the control bounds, centered — capped at
        /// 100% by default when <see cref="FitToWindow"/> is off. It returns the scale in device pixels: the
        /// cap is expressed in device pixels, so 100% means one video pixel per device pixel on a
        /// scaled display too, not one per DIP.</summary>
        private Rect ComputeVideoRect(Size finalSize, out double zoom)
        {
            if (_videoPixelSize.Width <= 0 || _videoPixelSize.Height <= 0 ||
                finalSize.Width <= 0 || finalSize.Height <= 0)
            {
                zoom = 0;
                return new Rect(finalSize);
            }

            var renderScaling = RenderScalingOrOne();
            var scale = BaselineScale(finalSize, renderScaling) * _previewZoom;
            zoom = scale * renderScaling;

            var w = _videoPixelSize.Width * scale;
            var h = _videoPixelSize.Height * scale;

            // Snapped to whole device pixels: the picture is sampled bilinearly, so an origin at a
            // half pixel (any odd panel-minus-video gap) averages every neighbouring pixel pair
            // and blurs the whole frame — at 100% too. Rounding in device pixels rather than DIPs
            // keeps the snap exact on a scaled display; the size is snapped the same way so the
            // draw operation's compose size and scale factor stay integral.
            var x = PlacePreviewAxis(finalSize.Width, w, _zoomAnchorInView.X, _zoomAnchorInFrame.X, _previewPan.X);
            var y = PlacePreviewAxis(finalSize.Height, h, _zoomAnchorInView.Y, _zoomAnchorInFrame.Y, _previewPan.Y);
            w = Math.Max(1.0 / renderScaling, SnapToDevicePixels(w, renderScaling));
            h = Math.Max(1.0 / renderScaling, SnapToDevicePixels(h, renderScaling));

            return new Rect(SnapToDevicePixels(x, renderScaling), SnapToDevicePixels(y, renderScaling), w, h);
        }

        private double RenderScalingOrOne()
        {
            var renderScaling = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0;
            return renderScaling > 0 ? renderScaling : 1.0;
        }

        /// <summary>DIPs per video pixel before the user's own zoom: the frame fitted into the
        /// padded box, capped at 100% unless <see cref="FitToWindow"/> is on.</summary>
        private double BaselineScale(Size finalSize, double renderScaling)
        {
            // the fit is computed against the padded box, but the result is still centered in the
            // full bounds — a preview area too small to hold the gap keeps the picture rather than
            // collapsing it to nothing.
            var fitWidth = Math.Max(1, finalSize.Width - (LetterboxPadding * 2));
            var fitHeight = Math.Max(1, finalSize.Height - (LetterboxPadding * 2));

            var scale = Math.Min(
                fitWidth / _videoPixelSize.Width,
                fitHeight / _videoPixelSize.Height);

            if (!FitToWindow)
                scale = Math.Min(scale, 1.0 / renderScaling);
            return scale;
        }

        /// <summary>Shows the frame at exactly 100% — one video pixel per device pixel, the only
        /// zoom at which the preview resamples nothing — centered; a frame larger than the preview
        /// overflows it and pans as at any other zoom. A no-op until the frame size is known.</summary>
        public void ShowActualSize()
        {
            if (_videoPixelSize.Width <= 0 || _videoPixelSize.Height <= 0
                || Bounds.Width <= 0 || Bounds.Height <= 0)
                return;

            var renderScaling = RenderScalingOrOne();
            var zoom = 1.0 / renderScaling / BaselineScale(Bounds.Size, renderScaling);
            if (!double.IsFinite(zoom) || zoom <= 0)
                return;
            if (Math.Abs(zoom - 1) < 1e-9)
                zoom = 1;

            _zoomAnchorInView = new Point(Bounds.Width / 2, Bounds.Height / 2);
            _zoomAnchorInFrame = new Point(0.5, 0.5);
            _previewZoom = zoom;
            _previewPan = default;
            InvalidateArrange();
        }

        private double PlacePreviewAxis(double viewportSize, double frameSize, double anchor, double frameFraction, double pan)
        {
            var freeSpace = viewportSize - frameSize;
            var origin = _previewZoom == 1
                ? freeSpace / 2
                : ClampPreviewOrigin(anchor - frameFraction * frameSize, freeSpace);
            return ClampHandPan(origin + pan, viewportSize, frameSize);
        }

        private void PanPreview(Vector delta, bool allowLetterbox)
        {
            var current = ComputeVideoRect(Bounds.Size, out _);
            var x = delta.X == 0 ? current.X : PlacePannedAxis(current.X, delta.X, Bounds.Width, current.Width, allowLetterbox);
            var y = delta.Y == 0 ? current.Y : PlacePannedAxis(current.Y, delta.Y, Bounds.Height, current.Height, allowLetterbox);
            _previewPan += new Point(x, y) - current.Position;
            InvalidateArrange();
        }

        private static double PlacePannedAxis(double origin, double delta, double viewport, double frame, bool allowLetterbox)
        {
            if (allowLetterbox)
                return ClampHandPan(origin + delta, viewport, frame);

            // Once hand-panned into the letterbox, wheel scroll can return toward the usual
            // edges without snapping the frame back on the first notch.
            var freeSpace = viewport - frame;
            return Math.Clamp(origin + delta, Math.Min(origin, Math.Min(0, freeSpace)),
                Math.Max(origin, Math.Max(0, freeSpace)));
        }

        private static double ClampHandPan(double origin, double viewport, double frame)
        {
            var visible = Math.Min(24, Math.Min(viewport, frame));
            return Math.Clamp(origin, visible - frame, viewport - visible);
        }

        private static double ClampPreviewOrigin(double origin, double freeSpace) =>
            Math.Clamp(origin, Math.Min(0, freeSpace), Math.Max(0, freeSpace));

        /// <summary>Rounds a DIP length to the nearest whole device pixel at
        /// <paramref name="renderScaling"/> device pixels per DIP.</summary>
        private static double SnapToDevicePixels(double dips, double renderScaling) =>
            Math.Round(dips * renderScaling) / renderScaling;

        /// <summary>The change is announced off the layout pass: the readout that listens lives in
        /// the window's top bar, and touching it from inside arrange would invalidate layout while
        /// it runs.</summary>
        private void SetZoomScale(double value)
        {
            if (ZoomScale == value)
                return;

            ZoomScale = value;
            Dispatcher.UIThread.Post(() => ZoomChanged?.Invoke(this, EventArgs.Empty),
                DispatcherPriority.Render);
        }

        /// <summary>
        /// The clip the preview's overlays may act on this pass, or null: the one selected clip
        /// (never a member of a multi-selection), on a live row of this kind, with the playhead inside
        /// its span, since dragging a picture that is not on screen would move something the user
        /// cannot see. Null too while the video has no size or a crop is being drawn.
        /// <paramref name="readOnly"/> says the row is placement-locked, so the overlay shows the
        /// clip without offering to move it.
        /// </summary>
        private Item OverlayTarget(Rect videoRect, TrackKind rowKind, out long ticks, out bool readOnly)
        {
            ticks = 0;
            readOnly = false;
            var session = _session;
            if (session == null || videoRect.Width <= 0 || videoRect.Height <= 0 || _cropDrawItemId != Guid.Empty)
                return null;

            var project = session.Project;
            ticks = ComposedTicks(project);
            var item = session.SoleSelectedItem;
            if (project.TrackOf(item) is not { Hidden: false } track || track.Kind != rowKind || !item.Covers(ticks))
                return null;

            readOnly = track.PlacementLocked;
            return item;
        }

        /// <summary>
        /// Where the gizmo belongs this pass, in local coordinates — exactly where the composer
        /// draws the selected clip (<see cref="ItemPlacement.TryResolve"/> reads the very
        /// <c>Transform</c> the picture is drawn with, so no placement math is duplicated here and
        /// the two cannot drift). An empty rect is how "no gizmo" is expressed: a zero-sized panel
        /// draws nothing and cannot be hit.
        ///
        /// Deliberately unclamped: <c>FrameComposer</c> bounds a picture to nothing (its height
        /// follows the content's aspect from a canvas-width fraction), so an item taller than the
        /// frame — a 4:3 camera at width &gt; 0.75 of a 16:9 recording — really does bleed past the
        /// edges and is merely clipped. Clamping the gizmo (as v1 did) put the outline, the mask
        /// preview and the corner handles on a rectangle shorter than the composed picture.
        /// </summary>
        private Rect ResolveGizmoRect(Rect videoRect)
        {
            var empty = new Rect(0, 0, 0, 0);
            var item = OverlayTarget(videoRect, TrackKind.Video, out var ticks, out var readOnly);
            if (item == null)
            {
                Gizmo.SetTarget(Guid.Empty, default);
                return empty;
            }

            Gizmo.ComposedTicks = ticks;

            // a line kind is the shape handles' (ResolveShapeHandlesRect), so exactly one overlay
            // owns the item: a box gizmo over an arrow would resize the padding, not the arrow
            if (item.Content is ShapeContent { IsLine: true } ||
                !ItemPlacement.TryResolve(_session.Project, item, videoRect.Width, videoRect.Height, out var placed, ticks))
            {
                Gizmo.SetTarget(Guid.Empty, default);
                return empty;
            }

            Gizmo.SetTarget(item.Id, placed, readOnly);

            // inflated by the gizmo's handle pad: a control only receives presses inside its own
            // bounds, and the corner handles straddle the item's corners — plus extra room on the
            // right for the floating rotate handle (the gizmo deflates all of this again for
            // everything it draws and hit-tests).
            var inflated = new Rect(videoRect.X + placed.X, videoRect.Y + placed.Y, placed.W, placed.H)
                .Inflate(TransformGizmoControl.HandlePad);
            return inflated.WithWidth(inflated.Width + TransformGizmoControl.RotatePad);
        }

        /// <summary>
        /// Where the zoom focal-point reticle belongs this pass: the whole video rectangle while
        /// the sole selection is a zoom item on a live (non-hidden) effect row with
        /// the playhead inside its span — the gizmo's own gate, minus the placement resolve a zoom
        /// item does not have (its "picture" is the frame itself). Everything else — a speed item,
        /// no selection, playhead outside — is the empty "no reticle" arrange. The gizmo shows for
        /// none of these (<see cref="ResolveGizmoRect"/> requires a video track), so the two
        /// overlays are never up at once.
        /// </summary>
        private Rect ResolveZoomFocusRect(Rect videoRect)
        {
            var item = OverlayTarget(videoRect, TrackKind.Effect, out _, out _);
            if (item?.Content is not ZoomContent)
            {
                ZoomFocus.SetTarget(Guid.Empty);
                return new Rect(0, 0, 0, 0);
            }

            ZoomFocus.SetTarget(item.Id);
            return videoRect;
        }

        /// <summary>
        /// Where the line handles belong this pass: the <b>whole preview control</b> while the
        /// sole selection is a line, arrow or double arrow on a live (non-hidden)
        /// video row with the playhead inside its span (the gizmo's own gate), and the empty "no
        /// handles" arrange otherwise. The whole control rather than the video rect because a
        /// control only receives presses inside its own bounds, and a line's handles can sit on or
        /// past the frame's edge; the control offsets everything by the video rect itself, and is
        /// see-through everywhere but its handles and ink. <see cref="ResolveGizmoRect"/> turns the
        /// gizmo away from exactly these items, so the two never share one.
        /// </summary>
        private Rect ResolveShapeHandlesRect(Size finalSize, Rect videoRect)
        {
            var item = OverlayTarget(videoRect, TrackKind.Video, out var ticks, out var readOnly);
            if (item?.Content is not ShapeContent { IsLine: true })
            {
                ShapeHandles.SetTarget(Guid.Empty);
                return new Rect(0, 0, 0, 0);
            }

            ShapeHandles.ComposedTicks = ticks;
            ShapeHandles.SetTarget(item.Id, readOnly);
            return new Rect(finalSize);
        }

        /// <summary>
        /// Hands the crop surface the rectangle the drag is drawn against this pass: where the
        /// isolated project composes the item (its whole picture, upright and unzoomed — the very
        /// copy the picture is drawn from, so the outline lands on the pixels), or nothing while the
        /// playhead is outside the item. The ratio a drag is held to comes from the LIVE item: the
        /// isolated copy has its preset stripped so the whole source shows.
        /// </summary>
        private void ResolveCropDrawTarget(Rect videoRect)
        {
            var project = _cropDrawProject;
            var item = project?.Items.Find(i => i.Id == _cropDrawItemId);
            var ticks = ComposedTicks(project);
            if (item == null || videoRect.Width <= 0 || videoRect.Height <= 0 ||
                !item.Covers(ticks) ||
                !ItemPlacement.TryResolve(project, item, videoRect.Width, videoRect.Height, out var placed, ticks))
            {
                CropDraw.SetTarget(default, null);
                return;
            }

            double? aspect = null;
            var live = _session?.Project?.Items.Find(i => i.Id == _cropDrawItemId);
            if (live?.Transform?.Aspect is > 0 and var ratio)
                aspect = ratio;

            CropDraw.SetTarget(new Rect(videoRect.X + placed.X, videoRect.Y + placed.Y, placed.W, placed.H), aspect);
        }
    }
}
