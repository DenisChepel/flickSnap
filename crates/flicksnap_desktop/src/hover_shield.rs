//! A tiny invisible window parked under the cursor during a scrolling
//! capture, so the page under the cursor never sees the pointer.
//!
//! The scrolling capture keeps the cursor on the point the user picked,
//! because that is what aims a wheel. But a cursor resting on a page also
//! *hovers* it: a browser shows the link's address in its corner, a menu
//! drops open, a row highlights, and the pointer turns into a hand. With a
//! shield under the cursor the page gets a mouse-leave instead.
//!
//! Two processes raise one, one after the other. The overlay raises it the
//! moment the user clicks the scroll point, before its own windows hide, and
//! leaves it up with an expiry ([`HoverShield::leave_up`]): the driver takes a
//! moment to start, and without it the page would be hovered all that time.
//! The driver then raises its own over it and closes the overlay's
//! ([`close_hover_shields_except`]).
//!
//! Layered with an alpha of 1 and excluded from capture by display affinity
//! (and the driver's grab skips layered windows anyway): hit-tested like any
//! window but never photographed. It lives on its own thread, because a
//! window whose thread does not pump stalls every hit test the system routes
//! to it.

use std::sync::mpsc;
use std::thread::JoinHandle;
use std::time::Duration;

use windows::core::{w, PCWSTR};
use windows::Win32::Foundation::{COLORREF, HINSTANCE, HWND, LPARAM, LRESULT, POINT, WPARAM};
use windows::Win32::System::LibraryLoader::GetModuleHandleW;
use windows::Win32::UI::WindowsAndMessaging::{
    CreateWindowExW, DefWindowProcW, DestroyWindow, DispatchMessageW, FindWindowExW, GetMessageW, LoadCursorW, PostMessageW,
    PostQuitMessage, RegisterClassW, SetLayeredWindowAttributes, SetTimer, SetWindowDisplayAffinity, ShowWindow, TranslateMessage,
    WindowFromPoint, IDC_ARROW, LWA_ALPHA, MA_NOACTIVATE, MSG, SW_SHOWNOACTIVATE, WDA_EXCLUDEFROMCAPTURE, WM_CLOSE, WM_DESTROY,
    WM_MOUSEACTIVATE, WM_MOUSEHWHEEL, WM_MOUSEWHEEL, WM_TIMER, WNDCLASSW, WS_EX_LAYERED, WS_EX_NOACTIVATE, WS_EX_TOOLWINDOW, WS_EX_TOPMOST,
    WS_POPUP,
};

use flicksnap_shared::geometry::ScreenPoint;

/// How far the shield reaches from its point on each side: it is a
/// `2r + 1` square centered on the cursor. Big enough that a nudge which
/// stays under the driver's pause threshold still leaves the cursor on it
/// most of the time, small enough that a wheel aimed just beside it still
/// lands in the same pane.
pub const HOVER_SHIELD_RADIUS: i32 = 4;

/// The window class both processes register, and how each finds the other's.
const CLASS: PCWSTR = w!("FlickSnapScrollHoverShield");

/// The one timer a shield left up with an expiry runs.
const EXPIRY_TIMER: usize = 1;

/// A shield on screen. Dropping it closes the window and joins its thread,
/// unless [`HoverShield::leave_up`] handed it over first.
pub struct HoverShield {
    hwnd: usize,
    thread: Option<JoinHandle<()>>,
}

impl HoverShield {
    /// Put a shield under the cursor at `point`, topmost. `None` when the
    /// window cannot be made. `expire_after` closes it on its own after that
    /// long, for a shield that is handed over rather than dropped.
    pub fn raise(point: ScreenPoint, expire_after: Option<Duration>) -> Option<Self> {
        let (tx, rx) = mpsc::channel();
        let thread = std::thread::Builder::new()
            .name("hover-shield".into())
            .spawn(move || run(point, expire_after, tx))
            .map_err(|e| log::warn!("could not start the hover shield thread: {e}"))
            .ok()?;

        let Ok(Some(hwnd)) = rx.recv() else {
            let _ = thread.join();
            return None;
        };
        Some(Self {
            hwnd,
            thread: Some(thread),
        })
    }

