using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using FlickSnap.Config;
using FlickSnap.Ipc;
using FlickSnap.Util;
using IpcCaptureMode = FlickSnap.Ipc.CaptureMode;

namespace FlickSnap.UI
{
    /// <summary>
    /// Runs the capturer in its lightweight request-waiting standby mode over the <c>capture</c>
    /// catalog (HELPER_PROTOCOL.md §4.5). The screenshot hotkeys stay with the shell: a press,
    /// like a tray click, reaches the standby through <see cref="TryCaptureAsync"/>.
    /// Exists only while warm capture is in effect: created and disposed by
    /// <c>App.ConfigureCaptureStandby</c>, which owns the choice between this and the classic
    /// one-shot path. When standby cannot work — missing permission or binary,
    /// permission-revoked exit, repeated crashes — the supervisor calls the fallback delegate
    /// exactly once and stops; the shell then reverts to one-shot capture for the rest of its
    /// process lifetime without touching the saved setting.
    /// </summary>
    internal sealed class CaptureStandbySupervisor : IDisposable
    {
        private const int MaxConsecutiveFailures = 3;

        /// <summary>A process that has been running this long forgives earlier crashes:
        /// without this, three unrelated crashes weeks apart (say one per GPU driver
        /// update) would silently degrade a long-lived session to one-shot forever.
        /// Watchdog kills are exempt — see the failure accounting in SuperviseAsync.</summary>
        private static readonly TimeSpan StableUptime = TimeSpan.FromMinutes(10);

        /// <summary>How long the overlay may stay open before the process is presumed hung
        /// and killed (the crash path then restarts or falls back). Generous on purpose —
        /// people do sit in the overlay — because a false positive costs a capture, while a
        /// true hang would otherwise swallow tray clicks and block updates forever.</summary>
        private static readonly TimeSpan OverlayHangTimeout = TimeSpan.FromMinutes(30);

        private static CaptureStandbySupervisor _current;

        /// <summary>True while the standby capturer's overlay is on screen (or an accepted
        /// request is about to put it there) — merged into ScreenCapturePage.IsCaptureActive
        /// for the IdleMonitor update gate.</summary>
        public static bool IsOverlayOpen =>
            Volatile.Read(ref _current) is { } current && current.OverlayInProgress;

        private enum CaptureState { Waiting, Ready, Requested, Open }

        private CaptureState State => (CaptureState)Volatile.Read(ref _state);
        private bool OverlayInProgress => State is CaptureState.Requested or CaptureState.Open;

        private void Transition(CaptureState from, CaptureState to) =>
            Interlocked.CompareExchange(ref _state, (int)to, (int)from);

        private readonly CancellationTokenSource _stop = new();
        private readonly object _stdinGate = new();
        private Action _onFallback;
        // the shell's hotkeys, which decide whether this capturer may hold the screenshot gestures
        private readonly HotkeyManager _hotkeys;
        private Action _returnFocus;
        private HelperClient<CaptureEvent, CaptureCommand> _client;
        // Completes once _client's process is gone and this supervisor has reset its state
        // (_client null, Waiting): what a capture request that may have reached it waits for.
        // Published with _client, under _stdinGate.
        private Task _clientEnded = Task.CompletedTask;
        private string _lastSettings;
        private int _state;
        private long _overlayOpenedAtTicks;
        private int _watchdogKilled;
        // Whether the capturer may still start a screenshot on a gesture of its own: the gestures
        // of the last snapshot sent ("" for none), and how many snapshots it has yet to answer
        // with `hotkeys` (one per snapshot, in order, whether or not its gestures changed and
        // whether or not it was accepted: counting only changes left the count waiting forever
        // when the capturer saw no change in a different flag string, or refused the snapshot).
        // Under their own lock, which the stdout reader takes too: _stdinGate can be held by a
        // write blocked on a full pipe.
        private readonly object _hotkeysGate = new();
        private string _sentHotkeys = "";
        private int _hotkeyAnswersDue;
        private TaskCompletionSource _hotkeysReleased;

        /// <summary>How long a one-shot capture waits for the capturer to let the screenshot
        /// gestures go. It answers within milliseconds; this only bounds a lost answer.</summary>
        private static readonly TimeSpan HotkeyReleaseTimeout = TimeSpan.FromSeconds(1);

