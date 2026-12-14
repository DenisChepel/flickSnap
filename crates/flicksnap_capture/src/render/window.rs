use std::cell::Cell;
use std::collections::HashMap;
use std::sync::{mpsc, Arc};
use std::thread::JoinHandle;

use anyhow::Result;
use winit::window::{CursorIcon, Window, WindowId};

use crate::capture_output::{save_to_file, ActionResult, Screenshot};
use crate::gxi;
use crate::render::protocol::{RenderMsg, WindowHandoff, WorkerInput};
use crate::render::worker::WorkerSetup;
use crate::settings::CapturerSettings;
use crate::system::CapturedDesktop;
use crate::telemetry::perf::{PerfSlot, PerfSnapshot};
use crate::ui::shared::UiSharedState;
use flicksnap_shared::geometry::{ScreenPoint, ScreenRect};

// ── WindowHandle ───────────────────────────────────────────────────

pub struct WindowHandle {
    window: Arc<Window>,
    /// The monitor's rectangle when the screen was frozen: the space of the snapshot, the
    /// swapchain and every coordinate the overlay works in.
    monitor_bounds: ScreenRect,
    /// Where the window is on screen now; see [`Self::display_rect`].
    display_rect: Cell<ScreenRect>,
    tx: mpsc::Sender<RenderMsg>,
    /// Retained so `drop` can wake a worker still blocked on
    /// `input_rx.recv()` awaiting `BeginCycle`, where `RenderMsg::Shutdown`
    /// is never seen and channel disconnection can be held off indefinitely
    /// by a screenshot/blur job's sender clones.
    input_tx: mpsc::Sender<WorkerInput>,
    thread: Option<JoinHandle<()>>,
    /// The worker's published frame-timing snapshots, polled by the app
    /// thread's debug panel at ~10 Hz while `D` is on.
    perf_slot: PerfSlot,
    shown: Cell<bool>,
    #[cfg(target_os = "macos")]
    render_subview: Option<objc2::rc::Retained<objc2_app_kit::NSView>>,
    /// The frozen-desktop layer's host view, stacked *below*
    /// `render_subview`. Created unconditionally (even when the screenshot
    /// has not landed yet) so a deferred [`Self::install_backdrop`] is just
    /// a `setContents` on an existing layer — re-inserting a view under the
    /// render subview after the fact would need positioned-subview
    /// bookkeeping for no benefit.
    #[cfg(target_os = "macos")]
    backdrop_view: Option<objc2::rc::Retained<objc2_app_kit::NSView>>,
}

impl WindowHandle {
    pub fn new(
        window: Arc<Window>,
        setup: WorkerSetup,
        instance: &gxi::Instance,
        #[cfg(target_os = "macos")] screenshot: Option<&CapturedDesktop>,
        #[cfg(not(target_os = "macos"))] _screenshot: Option<&CapturedDesktop>,
    ) -> Result<Self> {
        apply_capture_window_tweaks(&window);

        // `None` when the desktop capture is still in flight: the backdrop
        // layer is created empty and `install_backdrop` fills it once the
        // screenshot lands (app.rs::try_pick_up_screenshot). The window must
        // not be ordered front until then.
        #[cfg(target_os = "macos")]
        let screenshot_image = screenshot.and_then(|s| crop_screenshot_to_cgimage(s, setup.monitor_bounds));
        #[cfg(not(target_os = "macos"))]
        let screenshot_image: Option<gxi::BackdropImage> = None;

        // The backend builds the surface (macOS: including the backdrop +
        // render subviews the fields below keep driving) on this, the main
        // thread.
        let (surface, views): (gxi::Surface, gxi::SurfaceViews) = gxi::Surface::create(instance, window.clone(), screenshot_image)?;
        #[cfg(not(target_os = "macos"))]
        let _ = views;

        let _ = setup
            .input_tx
            .send(WorkerInput::Handoff(Box::new(WindowHandoff {
                window: window.clone(),
                surface,
            })));

        Ok(Self {
            window,
            monitor_bounds: setup.monitor_bounds,
            display_rect: Cell::new(setup.monitor_bounds),
            tx: setup.render_msg_tx,
            input_tx: setup.input_tx,
            thread: Some(setup.thread),
            perf_slot: setup.perf_slot,
            shown: Cell::new(false),
            #[cfg(target_os = "macos")]
            render_subview: views.render_view,
            #[cfg(target_os = "macos")]
            backdrop_view: views.backdrop_view,
        })
    }

