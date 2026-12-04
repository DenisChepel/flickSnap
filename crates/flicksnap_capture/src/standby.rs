//! Cross-platform standby control plane: the `capture` catalog of FlickSnap's helper
//! protocol (crates/flicksnap_capture/HELPER_PROTOCOL.md §4.5). JSON lines on stdin carry
//! complete CLI snapshots and explicit capture requests; the quit path (`quit`, EOF,
//! a signal, a dead stdout) means the shell is done with us. The screenshot hotkeys
//! are the shell's: it turns a press into the same `capture` request as a tray click.
//! On Windows this process holds them instead while the shell lets it (`--region-hotkey`
//! and its siblings), and starts the capture on the press itself (see `OsHotkeySync`).

use std::ops::ControlFlow;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{mpsc, Arc};
use std::time::SystemTime;

use clap::Parser;
use flicksnap_ipc::catalog::capture::{self, CaptureResult, Event};
use flicksnap_ipc::catalog::ErrorCode;
use flicksnap_ipc::Inbound;
use winit::application::ApplicationHandler;
use winit::event_loop::{ActiveEventLoop, ControlFlow as LoopFlow, EventLoop, EventLoopProxy};
use winit::platform::run_on_demand::EventLoopExtRunOnDemand;

use crate::protocol::out;
use crate::settings::{CaptureMode, CliArgs};

/// What the event loop is handed from stdin.
enum Input {
    Settings(Vec<String>),
    Capture(CaptureMode),
    /// A press of a gesture held as a system hotkey (Windows; there are none elsewhere).
    #[cfg_attr(not(windows), allow(dead_code))]
    Hotkey(flicksnap_hotkeys::Gesture),
    /// A malformed line, answered with `bad_command` in arrival order.
    Invalid(String),
}

pub struct Standby {
    input_rx: mpsc::Receiver<Input>,
    parent_gone: Arc<AtomicBool>,
    capture_active: Arc<AtomicBool>,
    os_hotkeys: OsHotkeySync,
}

impl Standby {
    pub fn new(proxy: EventLoopProxy<()>) -> anyhow::Result<Self> {
        let parent_gone = Arc::new(AtomicBool::new(false));
        let capture_active = Arc::new(AtomicBool::new(false));

        // The quit path. Between captures it wakes the loop, which returns
        // from `wait` and ends with `done{stopped}`. Mid-capture the overlay
        // owns the main thread and `wait` is not listening, so the process
        // ends from here: the overlay closes without writing the session.
        // SeqCst pairs with wait()'s store(capture_active)-then-load(parent_gone):
        // the total order guarantees at least one side sees the other, so a
        // quit racing a capture request either exits here or is caught by wait()'s
        // re-check, never a fully orphaned capture.
        let parent_gone_quit = Arc::clone(&parent_gone);
        let capture_active_quit = Arc::clone(&capture_active);
        let proxy_quit = proxy.clone();
        flicksnap_ipc::lifetime::install(
            move |reason| {
                parent_gone_quit.store(true, Ordering::SeqCst);
                let _ = proxy_quit.send_event(());
                if capture_active_quit.load(Ordering::SeqCst) {
                    let spawned = std::thread::Builder::new()
                        .name("standby-quit".into())
                        .spawn(move || {
                            log::info!("quit ({reason:?}) during a capture; closing the overlay");
                            crate::finish(CaptureResult::Stopped, None)
                        });
                    if spawned.is_err() {
                        flicksnap_ipc::lifetime::exit(flicksnap_ipc::exit::OK);
                    }
                }
            },
            capture::QUIT_GRACE + flicksnap_ipc::SELF_EXIT_MARGIN,
        );

        let (input_tx, input_rx) = mpsc::channel();
        let os_hotkeys = OsHotkeySync::start(input_tx.clone(), proxy.clone());
        flicksnap_ipc::read_commands::<capture::Command>(move |inbound| {
            let input = match inbound {
                Inbound::Command(capture::Command::Settings {
                    args,
                }) => Input::Settings(args),
                Inbound::Command(capture::Command::Capture {
                    mode,
                }) => Input::Capture(match mode {
                    capture::CaptureMode::Region => CaptureMode::Region,
                    capture::CaptureMode::Screen => CaptureMode::Screen,
                    capture::CaptureMode::Window => CaptureMode::Window,
                }),
                Inbound::Malformed {
                    reason,
                } => Input::Invalid(reason),
            };
            if input_tx.send(input).is_err() {
                return ControlFlow::Break(());
            }
            let _ = proxy.send_event(());
            ControlFlow::Continue(())
        });
        Ok(Self {
            input_rx,
            parent_gone,
            capture_active,
            os_hotkeys,
        })
    }