        /// <summary>How long a one-shot capture waits, after killing a standby capturer that did not
        /// answer, for its exit to be seen. Only a process that cannot be killed takes longer.</summary>
        private static readonly TimeSpan UnansweredKillTimeout = TimeSpan.FromSeconds(5);

        /// <summary>How long a shell-initiated capture waits for its command to be written. A
        /// capturer that reads its stdin takes microseconds; this only bounds one that stopped.</summary>
        private static readonly TimeSpan CaptureSendTimeout = TimeSpan.FromSeconds(1);

        public CaptureStandbySupervisor(Action onFallback)
        {
            _onFallback = onFallback;
            _current = this;
            SettingsRoot.Current.Capture.PropertyChanged += OnSettingsChanged;
            SettingsRoot.Current.General.PropertyChanged += OnSettingsChanged;
            // the recording, upload and share modes decide the strip's VIDEO, UPLOAD and SHARE
            // buttons (--no-video / --no-upload / --no-share); everything else on those pages is
            // deduped away by the fingerprint in SendSettings.
            SettingsRoot.Current.Recording.PropertyChanged += OnSettingsChanged;
            SettingsRoot.Current.Uploads.PropertyChanged += OnSettingsChanged;
            SettingsRoot.Current.ShareRegion.PropertyChanged += OnSettingsChanged;
            // the magnifier's key (--magnifier-keys) and, on Windows, the screenshot gestures the
            // capturer holds (--region-hotkey and its siblings); the other global hotkeys change no
            // argument and are deduped away the same way
            SettingsRoot.Current.Hotkeys.PropertyChanged += OnSettingsChanged;
            // whether it may hold them at all
            _hotkeys = HotkeyManager.Current;
            if (_hotkeys != null)
                _hotkeys.CapturerArmedChanged += OnCapturerArmedChanged;
            _ = Task.Run(RunAsync);
        }

        /// <summary>
        /// Routes a shell-initiated capture (hotkey, tray, menu) to the waiting standby process.
        /// True: handled, either sent or dropped because an overlay is already up. False: standby cannot take it right now
        /// (no supervisor, faulted, or between a capture and the next <c>ready</c>), so the
        /// caller must run the classic one-shot capture instead. Nothing is ever queued: a request that cannot be
        /// satisfied promptly is either dropped as a duplicate or taken over by the fallback.
        /// <para>The write runs off the caller's (UI) thread: it takes _stdinGate, which a write
        /// blocked on a full pipe can hold. One that does not finish in time must not land later and
        /// open the standby overlay over the one-shot one. If it has not got the lock yet, it is
        /// marked expired and skips itself once it does (<see cref="CaptureRequest"/>): false at once.
        /// If it has, the command may have gone out, so the capturer it went to is killed and this
        /// waits until that very process has exited and the supervisor has reset its state: false
        /// then, for the one-shot path; true, dropping the request, when that cannot be confirmed.
        /// Either way the capturer is killed, and the supervise loop restarts it. The foreground
        /// grant is the process's right, not the thread's, so it still reaches the overlay from
        /// there.</para>
        /// </summary>
        public static async Task<bool> TryCaptureAsync(CaptureMode mode, Action returnFocus)
        {
            if (Volatile.Read(ref _current) is not { } current)
                return false;
            var request = new CaptureRequest();
            var send = Task.Run(() => current.TrySendCapture(mode, returnFocus, request));
            if (await Task.WhenAny(send, Task.Delay(CaptureSendTimeout)) == send)
                return await send;

            Debug.WriteLine("Standby capturer did not take a capture request in time");
            try
            {
                SentryConfig.CaptureHandled(new TimeoutException("Standby capturer did not take a capture request in time"),
                    "capture.standby-capture-unsent");
            }
            catch { }

            if (Interlocked.CompareExchange(ref request.Phase, CaptureRequest.Expired, CaptureRequest.Pending)
                == CaptureRequest.Pending)
            {
                // still waiting for _stdinGate, whose holder is stuck on a full pipe: the request
                // now skips itself once it gets in, so nothing of it can land. The capturer that
                // stopped reading is killed (the supervise loop restarts it); one-shot need not wait.
                current.KillClientOffThread();
                return false;
            }

            // in the lock: it may be writing, or have written, to request.Target
            if (send.IsCompleted)
                return await send;
            if (request.Target is not { } target)
                return await send; // no capturer to write to: it returns false at once
            KillOffThread(target);
            if (await Task.WhenAny(request.TargetEnded, Task.Delay(UnansweredKillTimeout)) == request.TargetEnded)
                return false; // that process is gone, and the supervisor reset its state
            Debug.WriteLine("Standby capturer did not exit after being killed; dropping the capture request");
            return true;
        }