    pub fn window_id(&self) -> WindowId {
        self.window.id()
    }

    /// The underlying winit window, for the macOS early order-front — which
    /// lives in app.rs (`order_window_front_early`) beside the show-gate
    /// logic whose correctness it is entangled with.
    #[cfg(target_os = "macos")]
    pub fn winit_window(&self) -> &Window {
        &self.window
    }

    /// Deferred half of the frozen-desktop backdrop: fill the (empty) layer
    /// created by `gxi::Surface::create` with the cropped screenshot. Used when
    /// `WindowHandle::new` ran before the desktop capture finished; the
    /// caller orders the window front immediately afterwards — never
    /// before, or the user sees an opaque black fullscreen window for the
    /// remainder of the capture.
    #[cfg(target_os = "macos")]
    pub fn install_backdrop(&self, screenshot: &CapturedDesktop) {
        let Some(ref bg_view) = self.backdrop_view else { return };
        let Some(image) = crop_screenshot_to_cgimage(screenshot, self.monitor_bounds) else {
            return;
        };
        if let Some(layer) = bg_view.layer() {
            unsafe {
                let cg_ptr = objc2_core_foundation::CFRetained::as_ptr(&image).as_ptr();
                layer.setContents(Some(&*(cg_ptr as *const objc2::runtime::AnyObject)));
                layer.setContentsGravity(objc2_quartz_core::kCAGravityResize);
            }
        }
    }

    pub fn monitor_bounds(&self) -> ScreenRect {
        self.monitor_bounds
    }

    /// Where the window is on screen now: [`Self::monitor_bounds`], unless the display mode
    /// changed during the cycle. A fullscreen game at a resolution of its own gives the desktop
    /// its resolution back when the overlay takes the keyboard; the window then covers the
    /// monitor's new rectangle, with the frozen frame stretched over it.
    pub fn display_rect(&self) -> ScreenRect {
        self.display_rect.get()
    }

    /// Keep the window out of sight while it stays shown and may hold the keyboard
    /// (`DWMWA_CLOAK`): the overlay takes the keyboard from a fullscreen game that will change the
    /// display mode in response, and is revealed once it covers the screen the game leaves behind.
    #[cfg(windows)]
    pub fn set_cloaked(&self, cloaked: bool) {
        use windows::Win32::Graphics::Dwm::{DwmSetWindowAttribute, DWMWA_CLOAK};

        let Some(hwnd) = win32_hwnd(&self.window) else {
            return;
        };
        let value = windows::core::BOOL::from(cloaked);
        // SAFETY: a window of this process and a BOOL that outlives the call.
        if let Err(e) = unsafe {
            DwmSetWindowAttribute(
                hwnd,
                DWMWA_CLOAK,
                (&value as *const windows::core::BOOL).cast(),
                size_of::<windows::core::BOOL>() as u32,
            )
        } {
            warn!("could not {} the overlay window: {e}", if cloaked { "cloak" } else { "uncloak" });
        }
    }