    /// The shield's window handle, as an integer.
    pub fn hwnd(&self) -> usize {
        self.hwnd
    }

    /// Whether the shield is the window the system hit-tests at `point`
    /// right now, rather than some other topmost window over it.
    pub fn owns(&self, point: ScreenPoint) -> bool {
        unsafe { WindowFromPoint(as_point(point)) }.0 as usize == self.hwnd
    }

    /// Leave the shield on screen after this value is gone. It closes when its
    /// expiry runs out (give it one), when another process closes it
    /// ([`close_hover_shields_except`]), or with the process.
    pub fn leave_up(mut self) {
        self.thread.take();
    }
}

impl Drop for HoverShield {
    fn drop(&mut self) {
        let Some(thread) = self.thread.take() else {
            return;
        };
        // WM_CLOSE destroys the window on its own thread, and WM_DESTROY ends
        // that thread's message loop.
        if let Err(e) = unsafe { PostMessageW(Some(hwnd_of(self.hwnd)), WM_CLOSE, WPARAM(0), LPARAM(0)) } {
            log::warn!("could not close the hover shield: {e}");
            return;
        }
        let _ = thread.join();
    }
}

/// Whether `hwnd` is a hover shield, of this process or another.
pub fn is_hover_shield(hwnd: HWND) -> bool {
    !hwnd.is_invalid() && crate::window_class(hwnd) == "FlickSnapScrollHoverShield"
}

/// Close every hover shield on the desktop except `keep` (a handle from
/// [`HoverShield::hwnd`], or 0 for none): the driver's way of taking over from
/// the one the overlay left up.
pub fn close_hover_shields_except(keep: usize) {
    let mut after: Option<HWND> = None;
    loop {
        let Ok(found) = (unsafe { FindWindowExW(None, after, CLASS, PCWSTR::null()) }) else {
            return;
        };
        if found.is_invalid() {
            return;
        }
        if found.0 as usize != keep {
            let _ = unsafe { PostMessageW(Some(found), WM_CLOSE, WPARAM(0), LPARAM(0)) };
        }
        after = Some(found);
    }
}

/// The shield thread: make the window, report its handle (or `None`), pump
/// until it is closed.
fn run(point: ScreenPoint, expire_after: Option<Duration>, report: mpsc::Sender<Option<usize>>) {
    let Some(hwnd) = create(point) else {
        let _ = report.send(None);
        return;
    };
    if let Some(after) = expire_after {
        let ms = u32::try_from(after.as_millis()).unwrap_or(u32::MAX);
        if unsafe { SetTimer(Some(hwnd), EXPIRY_TIMER, ms, None) } == 0 {
            log::warn!("could not arm the hover shield's expiry; closing it now");
            let _ = unsafe { DestroyWindow(hwnd) };
        }
    }
    let _ = report.send(Some(hwnd.0 as usize));

    let mut msg = MSG::default();
    while unsafe { GetMessageW(&mut msg, None, 0, 0) }.0 > 0 {
        unsafe {
            let _ = TranslateMessage(&msg);
            DispatchMessageW(&msg);
        }
    }
}

