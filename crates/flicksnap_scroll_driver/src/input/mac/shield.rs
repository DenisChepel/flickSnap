//! The macOS hover shield: a tiny panel parked under the cursor during a
//! scrolling capture, so the page under it never sees the pointer.
//!
//! The Windows shield (`flicksnap_desktop::HoverShield`) explains why it
//! exists; this one does the same job with AppKit's means:
//!
//! - A borderless, non-activating `NSPanel` with a clear background, no
//!   shadow and `ignoresMouseEvents` set to `NO` explicitly. A transparent
//!   window passes the mouse through unless told otherwise; told otherwise,
//!   the window server hit-tests the whole frame and the page under it gets a
//!   mouse-exit. It draws nothing, so the frame grab has nothing of it to
//!   photograph and no capture exclusion is needed.
//! - The overlay window level and collection behaviour
//!   (`flicksnap_desktop::overlay`), one level up, so it stays above the
//!   shell's border window, over fullscreen apps and on every Space. The
//!   window walk the driver resolves targets with keeps to the normal layers
//!   and so looks past it, the way the Windows half looks past its shield.
//! - AppKit windows belong to the main thread, which on macOS runs the
//!   application's event loop while the capture runs on its own thread
//!   (`main.rs`). The panel is made and closed there through
//!   [`run_on_main`]; a window whose thread stops pumping would put the
//!   spinning cursor over the very point the driver parks the pointer on.
//!
//! There is no hand-over from the overlay as on Windows: one process cannot
//! close another's window here. The page is hovered for the moment the
//! driver takes to start, and the first frame is taken only once the shield
//! is up and the hover has had time to fade (`drive`'s `HOVER_CLEAR`).

use dispatch2::{run_on_main, MainThreadBound};
use objc2::rc::Retained;
use objc2::{MainThreadMarker, MainThreadOnly};
use objc2_app_kit::{NSBackingStoreType, NSColor, NSPanel, NSWindowStyleMask};
use objc2_core_foundation::{CGPoint, CGRect, CGSize};
use objc2_core_graphics::{CGEvent, CGEventTapLocation, CGEventType, CGMouseButton};

use flicksnap_desktop::overlay::{self, OverlayFlags};
use flicksnap_shared::geometry::ScreenPoint;

use super::{as_cg_point, event_source};
use crate::input::SHIELD_RADIUS;

/// The shield on screen. Dropping it closes the panel on the main thread.
pub struct Shield {
    panel: MainThreadBound<Retained<NSPanel>>,
}

impl Drop for Shield {
    fn drop(&mut self) {
        let panel = &self.panel;
        run_on_main(|mtm| panel.get(mtm).close());
        // The `MainThreadBound` then releases the panel on the main thread too.
    }
}

/// Put a [`Shield`] under the cursor at `point` (CG points) and move the
/// cursor onto it. `None` when the main display cannot be found to place it
/// against; the driver then aims the wheel with the cursor as before.
///
/// The move is a real mouse-moved event, not a warp: a warp moves the
/// pointer without telling anyone, and the page would keep the hover state
/// it had until the user next touched the mouse. A moved event makes the
/// window server re-resolve what is under the pointer, so the page gets its
/// mouse-exit now.
pub fn raise_shield(point: ScreenPoint) -> Option<Shield> {
    let frame = shield_frame(point, main_display_height()?);
    let panel = run_on_main(|mtm| MainThreadBound::new(make_panel(frame, mtm), mtm));
    move_cursor_to(point);
    Some(Shield {
        panel,
    })
}

/// The height of the main display (the one with the menu bar) in points:
/// what AppKit's bottom-up screen coordinates are measured against.
fn main_display_height() -> Option<f64> {
    let displays = flicksnap_desktop::active_displays()
        .map_err(|e| warn!("could not list the displays to place the hover shield: {e:?}"))
        .ok()?;
    displays
        .iter()
        .find(|d| d.is_main)
        .map(|d| d.bounds.size.height)
}

/// The shield's frame in AppKit screen coordinates: the `2r + 1` square
/// centered on `point`. `point` is in CG space (origin at the top left of the
/// main display, y down) and AppKit's is the same display flipped (origin at
/// its bottom left, y up), so the square's bottom edge is what moves.
fn shield_frame(point: ScreenPoint, main_height: f64) -> CGRect {
    let r = f64::from(SHIELD_RADIUS);
    let side = 2.0 * r + 1.0;
    let bottom = f64::from(point.y) + r + 1.0;
    CGRect::new(CGPoint::new(f64::from(point.x) - r, main_height - bottom), CGSize::new(side, side))
}

fn make_panel(frame: CGRect, mtm: MainThreadMarker) -> Retained<NSPanel> {
    let panel = NSPanel::initWithContentRect_styleMask_backing_defer(
        NSPanel::alloc(mtm),
        frame,
        NSWindowStyleMask::Borderless | NSWindowStyleMask::NonactivatingPanel,
        NSBackingStoreType::Buffered,
        false,
    );
    // Owned by the `Retained`; a close must not release it a second time.
    unsafe { panel.setReleasedWhenClosed(false) };
    panel.setOpaque(false);
    panel.setBackgroundColor(Some(&NSColor::clearColor()));
    panel.setHasShadow(false);
    panel.setIgnoresMouseEvents(false);
    // This process never becomes active, and a panel hides with its app's
    // deactivation by default.
    panel.setHidesOnDeactivate(false);
    overlay::apply(&panel, OverlayFlags::OVERLAY);
    overlay::raise_above_overlays(&panel);
    panel
}

/// Post one mouse-moved event to `point` through the HID tap, as a person
/// moving the mouse there would.
fn move_cursor_to(point: ScreenPoint) {
    let event = event_source()
        .and_then(|source| CGEvent::new_mouse_event(Some(&source), CGEventType::MouseMoved, as_cg_point(point), CGMouseButton::Left));
    match event {
        Some(event) => CGEvent::post(CGEventTapLocation::HIDEventTap, Some(&event)),
        None => warn!("could not create a mouse-moved event; the page may keep its hover until the mouse moves"),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn the_shield_is_centered_on_the_point_in_flipped_coordinates() {
        // A 1000-point-high main display; the point 100 points from its top.
        let frame = shield_frame(ScreenPoint::new(300, 100), 1000.0);
        let r = f64::from(SHIELD_RADIUS);
        assert_eq!(frame.size.width, 2.0 * r + 1.0);
        assert_eq!(frame.size.height, 2.0 * r + 1.0);
        assert_eq!(frame.origin.x, 300.0 - r);
        // Its top edge, flipped back to CG space, is r above the point.
        let top_in_cg = 1000.0 - (frame.origin.y + frame.size.height);
        assert_eq!(top_in_cg, 100.0 - r);
    }
}