    /// Stretch the window over `rect`, the monitor's rectangle after a display mode change. The
    /// swapchain keeps the frozen monitor's size and DXGI stretches it over the window
    /// (`DXGI_SCALING_STRETCH`), so nothing is re-rendered or rebuilt.
    #[cfg(windows)]
    pub fn set_display_rect(&self, rect: ScreenRect) {
        use windows::Win32::UI::WindowsAndMessaging::{SetWindowPos, HWND_TOP, SWP_NOACTIVATE, SWP_NOOWNERZORDER};

        self.display_rect.set(rect);
        let Some(hwnd) = win32_hwnd(&self.window) else {
            return;
        };
        // Raised as it moves (the top of the topmost band): the taskbar, which the shell lifts
        // while the screen it sits on changes size, must not stay over it.
        // SAFETY: a window of this thread; SetWindowPos fails on a destroyed one.
        if let Err(e) = unsafe {
            SetWindowPos(
                hwnd,
                Some(HWND_TOP),
                rect.min_x(),
                rect.min_y(),
                rect.width(),
                rect.height(),
                SWP_NOOWNERZORDER | SWP_NOACTIVATE,
            )
        } {
            warn!("could not move the overlay window over {rect:?}: {e}");
        }
    }

    /// The worker's latest frame-timing snapshot, or `None` before it has
    /// published one. Only the `Arc` is cloned under the lock: the debug
    /// panel's formatting runs well after it is released.
    pub fn perf_snapshot(&self) -> Option<Arc<PerfSnapshot>> {
        self.perf_slot.lock().unwrap().clone()
    }

    pub fn show(&self) {
        if !self.shown.get() {
            // Windows are created hidden and `show_all` only runs once
            // every worker has presented frame 0, so the overlay is never
            // raised over an unpainted surface.
            #[cfg(target_os = "macos")]
            show_window_without_focus(&self.window);
            #[cfg(target_os = "macos")]
            if let Some(subview) = self.render_subview.as_ref() {
                if let Some(layer) = subview.layer() {
                    use objc2_foundation::{NSNumber, NSString};
                    use objc2_quartz_core::{kCAMediaTimingFunctionEaseOut, CABasicAnimation, CAMediaTiming, CAMediaTimingFunction};

                    let key_path = NSString::from_str("opacity");
                    let anim = CABasicAnimation::animationWithKeyPath(Some(&key_path));

                    let from_val = NSNumber::new_f32(0.0);
                    let to_val = NSNumber::new_f32(1.0);
                    unsafe {
                        anim.setFromValue(Some(&from_val));
                        anim.setToValue(Some(&to_val));
                    }
                    anim.setDuration(0.3);

                    let timing_fn = unsafe { CAMediaTimingFunction::functionWithName(kCAMediaTimingFunctionEaseOut) };
                    anim.setTimingFunction(Some(&timing_fn));

                    layer.setOpacity(1.0);
                    let anim_key = NSString::from_str("fadeIn");
                    layer.addAnimation_forKey(&anim, Some(&anim_key));
                }
            }
            #[cfg(not(target_os = "macos"))]
            self.window.set_visible(true);
            #[cfg(windows)]
            raise_window_to_top(&self.window);

            self.shown.set(true);
        } else {
            self.window.set_visible(true);
        }
    }

    pub fn hide(&self) {
        // macOS: winit's set_visible(false) orders the window out.
        self.window.set_visible(false);
    }

    pub fn show_cursor(&self) {
        #[cfg(not(windows))]
        self.window.set_cursor_visible(true);
        set_hardware_cursor_visible(true);
    }

    pub fn hide_cursor(&self) {
        #[cfg(not(windows))]
        self.window.set_cursor_visible(false);
        set_hardware_cursor_visible(false);
    }

    pub fn set_cursor(&self, cursor: CursorIcon) {
        self.window.set_cursor(cursor);
    }

    /// Takes the keyboard. False when Windows refused the foreground (always true elsewhere).
    pub fn focus(&self) -> bool {
        #[cfg(not(windows))]
        {
            self.window.focus_window();
            true
        }
        // Windows: not winit's focus_window, whose foreground-lock hack taps a bare Alt into the
        // app that is still in front, leaving it in menu mode (its next key is eaten, and a
        // scrolling capture's wheel bursts with it). flicksnap_hotkeys' raise masks that Alt.
        #[cfg(windows)]
        {
            let focused = win32_hwnd(&self.window).is_some_and(flicksnap_hotkeys::take_foreground);
            if focused {
                info!("overlay window took foreground focus");
            } else {
                warn!("overlay window was denied foreground focus; keyboard input may go to the previous app until the overlay is clicked");
            }
            focused
        }
    }

