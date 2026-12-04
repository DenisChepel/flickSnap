//! Windows system hotkeys (`RegisterHotKey`) for a process that must take the foreground when one
//! is pressed: the standby capturer (crates/flicksnap_capture/CAPTURE_PROTOCOL.md §1.2).
//!
//! The low-level hook in this crate sees every key, but a hook never earns its process the right
//! to take the foreground. Windows gives that right to the process a system hotkey is delivered
//! to, and it is the only way past an app that holds the foreground in fullscreen (a video player
//! in its immersive z-order band, above every desktop window). So the process that shows the
//! window registers the gesture itself, and nothing else may swallow the press first: the shell's
//! hook leaves a gesture alone while this reports it held.
//!
//! The right lasts only until the next input: a hotkey takes the key-down, and the key-up goes to
//! the app in front. So the window must come up while the key is still held, which is why the
//! process that shows it acts on the press itself instead of relaying it anywhere.
//!
//! One thread per [`OsHotkeys`] owns the registrations (a `RegisterHotKey` with no window belongs
//! to the registering thread, which receives its `WM_HOTKEY`). The callback runs on that thread.

use std::sync::{Arc, Mutex};
use std::thread::{self, JoinHandle};

use windows::Win32::Foundation::{LPARAM, WPARAM};
use windows::Win32::System::Threading::GetCurrentThreadId;
use windows::Win32::UI::Input::KeyboardAndMouse::{RegisterHotKey, UnregisterHotKey, HOT_KEY_MODIFIERS, MOD_NOREPEAT};
use windows::Win32::UI::WindowsAndMessaging::{
    GetMessageW, PeekMessageW, PostThreadMessageW, MSG, PM_NOREMOVE, WM_APP, WM_HOTKEY, WM_QUIT,
};

use crate::hotkeys::lock;
use crate::{Error, Gesture};

/// Posted to the thread when [`OsHotkeys::set`] changed the wanted gestures.
const WM_SYNC: u32 = WM_APP + 0x4F;
/// The `RegisterHotKey` ids an application may use.
const IDS: std::ops::Range<i32> = 1..0xC000;

/// What the registration thread reports.
#[derive(Clone, Debug, PartialEq, Eq)]
pub enum OsHotkeyEvent {
    /// After every [`OsHotkeys::set`]: the wanted gestures Windows accepted, in the order asked.
    /// One left out is taken (another app holds it) or reserved by the system, as F12 is.
    Held(Vec<Gesture>),
    /// A held gesture was pressed (auto-repeat is not reported). This process may take the
    /// foreground until the key is released.
    Pressed(Gesture),
}

/// The registration thread. Dropping it unregisters everything, ends the thread and joins it.
pub struct OsHotkeys {
    thread_id: u32,
    wanted: Arc<Mutex<Vec<Gesture>>>,
    thread: Option<JoinHandle<()>>,
}

impl OsHotkeys {
    /// Starts the thread with nothing registered. `on_event` runs on it and must not block.
    pub fn start(on_event: impl FnMut(OsHotkeyEvent) + Send + 'static) -> Result<Self, Error> {
        let wanted = Arc::new(Mutex::new(Vec::new()));
        let (ready_tx, ready_rx) = std::sync::mpsc::channel();
        let thread_wanted = Arc::clone(&wanted);
        let thread = thread::Builder::new()
            .name("flicksnap-os-hotkeys".into())
            .spawn(move || run(&thread_wanted, on_event, &ready_tx))
            .map_err(|e| Error::HookFailed(e.to_string()))?;
        let thread_id = ready_rx
            .recv()
            .map_err(|_| Error::HookFailed("the system hotkey thread exited during startup".into()))?;
        Ok(Self {
            thread_id,
            wanted,
            thread: Some(thread),
        })
    }

    /// Replaces the registered gestures with `gestures` (duplicates and gestures with no key are
    /// ignored). Asynchronous: the thread answers with [`OsHotkeyEvent::Held`].
    pub fn set(&self, gestures: Vec<Gesture>) {
        *lock(&self.wanted) = gestures;
        // SAFETY: posting to a thread id is always safe; its queue exists (created before
        // `start` returned).
        let _ = unsafe { PostThreadMessageW(self.thread_id, WM_SYNC, WPARAM(0), LPARAM(0)) };
    }
}

impl Drop for OsHotkeys {
    fn drop(&mut self) {
        // SAFETY: as in `set`.
        let _ = unsafe { PostThreadMessageW(self.thread_id, WM_QUIT, WPARAM(0), LPARAM(0)) };
        if let Some(thread) = self.thread.take() {
            let _ = thread.join();
        }
    }
}

