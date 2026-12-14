//! Whether a fullscreen game holds a display at a resolution of its own.
//!
//! A game that switches the display mode for itself (`ChangeDisplaySettings` with
//! `CDS_FULLSCREEN`, or a DXGI exclusive mode) does so without saving it: the mode in the
//! registry stays the desktop's. When such a game loses the keyboard it puts the desktop's mode
//! back, and the overlay that took the keyboard has to follow (`App::follow_display_change`).
//! Knowing it beforehand lets the overlay keep out of sight until then, instead of showing at the
//! game's size for the moment before the change. Read-only: the display modes and the foreground
//! window's rectangle.

use flicksnap_shared::geometry::ScreenRect;
use windows::core::PCWSTR;
use windows::Win32::Graphics::Gdi::{
    EnumDisplaySettingsW, DEVMODEW, ENUM_CURRENT_SETTINGS, ENUM_DISPLAY_SETTINGS_MODE, ENUM_REGISTRY_SETTINGS,
};

use super::MonitorInfo;

/// Whether the foreground window, another process's, covers a monitor whose current resolution
/// is not the one saved for it.
pub fn fullscreen_game_holds_display_mode(monitors: &[MonitorInfo]) -> bool {
    let Some(front) = flicksnap_desktop::foreground_window() else {
        return false;
    };
    if front.pid == std::process::id() {
        return false;
    }
    monitors
        .iter()
        .any(|m| covers(front.raw_rect, m.bounds) && is_temporary(&m.name))
}

fn covers(window: ScreenRect, monitor: ScreenRect) -> bool {
    window.contains_rect(&monitor)
}

fn is_temporary(device: &str) -> bool {
    match (
        resolution(device, ENUM_CURRENT_SETTINGS),
        resolution(device, ENUM_REGISTRY_SETTINGS),
    ) {
        (Some(current), Some(saved)) => current != saved,
        _ => false,
    }
}

fn resolution(device: &str, which: ENUM_DISPLAY_SETTINGS_MODE) -> Option<(u32, u32)> {
    let name: Vec<u16> = device.encode_utf16().chain([0]).collect();
    let mut mode = DEVMODEW {
        dmSize: size_of::<DEVMODEW>() as u16,
        ..Default::default()
    };
    // SAFETY: a NUL-terminated device name and a DEVMODEW with dmSize set, both outliving the call.
    let ok = unsafe { EnumDisplaySettingsW(PCWSTR(name.as_ptr()), which, &mut mode) }.as_bool();
    ok.then_some((mode.dmPelsWidth, mode.dmPelsHeight))
}

#[cfg(test)]
mod tests {
    use super::*;
    use flicksnap_shared::geometry::RectExt;

    #[test]
    fn a_game_window_covers_the_monitor_it_fills() {
        let monitor = ScreenRect::from_xy_size(0, 0, 1280, 960);
        assert!(covers(ScreenRect::from_xy_size(0, 0, 1280, 960), monitor));
        assert!(covers(ScreenRect::from_xy_size(-8, -8, 1296, 976), monitor));
        assert!(!covers(ScreenRect::from_xy_size(0, 0, 1280, 912), monitor));
    }
}