    #[allow(clippy::too_many_arguments)]
    pub fn save_to_file(&self, screenshot: Screenshot<'_>, settings: &CapturerSettings) -> ActionResult {
        save_to_file(screenshot, settings, &self.window)
    }

    pub fn update_mouse_state(&self, selection: Option<ScreenRect>, selection_radius: f32, selection_dragging: bool, captured: bool) {
        let _ = self.tx.send(RenderMsg::MouseState {
            selection,
            selection_radius,
            selection_dragging,
            captured,
        });
    }

    pub fn update_ui_state(&self, state: Arc<UiSharedState>) {
        let _ = self.tx.send(RenderMsg::UiState(state));
    }
}

impl Drop for WindowHandle {
    fn drop(&mut self) {
        // Two wakeups, one per channel the worker may be blocked on:
        // RenderMsg::Shutdown reaches a worker inside the render loop;
        // WorkerInput::Shutdown reaches one still waiting on the handoff's
        // `BeginCycle` (the screenshot job sets the latch before it
        // broadcasts, so the window can be built first). Without the second,
        // a screenshot job that dies in that window would wedge the join.
        let _ = self.tx.send(RenderMsg::Shutdown);
        let _ = self.input_tx.send(WorkerInput::Shutdown);
        if let Some(t) = self.thread.take() {
            let _ = t.join();
        }
    }
}

// ── WindowSet ──────────────────────────────────────────────────────

pub struct WindowSet {
    map: HashMap<WindowId, WindowHandle>,
    order: Vec<WindowId>,
}

impl WindowSet {
    pub fn new() -> Self {
        Self {
            map: HashMap::new(),
            order: Vec::new(),
        }
    }

    pub fn insert(&mut self, handle: WindowHandle) {
        let id = handle.window_id();
        self.order.push(id);
        self.map.insert(id, handle);
    }

    pub fn get(&self, id: &WindowId) -> Option<&WindowHandle> {
        self.map.get(id)
    }

    pub fn is_empty(&self) -> bool {
        self.map.is_empty()
    }

    pub fn values(&self) -> impl Iterator<Item = &WindowHandle> {
        self.map.values()
    }

    pub fn first(&self) -> Option<&WindowHandle> {
        self.order
            .first()
            .and_then(|id| self.map.get(id))
    }

    pub fn show_all(&self) {
        for h in self.map.values() {
            h.show();
        }
    }

    pub fn hide_all(&self) {
        for h in self.map.values() {
            h.hide();
        }
    }

    /// See [`WindowHandle::set_cloaked`].
    #[cfg(windows)]
    pub fn set_cloaked(&self, cloaked: bool) {
        for h in self.map.values() {
            h.set_cloaked(cloaked);
        }
    }

    /// Tell the shell each window is a fullscreen one (`ITaskbarList2::MarkFullscreenWindow`), so
    /// the taskbar goes below it while it is active. The shell decides that by itself when a
    /// window is activated, from the window's size and visibility then; a window that took the
    /// keyboard cloaked, or at a fullscreen game's resolution and was stretched only afterwards,
    /// would otherwise leave the taskbar over the overlay. Best-effort.
    #[cfg(windows)]
    pub fn mark_fullscreen(&self) {
        use windows::Win32::System::Com::{CoCreateInstance, CLSCTX_INPROC_SERVER};
        use windows::Win32::UI::Shell::{ITaskbarList2, TaskbarList};

        // SAFETY: COM is initialized on this thread (`SystemInterop::init`); the windows are ours.
        let result = unsafe {
            CoCreateInstance::<_, ITaskbarList2>(&TaskbarList, None, CLSCTX_INPROC_SERVER).and_then(|taskbar| {
                taskbar.HrInit()?;
                for h in self.map.values() {
                    if let Some(hwnd) = win32_hwnd(&h.window) {
                        taskbar.MarkFullscreenWindow(hwnd, true)?;
                    }
                }
                Ok(())
            })
        };
        if let Err(e) = result {
            warn!("could not mark the overlay as fullscreen for the taskbar: {e}");
        }
    }