    /// Returns false when the quit path fired before a capture was requested.
    pub fn wait(&mut self, args: &mut CliArgs, event_loop: &mut EventLoop<()>) -> anyhow::Result<bool> {
        loop {
            self.capture_active
                .store(false, Ordering::SeqCst);

            // A capture request queued meanwhile is stale, superseded by the overlay
            // the user just saw, and is refused; a hotkey pressed while the overlay was
            // open is dropped, as the shell's hook does. A settings snapshot is applied:
            // the shell sends one only when it changed, and one that raced the overlay
            // (say the one taking the screenshot gestures back) would otherwise be lost.
            // Everything is answered in arrival order.
            while let Ok(input) = self.input_rx.try_recv() {
                match input {
                    Input::Settings(raw_args) => apply_settings(args, &mut self.os_hotkeys, raw_args),
                    Input::Capture(_) => out().error(ErrorCode::Rejected, "a capture was already open", false),
                    Input::Invalid(reason) => out().error(ErrorCode::BadCommand, reason, false),
                    Input::Hotkey(_) => {}
                }
            }

            self.os_hotkeys.update(args);
            out().emit(&Event::Ready {});
            let mut app = StandbyApp {
                args,
                input_rx: &self.input_rx,
                parent_gone: &self.parent_gone,
                os_hotkeys: &mut self.os_hotkeys,
                selected: None,
            };
            event_loop.run_app_on_demand(&mut app)?;

            let Some(selected) = app.selected else {
                return Ok(false);
            };
            self.capture_active
                .store(true, Ordering::SeqCst);
            if self.parent_gone.load(Ordering::SeqCst) {
                // EOF raced the capture request and the reader thread may already be gone —
                // without it the mid-capture kill switch is disarmed, so don't start.
                return Ok(false);
            }
            let root = args
                .session_root
                .as_deref()
                .expect("clap requires session root");
            match create_session_dir(root) {
                Ok(session) => {
                    args.session_dir = Some(session.clone());
                    args.capture_mode = selected;
                    out().emit(&Event::Session {
                        dir: session.to_string_lossy().into_owned(),
                    });
                    return Ok(true);
                }
                Err(err) => {
                    // Environmental (root deleted, disk full, ACL): not worth a process
                    // exit that burns one of the shell's crash-fallback strikes. Report
                    // and go back to waiting; the shell clears its overlay gate on this.
                    log::error!("failed to create session dir in {}: {err}", root.display());
                    out().error(ErrorCode::IoFailed, format!("failed to create session dir: {err}"), false);
                }
            }
        }
    }
}

struct StandbyApp<'a> {
    args: &'a mut CliArgs,
    input_rx: &'a mpsc::Receiver<Input>,
    parent_gone: &'a AtomicBool,
    os_hotkeys: &'a mut OsHotkeySync,
    selected: Option<CaptureMode>,
}

/// Replaces `args` with a settings snapshot and holds its screenshot gestures. Every snapshot is
/// answered with one `hotkeys`, a rejected one too (after its error, naming the gestures the
/// previous settings still hold): the shell waits for one answer per snapshot it sent.
fn apply_settings(args: &mut CliArgs, os_hotkeys: &mut OsHotkeySync, raw_args: Vec<String>) {
    let rejection = match CliArgs::try_parse_from(std::iter::once("flicksnap_capture".to_string()).chain(raw_args)) {
        Ok(next) if next.standby => {
            *args = next;
            os_hotkeys.answer(args);
            return;
        }
        Ok(_) => "settings snapshot must include --standby".to_string(),
        Err(err) => err.to_string(),
    };
    // A rejected snapshot changes nothing: the previous settings stay.
    out().error(ErrorCode::Rejected, format!("rejected settings snapshot: {rejection}"), false);
    os_hotkeys.answer(args);
}