/// One gesture Windows accepted, under its `RegisterHotKey` id.
struct Held {
    gesture: Gesture,
    id: i32,
}

fn run(wanted: &Mutex<Vec<Gesture>>, mut on_event: impl FnMut(OsHotkeyEvent), ready: &std::sync::mpsc::Sender<u32>) {
    let mut msg = MSG::default();
    // SAFETY: plain Win32 calls with a valid out-pointer. PeekMessageW creates this thread's queue
    // so a message posted right after `start` returns cannot be lost.
    unsafe {
        let _ = PeekMessageW(&mut msg, None, 0, 0, PM_NOREMOVE);
        let _ = ready.send(GetCurrentThreadId());
    }

    let mut held: Vec<Held> = Vec::new();
    // SAFETY: `msg` is valid for every call. Only thread messages arrive: this thread has no window.
    while unsafe { GetMessageW(&mut msg, None, 0, 0) }.0 > 0 {
        match msg.message {
            WM_SYNC => {
                let gestures = lock(wanted).clone();
                sync(&mut held, &gestures);
                on_event(OsHotkeyEvent::Held(held.iter().map(|h| h.gesture).collect()));
            }
            WM_HOTKEY => {
                let id = msg.wParam.0 as i32;
                if let Some(h) = held.iter().find(|h| h.id == id) {
                    on_event(OsHotkeyEvent::Pressed(h.gesture));
                }
            }
            _ => {}
        }
    }
    sync(&mut held, &[]);
}

/// Unregisters what is no longer wanted, then registers what is newly wanted, in order.
fn sync(held: &mut Vec<Held>, wanted: &[Gesture]) {
    held.retain(|h| {
        let keep = wanted.contains(&h.gesture);
        if !keep {
            // SAFETY: `id` was registered on this thread with no window.
            let _ = unsafe { UnregisterHotKey(None, h.id) };
        }
        keep
    });
    for &gesture in wanted {
        if gesture.validate().is_err() || held.iter().any(|h| h.gesture == gesture) {
            continue;
        }
        let Some(vk) = gesture.key.to_vk() else {
            continue;
        };
        let Some(id) = IDS
            .clone()
            .find(|id| !held.iter().any(|h| h.id == *id))
        else {
            break;
        };
        // `Modifiers` bits are MOD_ALT, MOD_CONTROL, MOD_SHIFT and MOD_WIN. MOD_NOREPEAT: one
        // report per press.
        let modifiers = HOT_KEY_MODIFIERS(u32::from(gesture.modifiers.bits())) | MOD_NOREPEAT;
        // SAFETY: no window, so WM_HOTKEY is posted to this thread, whose loop reads it.
        if unsafe { RegisterHotKey(None, id, modifiers, u32::from(vk)) }.is_ok() {
            held.push(Held {
                gesture,
                id,
            });
        }
    }
    held.sort_by_key(|h| wanted.iter().position(|g| *g == h.gesture));
}

#[cfg(test)]
mod tests {
    use std::sync::mpsc;
    use std::time::Duration;

    use super::*;
    use crate::{Key, Modifiers};

    /// A free gesture is held, a taken one is left out, and an empty set releases everything.
    #[test]
    fn set_reports_what_windows_accepted() {
        let (tx, rx) = mpsc::channel();
        let first = OsHotkeys::start({
            let tx = tx.clone();
            move |event| {
                let _ = tx.send(("first", event));
            }
        })
        .unwrap();
        let second = OsHotkeys::start(move |event| {
            let _ = tx.send(("second", event));
        })
        .unwrap();
        // Unlikely to be held by anything else on a test machine.
        let gesture = Gesture::new(Key::F19, Modifiers::CONTROL | Modifiers::ALT | Modifiers::SHIFT);
        let wait = || {
            rx.recv_timeout(Duration::from_secs(5))
                .unwrap()
        };

        first.set(vec![gesture, Gesture::new(Key::None, Modifiers::NONE)]);
        assert_eq!(wait(), ("first", OsHotkeyEvent::Held(vec![gesture])));
        second.set(vec![gesture]);
        assert_eq!(wait(), ("second", OsHotkeyEvent::Held(vec![])));
        first.set(vec![]);
        assert_eq!(wait(), ("first", OsHotkeyEvent::Held(vec![])));
        second.set(vec![gesture]);
        assert_eq!(wait(), ("second", OsHotkeyEvent::Held(vec![gesture])));
    }
}