fn create(point: ScreenPoint) -> Option<HWND> {
    let instance: HINSTANCE = unsafe { GetModuleHandleW(None) }
        .map_err(|e| log::warn!("GetModuleHandleW failed: {e}"))
        .ok()?
        .into();
    let wc = WNDCLASSW {
        lpfnWndProc: Some(proc),
        hInstance: instance,
        hCursor: unsafe { LoadCursorW(None, IDC_ARROW) }.unwrap_or_default(),
        lpszClassName: CLASS,
        ..Default::default()
    };
    // Fails harmlessly when an earlier shield in this process registered it.
    unsafe { RegisterClassW(&wc) };

    let side = 2 * HOVER_SHIELD_RADIUS + 1;
    let hwnd = unsafe {
        CreateWindowExW(
            WS_EX_LAYERED | WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE,
            CLASS,
            w!(""),
            WS_POPUP,
            point.x - HOVER_SHIELD_RADIUS,
            point.y - HOVER_SHIELD_RADIUS,
            side,
            side,
            None,
            None,
            Some(instance),
            None,
        )
    }
    .map_err(|e| log::warn!("could not create the hover shield: {e}"))
    .ok()?;

    unsafe {
        // Alpha 1 rather than 0: still hit-tested like an opaque window, and
        // one step of blending under the cursor is invisible even if some
        // capture path ever did composite it.
        if let Err(e) = SetLayeredWindowAttributes(hwnd, COLORREF(0), 1, LWA_ALPHA) {
            log::warn!("SetLayeredWindowAttributes on the hover shield failed: {e}");
        }
        // Windows 10 2004+; older systems still skip it as a layered window.
        if let Err(e) = SetWindowDisplayAffinity(hwnd, WDA_EXCLUDEFROMCAPTURE) {
            log::info!("the hover shield could not be excluded from capture: {e}");
        }
        let _ = ShowWindow(hwnd, SW_SHOWNOACTIVATE);
    }
    Some(hwnd)
}

unsafe extern "system" fn proc(hwnd: HWND, msg: u32, wparam: WPARAM, lparam: LPARAM) -> LRESULT {
    match msg {
        // A click on it must not take the focus from the target.
        WM_MOUSEACTIVATE => LRESULT(MA_NOACTIVATE as isize),
        // The user's own wheel: swallowed rather than scrolling the page out
        // from under the stitcher.
        WM_MOUSEWHEEL | WM_MOUSEHWHEEL => LRESULT(0),
        WM_TIMER if wparam.0 == EXPIRY_TIMER => {
            let _ = unsafe { DestroyWindow(hwnd) };
            LRESULT(0)
        }
        WM_DESTROY => {
            unsafe { PostQuitMessage(0) };
            LRESULT(0)
        }
        _ => unsafe { DefWindowProcW(hwnd, msg, wparam, lparam) },
    }
}

fn hwnd_of(raw: usize) -> HWND {
    HWND(raw as *mut core::ffi::c_void)
}

fn as_point(p: ScreenPoint) -> POINT {
    POINT {
        x: p.x,
        y: p.y,
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    /// Needs an interactive desktop: puts real shields on screen for a moment.
    #[test]
    #[ignore = "needs an interactive desktop"]
    fn a_shield_owns_its_point_and_can_be_handed_over() {
        let point = ScreenPoint::new(200, 200);

        let first = HoverShield::raise(point, Some(Duration::from_secs(5))).expect("shield");
        assert!(first.owns(point));
        let first_hwnd = hwnd_of(first.hwnd());
        assert!(is_hover_shield(first_hwnd));
        first.leave_up();

        // The second, raised later, goes over the first and closes it.
        let second = HoverShield::raise(point, None).expect("shield");
        assert!(second.owns(point));
        close_hover_shields_except(second.hwnd());
        let deadline = std::time::Instant::now() + Duration::from_secs(2);
        while crate::window_class(first_hwnd) == "FlickSnapScrollHoverShield" && std::time::Instant::now() < deadline {
            std::thread::sleep(Duration::from_millis(20));
        }
        assert!(!is_hover_shield(first_hwnd), "the handed-over shield is closed");

        let second_hwnd = hwnd_of(second.hwnd());
        drop(second);
        assert!(!is_hover_shield(second_hwnd), "dropping a shield destroys its window");
    }

    #[test]
    #[ignore = "needs an interactive desktop"]
    fn a_left_up_shield_expires_on_its_own() {
        let shield = HoverShield::raise(ScreenPoint::new(220, 220), Some(Duration::from_millis(100))).expect("shield");
        let hwnd = hwnd_of(shield.hwnd());
        shield.leave_up();
        std::thread::sleep(Duration::from_millis(400));
        assert!(!is_hover_shield(hwnd));
    }
}