    pub fn show_cursors(&self) {
        for h in self.map.values() {
            h.show_cursor();
        }
    }

    pub fn hide_cursors(&self) {
        for h in self.map.values() {
            h.hide_cursor();
        }
    }
}

/// The frozen desktop's point under the client position `(x, y)` (physical pixels) of a window
/// that froze `frozen` and now covers `display`. 1:1 unless the display mode changed under the
/// overlay (see [`WindowHandle::display_rect`]).
pub(crate) fn window_to_screen(frozen: ScreenRect, display: ScreenRect, x: f64, y: f64) -> ScreenPoint {
    let sx = f64::from(frozen.width()) / f64::from(display.width().max(1));
    let sy = f64::from(frozen.height()) / f64::from(display.height().max(1));
    ScreenPoint::new(frozen.min_x() + (x * sx).round() as i32, frozen.min_y() + (y * sy).round() as i32)
}

// ── Platform: display mode changes ─────────────────────────────────

/// Set by an overlay window's `WM_DISPLAYCHANGE`, taken by the app's event loop.
#[cfg(windows)]
static DISPLAY_CHANGED: std::sync::atomic::AtomicBool = std::sync::atomic::AtomicBool::new(false);

/// Whether the display mode changed since the last call. The message is sent to every top-level
/// window; one of the overlay's own records it, and the sent message also wakes the event loop,
/// whose next `about_to_wait` takes it.
#[cfg(windows)]
pub(crate) fn take_display_change() -> bool {
    DISPLAY_CHANGED.swap(false, std::sync::atomic::Ordering::AcqRel)
}

#[cfg(windows)]
const DISPLAY_CHANGE_SUBCLASS_ID: usize = 1;

/// Notes `WM_DISPLAYCHANGE` (winit reports no such event) and passes every message on.
#[cfg(windows)]
unsafe extern "system" fn display_change_proc(
    hwnd: windows::Win32::Foundation::HWND,
    msg: u32,
    wparam: windows::Win32::Foundation::WPARAM,
    lparam: windows::Win32::Foundation::LPARAM,
    id: usize,
    _data: usize,
) -> windows::Win32::Foundation::LRESULT {
    use windows::Win32::UI::Shell::{DefSubclassProc, RemoveWindowSubclass};
    use windows::Win32::UI::WindowsAndMessaging::{WM_DISPLAYCHANGE, WM_NCDESTROY};

    if msg == WM_DISPLAYCHANGE {
        DISPLAY_CHANGED.store(true, std::sync::atomic::Ordering::Release);
    } else if msg == WM_NCDESTROY {
        // SAFETY: removing this very subclass from the window being destroyed, as required.
        let _ = unsafe { RemoveWindowSubclass(hwnd, Some(display_change_proc), id) };
    }
    // SAFETY: the arguments this subclass procedure was called with.
    unsafe { DefSubclassProc(hwnd, msg, wparam, lparam) }
}

// ── Platform: window tweaks (private) ──────────────────────────────

#[cfg(windows)]
fn win32_hwnd(window: &Window) -> Option<windows::Win32::Foundation::HWND> {
    use winit::raw_window_handle::{HasWindowHandle, RawWindowHandle};

    let Ok(handle) = window.window_handle() else {
        return None;
    };
    let RawWindowHandle::Win32(h) = handle.as_raw() else {
        return None;
    };
    Some(windows::Win32::Foundation::HWND(isize::from(h.hwnd) as *mut _))
}