        /// <summary>One shell-initiated capture request: whoever moves <see cref="Phase"/> off
        /// <see cref="Pending"/> first decides it. The sender, under _stdinGate, before it writes
        /// anything (<see cref="Sending"/>); <see cref="TryCaptureAsync"/>'s timeout otherwise
        /// (<see cref="Expired"/>), and then the request is never written.</summary>
        private sealed class CaptureRequest
        {
            public const int Pending = 0, Sending = 1, Expired = 2;
            public int Phase;
            /// <summary>The capturer it is written to, and when that one has ended; set before
            /// <see cref="Phase"/> becomes <see cref="Sending"/>.</summary>
            public HelperClient<CaptureEvent, CaptureCommand> Target;
            public Task TargetEnded = Task.CompletedTask;
        }

        private bool TrySendCapture(CaptureMode mode, Action returnFocus, CaptureRequest request)
        {
            var command = new CaptureCommand.Capture(mode switch
            {
                CaptureMode.Screen => IpcCaptureMode.Screen,
                CaptureMode.Window => IpcCaptureMode.Window,
                _ => IpcCaptureMode.Region,
            });
            lock (_stdinGate)
            {
                // published before the claim, which fences them for the timeout's reader
                request.Target = _client;
                request.TargetEnded = _clientEnded;
                if (Interlocked.CompareExchange(ref request.Phase, CaptureRequest.Sending, CaptureRequest.Pending)
                    != CaptureRequest.Pending)
                    return false; // expired while it waited for the lock: the caller moved on
                if (OverlayInProgress)
                    return true;
                if (State != CaptureState.Ready || !SendSettingsLocked())
                    return false;
                Volatile.Write(ref _overlayOpenedAtTicks, DateTime.UtcNow.Ticks);
                Volatile.Write(ref _returnFocus, returnFocus);
                Volatile.Write(ref _state, (int)CaptureState.Requested);
                if (SendLocked(command, grantForeground: true))
                    return true;
                Interlocked.Exchange(ref _returnFocus, null);
                Transition(CaptureState.Requested, CaptureState.Waiting);
            }
            return false;
        }

        /// <summary>
        /// Completes once the standby capturer can no longer start a screenshot on a gesture of
        /// its own: the snapshot without the gestures was sent and answered, or no capturer runs.
        /// The one-shot capturer waits for this after disarming it (<see cref="HotkeyManager.IsCapturerArmed"/>),
        /// then checks <see cref="IsOverlayOpen"/>: the capturer answers in order, so a screenshot it
        /// started before letting go has been announced by then, and has the screen.
        /// <para>A capturer that does not answer in time may still have a press of its own whose
        /// <c>session</c> is yet to come, so it is not taken at its word: unless its overlay is
        /// already announced, it is killed (the supervise loop restarts it, disarmed) and this
        /// completes once its exit has been seen. False when even that could not be confirmed: the
        /// caller must then not start a capture of its own, or two overlays could open.</para>
        /// </summary>
        public static async Task<bool> WhenHotkeysReleasedAsync()
        {
            if (Volatile.Read(ref _current) is not { } current)
                return true;
            if (await current.WhenHotkeysReleasedAsync(HotkeyReleaseTimeout))
                return true;
            // a screenshot it started is announced: the caller leaves the screen to it
            if (current.OverlayInProgress)
                return true;

            Debug.WriteLine("Standby capturer did not answer letting the screenshot gestures go; killing it");
            try
            {
                SentryConfig.CaptureHandled(
                    new TimeoutException("Standby capturer did not answer letting the screenshot gestures go; killed"),
                    "capture.standby-hotkeys-unanswered");
            }
            catch { }
            current.KillClientOffThread();
            if (await current.WhenHotkeysReleasedAsync(UnansweredKillTimeout))
                return true;
            Debug.WriteLine("Standby capturer did not exit after being killed; skipping the one-shot capture");
            return false;
        }

        /// <summary>Kills the running capturer off the caller's thread: <see cref="HelperClient{TEvent,TCommand}.Kill"/>
        /// closes stdin under the lock a write blocked on a full pipe holds, and a process that does
        /// not die leaves that write blocked. The supervise loop sees the exit and cleans up.</summary>
        private void KillClientOffThread() => KillOffThread(Volatile.Read(ref _client));

