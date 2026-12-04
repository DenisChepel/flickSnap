//! The Windows foreground grant, and whether a fullscreen app holds the foreground.
//!
//! Windows lets only the process that owns the foreground (or one it handed the right to) bring
//! a window to the front. A process about to make another process show a window hands the right
//! on, once, with `AllowSetForegroundWindow`: FlickSnap.Ui to a helper it just spawned, flicksnap_capture
//! to the shell and the browser, the shell extension to FlickSnap.Ui.
//!
//! A window refused the foreground is normally still on screen, just without the keyboard. Not
//! when a fullscreen app holds the foreground: a fullscreen Store app (a video in the Media
//! Player) sits above every desktop window, topmost ones included, until it loses the
//! foreground. A refused window is then hidden behind it, and cannot even be dismissed.

use std::io;

/// Lets `process_id` (or, with `None`, any process: `ASFW_ANY`) take the foreground once.
///
/// Windows: `AllowSetForegroundWindow`; an error carries the Win32 code (Windows refuses unless
/// this process may itself set the foreground right now). Off Windows the concept does not exist
/// and the answer is [`io::ErrorKind::Unsupported`]. Any thread.
pub fn grant(process_id: Option<u32>) -> io::Result<()> {
    imp::grant(process_id)
}

/// Whether an app that sits above every desktop window holds the foreground: a fullscreen Store
/// app, or a Direct3D game in exclusive mode. Read from the shell's notification state
/// (`SHQueryUserNotificationState`), keeping only the two states that mean such an app; its
/// general "busy" state (any fullscreen program, or presentation settings) is left out, since a
/// topmost window of ours still shows over an ordinary fullscreen window. A window of ours that
/// was refused the foreground while this is true is behind that app, not merely unfocused. False
/// off Windows, and when the shell cannot say. Any thread.
pub fn fullscreen_app_in_front() -> bool {
    imp::fullscreen_app_in_front()
}

#[cfg(windows)]
mod imp {
    use std::io;
    use windows::Win32::UI::Shell::{SHQueryUserNotificationState, QUNS_APP, QUNS_RUNNING_D3D_FULL_SCREEN};
    use windows::Win32::UI::WindowsAndMessaging::{AllowSetForegroundWindow, ASFW_ANY};

    pub(super) fn fullscreen_app_in_front() -> bool {
        // QUNS_APP is a fullscreen Store app; a windowed one reads as QUNS_ACCEPTS_NOTIFICATIONS.
        // SAFETY: takes no arguments and returns the state by value.
        unsafe { SHQueryUserNotificationState() }.is_ok_and(|state| matches!(state, QUNS_RUNNING_D3D_FULL_SCREEN | QUNS_APP))
    }

    pub(super) fn grant(process_id: Option<u32>) -> io::Result<()> {
        let pid = process_id.unwrap_or(ASFW_ANY);
        unsafe { AllowSetForegroundWindow(pid) }.map_err(|e| {
            // HRESULT_FROM_WIN32 keeps the Win32 code in the low 16 bits.
            let code = e.code().0;
            if (code as u32) & 0xFFFF_0000 == 0x8007_0000 {
                io::Error::from_raw_os_error(code & 0xFFFF)
            } else {
                io::Error::other(e.message())
            }
        })
    }
}

#[cfg(not(windows))]
mod imp {
    use std::io;

    pub(super) fn grant(_process_id: Option<u32>) -> io::Result<()> {
        Err(io::Error::new(
            io::ErrorKind::Unsupported,
            "the foreground grant exists only on Windows",
        ))
    }

    pub(super) fn fullscreen_app_in_front() -> bool {
        false
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn grant_is_unsupported_off_windows() {
        let result = grant(None);
        if cfg!(windows) {
            // Windows answers either way depending on who owns the foreground; it must not panic
            // and an error must carry a code.
            if let Err(e) = result {
                assert!(e.raw_os_error().is_some() || e.kind() == io::ErrorKind::Other);
            }
        } else {
            assert_eq!(result.unwrap_err().kind(), io::ErrorKind::Unsupported);
        }
    }

    #[test]
    fn a_fullscreen_app_is_never_in_front_off_windows() {
        // On Windows the answer depends on the desktop the test runs on; it must not panic.
        let in_front = fullscreen_app_in_front();
        if !cfg!(windows) {
            assert!(!in_front);
        }
    }
}