impl StandbyApp<'_> {
    /// One pass over everything that can need attention. Shared by `about_to_wait`
    /// and `user_event`: on Windows, `exit()` is only observed when it is set inside
    /// message dispatch — a wake-up whose work was deferred to the next
    /// `about_to_wait` would park the loop in an INFINITE wait with the exit
    /// decision already made. An exit decided in `about_to_wait` itself (a
    /// request whose wake a capture cycle swallowed) is why every exit also sets
    /// the control flow: see `control_flow`.
    fn process_pending(&mut self, event_loop: &ActiveEventLoop) {
        // The loop dispatches one final AboutToWait while unwinding after exit() —
        // a request landing in that instant must not overwrite the selection or apply
        // settings mid-teardown; it is drained as stale at the next wait().
        if self.selected.is_some() || event_loop.exiting() {
            return;
        }
        let exit = self.pass();
        event_loop.set_control_flow(control_flow(exit));
        if exit {
            event_loop.exit();
        }
    }

    /// The work of `process_pending`; true when the loop must exit.
    fn pass(&mut self) -> bool {
        if self.parent_gone.load(Ordering::SeqCst) {
            return true;
        }
        while let Ok(input) = self.input_rx.try_recv() {
            match input {
                Input::Settings(raw_args) => apply_settings(self.args, self.os_hotkeys, raw_args),
                Input::Capture(mode) => {
                    self.selected = Some(mode);
                    return true;
                }
                Input::Hotkey(gesture) => {
                    // Against the current settings: a gesture the shell has just taken back
                    // (a snapshot that arrived after the press) starts nothing.
                    let hotkeys = self.args.capture_hotkeys();
                    if let Some(&(_, mode)) = hotkeys
                        .iter()
                        .find(|(held, _)| *held == gesture)
                    {
                        log::info!("system hotkey {gesture} pressed: {mode:?} capture");
                        self.selected = Some(mode);
                        return true;
                    }
                }
                Input::Invalid(reason) => out().error(ErrorCode::BadCommand, reason, false),
            }
        }
        false
    }
}

/// The control flow after a pass. Exiting must not leave `Wait`: Windows
/// checks the exit code only after the wait returns, so an exit decided in
/// `about_to_wait` with nothing else queued would block INFINITE. `Poll`
/// makes that wait return at once (the capture cycle sets its own flow).
/// Otherwise blocked until stdin wakes the loop.
fn control_flow(exit: bool) -> LoopFlow {
    if exit {
        LoopFlow::Poll
    } else {
        LoopFlow::Wait
    }
}

impl ApplicationHandler for StandbyApp<'_> {
    fn resumed(&mut self, event_loop: &ActiveEventLoop) {
        event_loop.set_control_flow(LoopFlow::Wait);
    }

    fn user_event(&mut self, event_loop: &ActiveEventLoop, _event: ()) {
        self.process_pending(event_loop);
    }

    fn about_to_wait(&mut self, event_loop: &ActiveEventLoop) {
        self.process_pending(event_loop);
    }

    fn window_event(&mut self, _event_loop: &ActiveEventLoop, _window_id: winit::window::WindowId, _event: winit::event::WindowEvent) {}
}

/// The screenshot gestures this process holds as system hotkeys (Windows; a no-op elsewhere).
///
/// The shell's low-level hook sees every press, but a hook never earns a process the right to
/// take the foreground: Windows grants it to the process a system hotkey is delivered to, until
/// the next input (the key-up, which goes to the app in front). Without it the overlay cannot
/// come up over an app that holds the foreground in fullscreen (a video player sits in its own
/// z-order band above every desktop window until it loses the foreground). So this process, the
/// one that shows the overlay, holds the gestures and starts the capture on the press itself,
/// as one process and one hop: the press wakes the standby loop, which grabs the screen and shows
/// the overlay while the key is still down. The shell learns of the capture from `session`, and
/// leaves each gesture this reports held (`hotkeys`) out of its hook. The registrations live on
/// their own thread and outlast every capture cycle; they go with the process.
struct OsHotkeySync {
    #[cfg(windows)]
    hotkeys: Option<flicksnap_hotkeys::os_hotkeys::OsHotkeys>,
    /// The gestures last asked for, each with its capture: what [`OsHotkeySync::update`] compares
    /// against.
    asked: Option<Vec<(flicksnap_hotkeys::Gesture, CaptureMode)>>,
}