        private static void KillOffThread(HelperClient<CaptureEvent, CaptureCommand> client)
        {
            if (client == null)
                return;
            _ = Task.Run(() =>
            {
                try { client.Kill(); }
                catch { }
            });
        }

        private async Task<bool> WhenHotkeysReleasedAsync(TimeSpan timeout)
        {
            var released = WhenHotkeysReleased();
            return await Task.WhenAny(released, Task.Delay(timeout)) == released;
        }

        private Task WhenHotkeysReleased()
        {
            lock (_hotkeysGate)
            {
                if (HotkeysReleasedLocked)
                    return Task.CompletedTask;
                _hotkeysReleased ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                return _hotkeysReleased.Task;
            }
        }

        private bool HotkeysReleasedLocked =>
            Volatile.Read(ref _client) == null || (_sentHotkeys.Length == 0 && _hotkeyAnswersDue == 0);

        private void SignalHotkeysReleased()
        {
            lock (_hotkeysGate)
            {
                if (_hotkeysReleased != null && HotkeysReleasedLocked)
                {
                    _hotkeysReleased.TrySetResult();
                    _hotkeysReleased = null;
                }
            }
        }

        /// <summary>Posts the gestures the capturer reports held to the shell's hook, unless this
        /// supervisor was disposed by the time it runs: a newer one may already have reported
        /// its own process's, and <see cref="Dispose"/> cleared this one's.</summary>
        private void PostHeldByCapturer(IReadOnlyList<HotkeyGesture> held) => Dispatcher.UIThread.Post(() =>
        {
            if (!_stop.IsCancellationRequested)
                _hotkeys?.SetHeldByCapturer(held);
        });

        // Both raised on the UI thread: off it, so a write blocked on a full stdin pipe (or one
        // holding _stdinGate) cannot stall the UI. Runs may finish in any order: each rebuilds the
        // arguments from the current settings under the lock, so the last one sends the latest.
        private void OnSettingsChanged(object sender, System.ComponentModel.PropertyChangedEventArgs e) => _ = Task.Run(SendSettings);

        private void OnCapturerArmedChanged(object sender, EventArgs e) => _ = Task.Run(SendSettings);

        /// <summary>The standby command line for the current settings, with the screenshot gestures
        /// while the shell lets the capturer hold them (<see cref="HotkeyManager.IsCapturerArmed"/>).</summary>
        private IReadOnlyList<string> BuildArguments() =>
            CaptureArguments.BuildStandby(PathConstants.SessionData, SettingsRoot.Current,
                SettingsRoot.Current.General.LastSavePath, captureHotkeys: _hotkeys?.IsCapturerArmed == true);

        /// <summary>Backstop wrapper: nothing may escape the supervise loop silently — an
        /// unread stdout pipe would hang the child and lose captures with no one watching.</summary>
        private async Task RunAsync()
        {
            try
            {
                await SuperviseAsync();
            }
            catch (Exception ex)
            {
                try { SentryConfig.CaptureHandled(ex, "capture.standby-supervisor-crash"); }
                catch { }
                try { Volatile.Read(ref _client)?.Kill(); }
                catch { }
                Fallback("supervisor crashed: " + ex.Message);
            }
        }