/// Raise the window to the top of its z-band without activating it.
/// SW_SHOWNOACTIVATE never raises, so on secondary monitors the overlay could
/// otherwise stay below the current foreground window (e.g. a fullscreen app).
/// Z-order raises are not subject to the foreground lock — only activation is.
/// The overlay is also topmost unless a debugger is attached to a debug build.
#[cfg(windows)]
fn raise_window_to_top(window: &Window) {
    use windows::Win32::UI::WindowsAndMessaging::{SetWindowPos, HWND_TOP, SWP_NOACTIVATE, SWP_NOMOVE, SWP_NOSIZE};

    let Some(hwnd) = win32_hwnd(window) else {
        return;
    };
    unsafe {
        let _ = SetWindowPos(hwnd, Some(HWND_TOP), 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
    }
}

#[cfg(windows)]
fn apply_capture_window_tweaks(window: &Window) {
    use windows::Win32::Graphics::Dwm::{DwmSetWindowAttribute, DWMWA_EXCLUDED_FROM_PEEK, DWMWA_TRANSITIONS_FORCEDISABLED};

    let Some(hwnd) = win32_hwnd(window) else {
        return;
    };
    let enable: i32 = 1;
    let ptr = &enable as *const i32 as *const core::ffi::c_void;
    unsafe {
        let _ = DwmSetWindowAttribute(hwnd, DWMWA_TRANSITIONS_FORCEDISABLED, ptr, 4);
        let _ = DwmSetWindowAttribute(hwnd, DWMWA_EXCLUDED_FROM_PEEK, ptr, 4);
        if !windows::Win32::UI::Shell::SetWindowSubclass(hwnd, Some(display_change_proc), DISPLAY_CHANGE_SUBCLASS_ID, 0).as_bool() {
            warn!("could not watch the overlay window for display mode changes");
        }
    }
}

#[cfg(target_os = "macos")]
fn apply_capture_window_tweaks(window: &Window) {
    use winit::raw_window_handle::{HasWindowHandle, RawWindowHandle};

    let Ok(handle) = window.window_handle() else {
        return;
    };
    let RawWindowHandle::AppKit(h) = handle.as_raw() else {
        return;
    };

    unsafe {
        use flicksnap_desktop::overlay::{self, OverlayFlags};
        use objc2_app_kit::{NSColor, NSView, NSWindowAnimationBehavior};

        let ns_view: &NSView = &*(h.ns_view.as_ptr() as *const NSView);
        let Some(ns_window) = ns_view.window() else {
            return;
        };

        // the overlay level and collection behaviour every FlickSnap overlay window shares
        overlay::apply(&ns_window, OverlayFlags::OVERLAY);
        ns_window.setAnimationBehavior(NSWindowAnimationBehavior::None);

        ns_window.setBackgroundColor(Some(&NSColor::blackColor()));
        ns_window.setOpaque(true);
    }
}

/// Show a window without activating the app or making it key.
/// The window appears at its configured level (above all other windows)
/// but the previously-focused app retains focus until we explicitly take it.
#[cfg(target_os = "macos")]
fn show_window_without_focus(window: &Window) {
    use objc2_app_kit::NSView;
    use winit::raw_window_handle::{HasWindowHandle, RawWindowHandle};

    let Ok(handle) = window.window_handle() else { return };
    let RawWindowHandle::AppKit(h) = handle.as_raw() else { return };

    unsafe {
        let ns_view: &NSView = &*(h.ns_view.as_ptr() as *const NSView);
        if let Some(ns_window) = ns_view.window() {
            ns_window.orderFrontRegardless();
        }
    }
}

// ── Platform: hardware cursor (private) ────────────────────────────

/// Show/hide the OS hardware cursor. Guarded by a static so repeated calls
/// are idempotent — hidden in `App::new`, restored in `App::finish_cycle`
/// and around dialogs.
#[cfg(windows)]
pub(crate) fn set_hardware_cursor_visible(visible: bool) {
    use std::sync::atomic::{AtomicBool, Ordering};
    use windows::Win32::UI::WindowsAndMessaging::ShowCursor;

    static HIDDEN: AtomicBool = AtomicBool::new(false);

    let currently_hidden = HIDDEN.load(Ordering::Relaxed);
    if visible && currently_hidden {
        unsafe { ShowCursor(true) };
        HIDDEN.store(false, Ordering::Relaxed);
    } else if !visible && !currently_hidden {
        unsafe { ShowCursor(false) };
        HIDDEN.store(true, Ordering::Relaxed);
    }
}

/// See the Windows variant: idempotent global cursor show/hide. Never
/// called from `WindowHandle::new`: `CGDisplayHideCursor` is global, so
/// it is bracketed by the capture rather than by window creation.
#[cfg(target_os = "macos")]
pub(crate) fn set_hardware_cursor_visible(visible: bool) {
    use objc2_core_graphics::{CGDisplayHideCursor, CGDisplayShowCursor, CGMainDisplayID};
    use std::sync::atomic::{AtomicBool, Ordering};

    static HIDDEN: AtomicBool = AtomicBool::new(false);

    let currently_hidden = HIDDEN.load(Ordering::Relaxed);
    if visible && currently_hidden {
        let _ = CGDisplayShowCursor(CGMainDisplayID());
        HIDDEN.store(false, Ordering::Relaxed);
    } else if !visible && !currently_hidden {
        let _ = CGDisplayHideCursor(CGMainDisplayID());
        HIDDEN.store(true, Ordering::Relaxed);
    }
}

// ── Platform: screenshot crop (private) ────────────────────────────

#[cfg(target_os = "macos")]
fn crop_screenshot_to_cgimage(screenshot: &CapturedDesktop, monitor_bounds: ScreenRect) -> Option<gxi::BackdropImage> {
    use objc2_core_graphics::{CGBitmapContextCreate, CGBitmapContextCreateImage, CGColorSpace};

    // CoreGraphics already produced a CGImage for this display while capturing;
    // `mac_capture` parks it instead of dropping it, so the common case is a
    // pointer move. The crop below is the fallback, and it is not cheap: it
    // copies the monitor's pixels out of the composite row by row and then
    // `CGBitmapContextCreateImage` copies them again — on the main thread, once
    // per monitor, in the middle of window creation.
    if let Some(image) = crate::system::mac_capture::take_display_image(monitor_bounds) {
        return Some(image);
    }

    let vd = screenshot.bounds;
    let crop_x = (monitor_bounds.min_x() - vd.min_x()) as usize;
    let crop_y = (monitor_bounds.min_y() - vd.min_y()) as usize;
    let crop_w = monitor_bounds.width() as usize;
    let crop_h = monitor_bounds.height() as usize;
    if crop_w == 0 || crop_h == 0 {
        return None;
    }
    let vd_stride = screenshot.width as usize * 4;

    let mut crop_buf = vec![0u8; crop_w * crop_h * 4];
    for row in 0..crop_h {
        let src_off = (crop_y + row) * vd_stride + crop_x * 4;
        let dst_off = row * crop_w * 4;
        let end = (src_off + crop_w * 4).min(screenshot.bgra.len());
        let len = end.saturating_sub(src_off).min(crop_w * 4);
        if len > 0 {
            crop_buf[dst_off..dst_off + len].copy_from_slice(&screenshot.bgra[src_off..src_off + len]);
        }
    }

    let color_space = CGColorSpace::new_device_rgb()?;
    let bitmap_info: u32 = (2 << 12) | 6;
    // SAFETY: `crop_buf` holds `crop_w * 4 * crop_h` bytes and outlives the
    // context; `CGBitmapContextCreateImage` copies the pixels out.
    let ctx = unsafe {
        CGBitmapContextCreate(
            crop_buf.as_mut_ptr() as *mut _,
            crop_w,
            crop_h,
            8,
            crop_w * 4,
            Some(&color_space),
            bitmap_info,
        )
    }?;
    CGBitmapContextCreateImage(Some(&ctx))
}