impl OsHotkeySync {
    /// Starts the registration thread with nothing held. A press goes to the standby loop as
    /// [`Input::Hotkey`].
    #[cfg(windows)]
    fn start(input: mpsc::Sender<Input>, proxy: EventLoopProxy<()>) -> Self {
        use flicksnap_hotkeys::os_hotkeys::{OsHotkeyEvent, OsHotkeys};

        let hotkeys = OsHotkeys::start(move |event| match event {
            OsHotkeyEvent::Held(held) => report_held(&held),
            OsHotkeyEvent::Pressed(gesture) => {
                if input.send(Input::Hotkey(gesture)).is_ok() {
                    let _ = proxy.send_event(());
                }
            }
        });
        // Not fatal: without it the shell's hook keeps every gesture, as before.
        let hotkeys = hotkeys
            .map_err(|e| log::warn!("system hotkeys unavailable: {e}"))
            .ok();
        Self {
            hotkeys,
            asked: None,
        }
    }

    #[cfg(not(windows))]
    fn start(_input: mpsc::Sender<Input>, _proxy: EventLoopProxy<()>) -> Self {
        Self {
            asked: None,
        }
    }

    /// Holds the capture gestures of the settings in force when they changed since last asked,
    /// answering with one `hotkeys` event: the command line's at startup (the shell counts that
    /// answer as its first), and nothing on a return to standby that changed nothing.
    fn update(&mut self, args: &CliArgs) {
        if self.asked.as_ref() == Some(&args.capture_hotkeys()) {
            return;
        }
        self.answer(args);
    }

    /// Holds exactly the capture gestures of `args` and answers with one `hotkeys` event, even
    /// when they did not change: the shell counts one answer per settings snapshot to know when
    /// the gestures are let go (CAPTURE_PROTOCOL.md §1.2), and answers come in order. Where none
    /// can be held, the answer is that none are.
    fn answer(&mut self, args: &CliArgs) {
        let asked = args.capture_hotkeys();
        #[cfg(windows)]
        if let Some(hotkeys) = &self.hotkeys {
            // the registration thread answers, an unchanged set included
            hotkeys.set(
                asked
                    .iter()
                    .map(|&(gesture, _)| gesture)
                    .collect(),
            );
            self.asked = Some(asked);
            return;
        }
        self.asked = Some(asked);
        report_held(&[]);
    }
}

/// The `hotkeys` answer: the gestures held now.
fn report_held(held: &[flicksnap_hotkeys::Gesture]) {
    log::info!("holding system hotkeys: {held:?}");
    out().emit(&Event::Hotkeys {
        held: held
            .iter()
            .map(ToString::to_string)
            .collect(),
    });
}

fn create_session_dir(root: &Path) -> anyhow::Result<PathBuf> {
    std::fs::create_dir_all(root)?;
    let stamp = SystemTime::now()
        .duration_since(SystemTime::UNIX_EPOCH)?
        .as_nanos();
    let path = root.join(format!("capture-{stamp}-{}", std::process::id()));
    std::fs::create_dir(&path)?;
    Ok(path)
}

#[cfg(test)]
mod tests {
    use super::*;

    /// An exit decided in `about_to_wait` (the shell gone, a selection) must
    /// not leave the loop to block in `Wait`, where Windows never gets to check
    /// the exit code.
    #[test]
    fn an_exit_never_waits() {
        assert_eq!(control_flow(true), LoopFlow::Poll);
        assert_eq!(control_flow(false), LoopFlow::Wait);
    }
}