        private async Task SuperviseAsync()
        {
            int failures = 0;
            while (!_stop.IsCancellationRequested)
            {
                string sessionDir = null;
                HelperClient<CaptureEvent, CaptureCommand> client = null;
                var clientEnded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var processExited = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                try
                {
                    if (!MacPermissions.HasScreenRecording)
                    {
                        // The one-shot path owns the whole permission conversation (prompt,
                        // dialog, retry per attempt); standby must not spawn a capturer that
                        // can only see a black desktop.
                        Fallback("screen recording permission not granted");
                        return;
                    }

                    var binary = HelperLocator.Find(HelperNames.Capture);
                    if (binary == null)
                    {
                        // one-shot shows its "binary missing" dialog on the next attempt
                        Fallback("capture binary not found");
                        return;
                    }

                    // The open stdin is the child's parent-lifetime lease: if FlickSnap.Ui terminates
                    // for any reason, EOF tells the standby event loop to exit.
                    // Not a tree kill: on Windows the browser an OCR search opens is this process's
                    // child when no browser was already running, and quitting FlickSnap, turning warm
                    // capture off or the hang watchdog must not close the user's browser (§7.4).
                    var arguments = BuildArguments();
                    client = await HelperClient<CaptureEvent, CaptureCommand>.StartAsync(HelperSpecs.Capture, binary,
                        arguments, new HelperStartOptions { KillEntireTree = false });
                    var startedUtc = DateTime.UtcNow;
                    lock (_stdinGate)
                    {
                        lock (_hotkeysGate)
                        {
                            // it answers its first snapshot too (read only after this)
                            _sentHotkeys = CaptureArguments.CaptureHotkeysOf(arguments);
                            _hotkeyAnswersDue = 1;
                        }
                        _client = client;
                        _clientEnded = clientEnded.Task;
                        _lastSettings = null;
                    }
                    // Dekker pair with Dispose (Cancel then Kill-via-_client): a Dispose that ran
                    // before the publish above saw null and killed nothing, so re-check here;
                    // otherwise this child leaks alive.
                    if (_stop.IsCancellationRequested)
                    {
                        client.Kill();
                        return;
                    }

                    _ = WatchOverlayHangAsync(client, processExited.Token);
                    await foreach (var ev in client.Events.ReadAllAsync())
                    {
                        switch (ev)
                        {
                            case CaptureEvent.Ready:
                                Transition(CaptureState.Waiting, CaptureState.Ready);
                                // off the reader: a write that blocks on a full stdin pipe must
                                // never stall the loop that drains the child's stdout
                                _ = Task.Run(SendSettings);
                                break;

                            case CaptureEvent.Session session:
                                sessionDir = session.Dir;
                                Volatile.Write(ref _overlayOpenedAtTicks, DateTime.UtcNow.Ticks);
                                Volatile.Write(ref _state, (int)CaptureState.Open);
                                IdleMonitor.NotifyCaptureActivity();
                                break;

                            case CaptureEvent.CaptureFinished finished:
                                sessionDir = null;
                                failures = 0;
                                var returnFocus = Interlocked.Exchange(ref _returnFocus, null);
                                Transition(CaptureState.Open, CaptureState.Waiting);
                                IdleMonitor.NotifyCaptureActivity();
                                var dir = finished.Dir;
                                Dispatcher.UIThread.Post(async () => await ScreenCapturePage.ProcessStandbySessionAsync(dir, returnFocus));
                                break;

                            case CaptureEvent.Hotkeys hotkeys:
                                // the screenshot gestures it now holds as system hotkeys; a press
                                // of one starts a capture there, reported as `session`
                                var held = hotkeys.Held.Select(HotkeyGesture.Parse).Where(g => g != null).ToList();
                                PostHeldByCapturer(held);
                                lock (_hotkeysGate)
                                {
                                    if (_hotkeyAnswersDue > 0)
                                        _hotkeyAnswersDue--;
                                }
                                SignalHotkeysReleased();
                                break;

                            case CaptureEvent.Error { Fatal: false } error:
                                Debug.WriteLine($"Standby capturer refused a request: {error.Code}: {error.Message}");
                                // Only a failed session creation rejects a pending capture.
                                // A settings rejection can arrive while a capture is requested.
                                if (error.Code == IpcErrorCodes.IoFailed && sessionDir == null)
                                {
                                    Interlocked.Exchange(ref _returnFocus, null);
                                    Transition(CaptureState.Requested, CaptureState.Waiting);
                                }
                                break;
                        }
                    }

                    var outcome = await client.Completion;
                    if (_stop.IsCancellationRequested)
                        return;

                    // A permission that went away, or a hook that could not come up at all, is
                    // not a crash and will not get better by restarting: one-shot mode owns that
                    // conversation from here.
                    if (outcome.Failure == HelperFailure.NoScreenPermission
                        || outcome.Error?.Code is IpcErrorCodes.Permission or IpcErrorCodes.InitFailed)
                    {
                        Fallback("standby capturer cannot run: " + outcome.Describe());
                        return;
                    }

                    // The standby process never exits on its own while the shell lives, so any
                    // exit here is a failure of some kind. Uptime does not forgive a watchdog
                    // kill: a capturer that hangs on every capture always runs "stably" past the
                    // threshold first, and forgiving it would trade permanent 30-minute hangs
                    // against ever reaching the fallback.
                    if (Interlocked.Exchange(ref _watchdogKilled, 0) == 0 && DateTime.UtcNow - startedUtc > StableUptime)
                        failures = 0;
                    failures++;

                    Debug.WriteLine($"Standby capturer ended: {outcome.Describe()}");
                    ReportCrash(outcome, failures, TryReadCaptureLog(sessionDir));
                }
                catch (OperationCanceledException) when (_stop.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    failures++;
                    Debug.WriteLine("Standby capturer failed: " + ex);
                    ex.Data["consecutive_failures"] = failures;
                    SentryConfig.CaptureHandled(ex, "capture.standby-supervisor");
                }
                finally
                {
                    processExited.Cancel();
                    lock (_stdinGate)
                    {
                        _client = null;
                        Volatile.Write(ref _state, (int)CaptureState.Waiting);
                        Interlocked.Exchange(ref _returnFocus, null);
                    }
                    SignalHotkeysReleased();
                    // its system hotkeys went with it: the shell's hook takes the gestures back
                    PostHeldByCapturer(null);
                    try
                    {
                        if (client != null)
                            await client.DisposeAsync();
                    }
                    finally
                    {
                        // its process is gone (Completion resolves only after the exit; a kill that
                        // did not take leaves it pending, and the waiter times out) and the state
                        // above is reset: a capture request that reached it cannot open anything now
                        if (client == null || client.Completion.IsCompleted)
                            clientEnded.TrySetResult();
                    }
                    // any session not announced as finished is a partial the shell owns
                    // deleting, on every exit path (crash, cancellation, escape)
                    if (sessionDir != null)
                        CaptureSessionDispatcher.DeleteSessionDir(sessionDir);
                }

                if (failures >= MaxConsecutiveFailures)
                {
                    Fallback($"{failures} consecutive standby failures");
                    return;
                }
                try
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(500 * failures), _stop.Token);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }

        /// <summary>The only self-heal for a hung-but-alive capturer: if the overlay has
        /// supposedly been open far longer than any real capture, kill the process — the
        /// normal crash handling then cleans up, restarts, or falls back. Without this, a
        /// wedged child swallows every tray click and blocks updates until app restart.
        /// Two consecutive expired samples protect against a sample that straddles captures.</summary>
        private async Task WatchOverlayHangAsync(HelperClient<CaptureEvent, CaptureCommand> client, CancellationToken token)
        {
            try
            {
                int expiredSamples = 0;
                while (!token.IsCancellationRequested)
                {
                    await Task.Delay(TimeSpan.FromMinutes(1), token);
                    var openedAt = new DateTime(Volatile.Read(ref _overlayOpenedAtTicks), DateTimeKind.Utc);
                    if (!OverlayInProgress || DateTime.UtcNow - openedAt < OverlayHangTimeout)
                    {
                        expiredSamples = 0;
                        continue;
                    }
                    if (++expiredSamples < 2)
                        continue;
                    Debug.WriteLine("Standby capturer overlay unresponsive; killing process");
                    // kill first: a hang must be broken even where telemetry itself throws
                    Interlocked.Exchange(ref _watchdogKilled, 1);
                    try { client.Kill(); }
                    catch { }
                    try
                    {
                        SentryConfig.CaptureHandled(
                            new TimeoutException($"Standby capturer overlay open for over {OverlayHangTimeout.TotalMinutes:0} minutes; killed"),
                            "capture.standby-overlay-hang");
                    }
                    catch { }
                    return;
                }
            }
            catch
            {
                // best-effort watchdog: cancellation (normal) or a disposed token source
                // racing process exit — either way the supervise loop owns cleanup
            }
        }

        /// <summary>Hands capture duty back to the shell's one-shot path, at most once.</summary>
        private void Fallback(string reason)
        {
            Debug.WriteLine("Standby capturer falling back to one-shot capture: " + reason);
            var callback = Interlocked.Exchange(ref _onFallback, null);
            try
            {
                callback?.Invoke();
            }
            catch (Exception ex)
            {
                Debug.WriteLine("Standby fallback callback failed: " + ex);
            }
        }

        private void SendSettings()
        {
            lock (_stdinGate)
            {
                if (State == CaptureState.Ready)
                    SendSettingsLocked();
            }
        }

        private bool SendSettingsLocked()
        {
            try
            {
                // Refresh under the same lock as capture so a hotkey can never
                // overtake settings changes made while the previous overlay was open.
                var args = BuildArguments();
                var fingerprint = JsonSerializer.Serialize(args);
                if (fingerprint == _lastSettings)
                    return true;
                // counted before the write: the answer can be read before the write returns
                var hotkeys = CaptureArguments.CaptureHotkeysOf(args);
                string previousHotkeys;
                lock (_hotkeysGate)
                {
                    previousHotkeys = _sentHotkeys;
                    _sentHotkeys = hotkeys;
                    _hotkeyAnswersDue++;
                }
                if (!SendLocked(new CaptureCommand.Settings(args)))
                {
                    lock (_hotkeysGate)
                    {
                        _sentHotkeys = previousHotkeys;
                        if (_hotkeyAnswersDue > 0)
                            _hotkeyAnswersDue--;
                    }
                    Transition(CaptureState.Ready, CaptureState.Waiting);
                    return false;
                }
                _lastSettings = fingerprint;
                return true;
            }
            catch (Exception ex)
            {
                Debug.WriteLine("Failed to send standby settings: " + ex);
                return false;
            }
        }

        private bool SendLocked(CaptureCommand command, bool grantForeground = false)
        {
            try
            {
                if (_client is not { } client)
                    return false;
                // The overlay needs keyboard focus immediately (Esc / shortcuts), and a
                // process poked from the background is denied SetForegroundWindow by the
                // foreground lock. Best-effort, exactly like the one-shot spawn: it works
                // because the user just clicked our tray/menu, so we hold the rights.
                if (grantForeground)
                    HelperProcess.GrantForeground(client.ProcessId);
                return client.Send(command);
            }
            catch (Exception ex)
            {
                Debug.WriteLine("Failed to write standby IPC: " + ex);
                return false;
            }
        }

        private static string TryReadCaptureLog(string sessionDir)
        {
            try
            {
                if (String.IsNullOrEmpty(sessionDir))
                    return null;
                var path = Path.Combine(sessionDir, "capture.log");
                return File.Exists(path) ? File.ReadAllText(path) : null;
            }
            catch { return null; }
        }

        private static void ReportCrash(HelperOutcome<CaptureEvent> outcome, int failures, string captureLog)
        {
            var crash = new InvalidOperationException(failures >= MaxConsecutiveFailures
                ? "Standby capturer disabled after consecutive crashes"
                : "Standby capturer exited unexpectedly");
            crash.Data["exit_code"] = outcome.ExitCode;
            crash.Data["failure"] = outcome.Failure.ToString();
            crash.Data["error_code"] = outcome.Error?.Code;
            crash.Data["consecutive_failures"] = failures;
            SentryConfig.AttachProcessLog(crash, ("error", outcome.Error?.Message), ("stderr", outcome.StderrTail),
                ("capture.log", captureLog));
            SentryConfig.CaptureHandled(crash, failures >= MaxConsecutiveFailures
                ? "capture.standby-consecutive-crashes"
                : "capture.standby-process-crash");
        }

        public void Dispose()
        {
            SettingsRoot.Current.Capture.PropertyChanged -= OnSettingsChanged;
            SettingsRoot.Current.General.PropertyChanged -= OnSettingsChanged;
            SettingsRoot.Current.Recording.PropertyChanged -= OnSettingsChanged;
            SettingsRoot.Current.Uploads.PropertyChanged -= OnSettingsChanged;
            SettingsRoot.Current.ShareRegion.PropertyChanged -= OnSettingsChanged;
            SettingsRoot.Current.Hotkeys.PropertyChanged -= OnSettingsChanged;
            if (_hotkeys != null)
                _hotkeys.CapturerArmedChanged -= OnCapturerArmedChanged;
            Interlocked.CompareExchange(ref _current, null, this);
            _onFallback = null;
            _stop.Cancel();
            // Its process's system hotkeys go with it. Cleared here, in order before anything a
            // newer supervisor reports; this one's own reports are dropped from now on.
            Dispatcher.UIThread.Post(() => _hotkeys?.SetHeldByCapturer(null));
            // Kill WITHOUT _stdinGate, and off the UI thread: a writer stuck in SendLocked on a
            // full pipe holds _stdinGate, and the client's own stdin lock, which Kill takes to
            // close stdin; if the process does not die, that write stays blocked. The runner
            // observes the kill/cancel and winds itself down (waiting for it here would stall the
            // UI thread during shutdown or a warm-setting toggle) and disposes the client in its
            // finally.
            KillClientOffThread();
        }
    }
}
