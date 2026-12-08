using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using FlickSnap.Config;

namespace FlickSnap.UI
{
    /// <summary>Identifies one of the application's hotkey actions.</summary>
    public enum HotkeyId
    {
        FileUpload,
        ClipboardUpload,
        CaptureRegion,
        CaptureFullscreen,
        CaptureActive,
        StartStopRecording,
        ShareRegion,
        DrawOnScreen,
        DrawOnScreenshot,
        ColorWheel,
        NewImageEditor,
        NewVideoEditor,
        ZoomGrid,
        Eyedropper,
        CaptureMagnifier,
        ToggleDrawToolbar,
    }

    /// <summary>Where a hotkey action's gestures work: everywhere (registered with the OS), or
    /// only inside one of the app's own surfaces. Gestures are unique within a scope, never across
    /// them — the same letter may mean one thing while drawing and another in the capture overlay.</summary>
    public enum HotkeyScope
    {
        Global,
        /// <summary>Draw on Screen, while zoomed or drawing on a screenshot.</summary>
        DrawZoom,
        /// <summary>The capture overlay (flicksnap_capture), which takes bare letters only.</summary>
        CaptureOverlay,
    }

    /// <summary>
    /// One key combination of a <see cref="HotkeyEntry"/> and its own live registration status:
    /// an action's gestures register independently, so one can fail (taken by another app, a key
    /// the backend cannot hook) while the rest work. Kept for as long as the gesture stays in the
    /// action's list — re-registration (a feature switch, an owner change) updates this same
    /// object, so a bound view only needs to follow its PropertyChanged.
    /// </summary>
    public sealed class HotkeyShortcut : SimpleNotifyObject
    {
        public HotkeyGesture Gesture { get; }

        /// <summary>True while the gesture is actually hooked and will fire the action.</summary>
        public bool IsRegistered
        {
            get => _isRegistered;
            private set => Set(ref _isRegistered, value);
        }

        /// <summary>Why the gesture is not registered; empty when it is, or when nobody owns the
        /// action right now (no handler wired, or a status still to come from the capturer).</summary>
        public string Error
        {
            get => _error;
            private set => Set(ref _error, value);
        }

        internal event EventHandler StatusChanged;

        private IGlobalTriggerRegistration _registration;
        private bool _isRegistered;
        private string _error = "";

        internal HotkeyShortcut(HotkeyGesture gesture)
        {
            Gesture = gesture;
        }

        internal void SetStatus(bool isRegistered, string error)
        {
            error ??= "";
            if (IsRegistered == isRegistered && Error == error)
                return;

            IsRegistered = isRegistered;
            Error = error;
            StatusChanged?.Invoke(this, EventArgs.Empty);
        }

        internal void AttachRegistration(IGlobalTriggerRegistration registration)
        {
            _registration = registration;
            registration.StatusChanged += OnRegistrationStatusChanged;
            SetStatus(registration.IsRegistered, registration.Error);
        }

        internal void DetachRegistration()
        {
            if (_registration == null)
                return;

            _registration.StatusChanged -= OnRegistrationStatusChanged;
            _registration.Dispose();
            _registration = null;
        }

        private void OnRegistrationStatusChanged(object sender, EventArgs e)
        {
            if (ReferenceEquals(sender, _registration))
                SetStatus(_registration.IsRegistered, _registration.Error);
        }
    }

    /// <summary>
    /// Live view of one hotkey action for the editor UI: its persisted gestures (every change saves
    /// settings and re-registers immediately) and, per gesture, the current OS registration status.
    /// </summary>
    public sealed class HotkeyEntry : SimpleNotifyObject
    {
        public HotkeyId Id { get; }

        public HotkeyScope Scope => Id switch
        {
            HotkeyId.ZoomGrid or HotkeyId.Eyedropper => HotkeyScope.DrawZoom,
            HotkeyId.CaptureMagnifier => HotkeyScope.CaptureOverlay,
            _ => HotkeyScope.Global,
        };

        public bool IsLocal => Scope != HotkeyScope.Global;

        /// <summary>Name of the corresponding <see cref="SettingsHotkey"/> property.</summary>
        public string SettingsProperty { get; }

        /// <summary>
        /// The persisted gestures, in order. Setting them writes through to
        /// <see cref="SettingsHotkey"/>, saves the settings file and rebinds the OS registrations;
        /// a gesture another action holds is taken from it (see <see cref="AddGesture"/>).
        /// </summary>
        public GestureList Gestures
        {
            get => _manager.GetGestures(this);
            set => _manager.SetGestures(this, value);
        }

        /// <summary>One <see cref="HotkeyShortcut"/> per gesture, in the same order as
        /// <see cref="Gestures"/>. A new list (raising PropertyChanged) whenever the gestures change;
        /// status changes are raised by the shortcuts themselves.</summary>
        public IReadOnlyList<HotkeyShortcut> Shortcuts => _shortcuts;

        /// <summary>The first gesture that is actually registered — what the tray menu shows beside
        /// the action — or null when none is.</summary>
        public HotkeyGesture FirstRegisteredGesture => _shortcuts.FirstOrDefault(s => s.IsRegistered)?.Gesture;

        /// <summary>False while the action's feature is switched off (see
        /// <see cref="HotkeyManager.SetEnabled"/>): its gestures are kept but none is registered.</summary>
        public bool IsEnabled => _manager.IsEnabled(Id);

        /// <summary>Raised when the gestures or any of their statuses change.</summary>
        internal event EventHandler Changed;

        private readonly HotkeyManager _manager;
        internal readonly Func<SettingsHotkey, GestureList> Getter;
        internal readonly Action<SettingsHotkey, GestureList> Setter;
        private HotkeyShortcut[] _shortcuts = Array.Empty<HotkeyShortcut>();

        internal HotkeyEntry(HotkeyManager manager, HotkeyId id, string settingsProperty,
            Func<SettingsHotkey, GestureList> getter, Action<SettingsHotkey, GestureList> setter)
        {
            _manager = manager;
            Id = id;
            SettingsProperty = settingsProperty;
            Getter = getter;
            Setter = setter;
        }

        /// <summary>Appends <paramref name="gesture"/>, taking it from whichever other action held
        /// it (hidden, feature-switched rows included — it would otherwise collide the moment the
        /// feature came back). A no-op when this action already has it.</summary>
        public void AddGesture(HotkeyGesture gesture) => Gestures = Gestures.Add(gesture);

        /// <summary>Replaces the gesture at <paramref name="index"/> in place, taking the new one from
        /// any other action as <see cref="AddGesture"/> does. A no-op when this action already holds
        /// <paramref name="gesture"/> at any index; a null or <see cref="HotkeyKey.None"/>
        /// gesture removes the one at <paramref name="index"/>.</summary>
        public void ReplaceGesture(int index, HotkeyGesture gesture) => Gestures = Gestures.SetItem(index, gesture);

        public void RemoveGestureAt(int index) => Gestures = Gestures.RemoveAt(index);

        /// <summary>
        /// Brings <see cref="Shortcuts"/> in line with the persisted gestures, keeping the shortcut
        /// object (and so its status and any view bound to it) of every gesture still in the list.
        /// Removed gestures lose their OS registration here.
        /// </summary>
        internal void SyncShortcuts(GestureList gestures)
        {
            if (_shortcuts.Select(s => s.Gesture).SequenceEqual(gestures))
                return;

            var kept = new List<HotkeyShortcut>();
            foreach (var gesture in gestures)
            {
                var shortcut = _shortcuts.FirstOrDefault(s => Equals(s.Gesture, gesture));
                if (shortcut == null)
                {
                    shortcut = new HotkeyShortcut(gesture);
                    shortcut.StatusChanged += OnShortcutStatusChanged;
                }
                kept.Add(shortcut);
            }

            foreach (var removed in _shortcuts.Except(kept))
            {
                removed.StatusChanged -= OnShortcutStatusChanged;
                removed.DetachRegistration();
            }

            _shortcuts = kept.ToArray();
            OnPropertyChanged(nameof(Gestures));
            OnPropertyChanged(nameof(Shortcuts));
            OnPropertyChanged(nameof(FirstRegisteredGesture));
            Changed?.Invoke(this, EventArgs.Empty);
        }

        internal void RaiseEnabledChanged() => OnPropertyChanged(nameof(IsEnabled));

        private void OnShortcutStatusChanged(object sender, EventArgs e)
        {
            OnPropertyChanged(nameof(FirstRegisteredGesture));
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>
    /// Owns global hotkey registration, fully decoupled from the settings data classes: gestures
    /// are read from (and written to) <see cref="SettingsHotkey"/>, actions are wired explicitly
    /// at startup via <see cref="SetAction"/>, and live status is exposed per gesture through
    /// <see cref="HotkeyEntry.Shortcuts"/> for the editor UI.
    /// </summary>
    internal sealed class HotkeyManager : IDisposable
    {
        /// <summary>Assigned explicitly during application startup (like SettingsRoot.Current).</summary>
        public static HotkeyManager Current { get; set; }

        public IReadOnlyList<HotkeyEntry> Entries => _entries;

        /// <summary>The OS backend, for features that listen for a fixed key of their own rather
        /// than a user-configurable gesture (the video editor's media keys). Registrations made
        /// through it share the same hook, and like every hotkey stay silent while a gesture is
        /// being recorded.</summary>
        public IGlobalTriggerHost Host => _host;

        /// <summary>True while a gesture is being recorded (<see cref="StartRecording"/>).</summary>
        public bool IsRecording => _recording != null;

        /// <summary>Raised on the UI thread after <see cref="IsRecording"/> changes, both ways.</summary>
        public event EventHandler RecordingChanged;

        /// <summary>Raised whenever any action's gestures or any gesture's registration status
        /// change — the latter possibly long after the change that caused it (the hook failing to
        /// start or coming back). Raised on the thread that made the change,
        /// which is the UI thread in the app.</summary>
        public event EventHandler Changed;

        /// <summary>Raised on the UI thread when a hook that was down is back
        /// (<see cref="IGlobalTriggerHost.RecordingAvailable"/>): a view still showing why
        /// <see cref="StartRecording"/> failed should drop it.</summary>
        public event EventHandler RecordingAvailable;

        /// <summary>Whether some app holds macOS Secure Event Input (a focused password field),
        /// which hides every key from the hook, so a recording started now hears nothing until it
        /// ends. Read-only, never prompts; false off macOS. Replaced by tests.</summary>
        internal Func<bool> SecureInputProbe { get; set; } = FlickSnap.Interop.NativeKeyboard.SecureInputEnabled;

        private readonly IGlobalTriggerHost _host;
        private readonly SettingsHotkey _settings;
        private readonly Func<HotkeyGesture, bool> _isReserved;
        private readonly List<HotkeyEntry> _entries;
        private readonly Dictionary<HotkeyId, Action> _actions = new();
        private readonly HashSet<HotkeyId> _switchedOff = new();
        private HashSet<HotkeyGesture> _heldByCapturer = new();
        private volatile bool _capturerArmed = true;
        private RecordingSession _recording;
        private bool _disposed;

        public HotkeyManager(IGlobalTriggerHost host, SettingsHotkey settings)
            : this(host, settings, HotkeyGesture.IsSystemReserved)
        {
        }

        /// <summary>The manager as it runs on <paramref name="platform"/>, so each OS's reserved
        /// combinations can be tested on any one.</summary>
        internal HotkeyManager(IGlobalTriggerHost host, SettingsHotkey settings, OSPlatform platform)
            : this(host, settings, g => HotkeyGesture.IsSystemReserved(g, platform))
        {
        }

        private HotkeyManager(IGlobalTriggerHost host, SettingsHotkey settings, Func<HotkeyGesture, bool> isReserved)
        {
            _host = host ?? throw new ArgumentNullException(nameof(host));
            _settings = settings ?? throw new ArgumentNullException(nameof(settings));
            _isReserved = isReserved;
            _entries = new List<HotkeyEntry>
            {
                Entry(HotkeyId.FileUpload, nameof(SettingsHotkey.FileUploadShortcut), s => s.FileUploadShortcut, (s, g) => s.FileUploadShortcut = g),
                Entry(HotkeyId.ClipboardUpload, nameof(SettingsHotkey.ClipboardUploadShortcut), s => s.ClipboardUploadShortcut, (s, g) => s.ClipboardUploadShortcut = g),
                Entry(HotkeyId.CaptureRegion, nameof(SettingsHotkey.CaptureRegionShortcut), s => s.CaptureRegionShortcut, (s, g) => s.CaptureRegionShortcut = g),
                Entry(HotkeyId.CaptureFullscreen, nameof(SettingsHotkey.CaptureFullscreenShortcut), s => s.CaptureFullscreenShortcut, (s, g) => s.CaptureFullscreenShortcut = g),
                Entry(HotkeyId.CaptureActive, nameof(SettingsHotkey.CaptureActiveShortcut), s => s.CaptureActiveShortcut, (s, g) => s.CaptureActiveShortcut = g),
                Entry(HotkeyId.StartStopRecording, nameof(SettingsHotkey.StartStopRecordingShortcut), s => s.StartStopRecordingShortcut, (s, g) => s.StartStopRecordingShortcut = g),
                // ships with no default gesture (see SettingsHotkey), so this entry exists purely so
                // the settings page can offer one — Rebind leaves it unregistered until it has one.
                Entry(HotkeyId.ShareRegion, nameof(SettingsHotkey.ShareRegionShortcut), s => s.ShareRegionShortcut, (s, g) => s.ShareRegionShortcut = g),
                Entry(HotkeyId.DrawOnScreen, nameof(SettingsHotkey.DrawOnScreenShortcut), s => s.DrawOnScreenShortcut, (s, g) => s.DrawOnScreenShortcut = g),
                Entry(HotkeyId.DrawOnScreenshot, nameof(SettingsHotkey.DrawOnScreenshotShortcut), s => s.DrawOnScreenshotShortcut, (s, g) => s.DrawOnScreenshotShortcut = g),
                Entry(HotkeyId.ToggleDrawToolbar, nameof(SettingsHotkey.ToggleDrawToolbarShortcut), s => s.ToggleDrawToolbarShortcut, (s, g) => s.ToggleDrawToolbarShortcut = g),
                Entry(HotkeyId.ZoomGrid, nameof(SettingsHotkey.ZoomGridShortcut), s => s.ZoomGridShortcut, (s, g) => s.ZoomGridShortcut = g),
                Entry(HotkeyId.Eyedropper, nameof(SettingsHotkey.EyedropperShortcut), s => s.EyedropperShortcut, (s, g) => s.EyedropperShortcut = g),
                Entry(HotkeyId.CaptureMagnifier, nameof(SettingsHotkey.CaptureMagnifierShortcut), s => s.CaptureMagnifierShortcut, (s, g) => s.CaptureMagnifierShortcut = g),
                Entry(HotkeyId.ColorWheel, nameof(SettingsHotkey.ColorWheelShortcut), s => s.ColorWheelShortcut, (s, g) => s.ColorWheelShortcut = g),
                Entry(HotkeyId.NewImageEditor, nameof(SettingsHotkey.NewImageEditorShortcut), s => s.NewImageEditorShortcut, (s, g) => s.NewImageEditorShortcut = g),
                Entry(HotkeyId.NewVideoEditor, nameof(SettingsHotkey.NewVideoEditorShortcut), s => s.NewVideoEditorShortcut, (s, g) => s.NewVideoEditorShortcut = g),
            };

            foreach (var entry in _entries)
            {
                entry.SyncShortcuts(GetGestures(entry));
                if (entry.IsLocal)
                    Rebind(entry);
                entry.Changed += (_, _) =>
                {
                    if (!entry.IsLocal && !_disposed)
                        UpdateLocalShortcutStatus();
                    Changed?.Invoke(this, EventArgs.Empty);
                };
            }

            _host.RecordingAvailable += OnHostRecordingAvailable;

            HotkeyEntry Entry(HotkeyId id, string prop, Func<SettingsHotkey, GestureList> get, Action<SettingsHotkey, GestureList> set) =>
                new HotkeyEntry(this, id, prop, get, set);
        }

        private void OnHostRecordingAvailable(object sender, EventArgs e) => RecordingAvailable?.Invoke(this, EventArgs.Empty);

        /// <summary>Wires the action invoked when the hotkey fires, then (re)registers it. A null
        /// action unregisters it.</summary>
        public void SetAction(HotkeyId id, Action action)
        {
            _actions[id] = action;
            Rebind(GetEntry(id));
        }

        /// <summary>
        /// Feature switch for a hotkey: the upload hotkeys while uploads are off, the recording
        /// and video editor hotkeys while recording is off. A switched-off hotkey is unregistered —
        /// not merely inert — so its gestures are neither swallowed nor shown as active; the
        /// gestures themselves are kept, and come back when the feature does.
        /// </summary>
        public void SetEnabled(HotkeyId id, bool enabled)
        {
            var changed = enabled ? _switchedOff.Remove(id) : _switchedOff.Add(id);
            if (!changed)
                return;

            var entry = GetEntry(id);
            Rebind(entry);
            entry.RaiseEnabledChanged();
        }

        public bool IsEnabled(HotkeyId id) => !_switchedOff.Contains(id);

        /// <summary>The screenshot actions, whose gestures the standby capturer may hold as system
        /// hotkeys (<see cref="SetHeldByCapturer"/>).</summary>
        internal static bool IsCapturerHeld(HotkeyId id) =>
            id is HotkeyId.CaptureRegion or HotkeyId.CaptureFullscreen or HotkeyId.CaptureActive;

        /// <summary>
        /// Whether the standby capturer may hold the screenshot gestures and start a capture on a
        /// press by itself (Windows, CAPTURE_PROTOCOL.md §1.2). Not while a press must go through
        /// this process's own action instead: during Draw on Screen (the keyboard goes back to the
        /// drawing after the capture, and the eyedropper captures through the one-shot path) or a
        /// capture this process runs itself. Read from any thread; set on the UI thread.
        /// </summary>
        public bool IsCapturerArmed => _capturerArmed;

        /// <summary>Raised on the UI thread after <see cref="IsCapturerArmed"/> changes, so the
        /// capturer's settings follow.</summary>
        public event EventHandler CapturerArmedChanged;

        /// <summary>
        /// Sets <see cref="IsCapturerArmed"/>. Disarming takes the gestures back into this process's
        /// hook at once, before the capturer lets them go: while both have one, the hook swallows the
        /// press first, so no press falls between the two. Arming leaves them in the hook until the
        /// capturer reports them held.
        /// </summary>
        public void SetCapturerArmed(bool armed)
        {
            if (_capturerArmed == armed)
                return;

            _capturerArmed = armed;
            foreach (var entry in _entries.Where(e => IsCapturerHeld(e.Id)))
                Rebind(entry);
            CapturerArmedChanged?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>
        /// The screenshot gestures the standby capturer holds as system hotkeys right now (Windows,
        /// its <c>hotkeys</c> event; empty once it is gone). While it is armed, each is left out of
        /// this process's hook, whose suppression would keep the press from ever reaching the
        /// capturer, which starts the capture itself. The point is who receives the press: Windows
        /// lets only that process take the foreground, and the overlay must take it to come up over
        /// a fullscreen app (CAPTURE_PROTOCOL.md §1.2). A held gesture shows as registered.
        /// </summary>
        public void SetHeldByCapturer(IEnumerable<HotkeyGesture> held)
        {
            var next = new HashSet<HotkeyGesture>(held ?? Enumerable.Empty<HotkeyGesture>());
            if (next.SetEquals(_heldByCapturer))
                return;

            _heldByCapturer = next;
            foreach (var entry in _entries.Where(e => IsCapturerHeld(e.Id)))
                Rebind(entry);
        }

        public HotkeyEntry GetEntry(HotkeyId id) => _entries.First(e => e.Id == id);

        /// <summary>Finds the entry for a <see cref="SettingsHotkey"/> property name.</summary>
        public HotkeyEntry GetEntryForProperty(string settingsProperty) =>
            _entries.FirstOrDefault(e => e.SettingsProperty == settingsProperty);

        /// <summary>Re-registers every hotkey from the current settings gestures.</summary>
        public void Refresh()
        {
            foreach (var entry in _entries)
            {
                entry.SyncShortcuts(GetGestures(entry));
                Rebind(entry);
            }
        }

        /// <summary>
        /// Records one gesture through the hook (see <see cref="IGlobalTriggerHost.StartRecording"/>),
        /// one recording at a time. Null if recording is unavailable (<paramref name="error"/> says
        /// why) or another recording is active (<paramref name="error"/> is null). While it is
        /// active <see cref="IsRecording"/> is true and <see cref="RecordingChanged"/> has been
        /// raised; it ends — raising it again — when the gesture is recorded, the hook dies
        /// (<paramref name="failed"/>) or the handle is disposed, even if a callback or the host
        /// throws.
        /// </summary>
        public IDisposable StartRecording(Action<HotkeyModifiers> modifiersChanged, Action<HotkeyGesture> recorded,
            Action<string> failed, out string error)
        {
            if (modifiersChanged == null) throw new ArgumentNullException(nameof(modifiersChanged));
            if (recorded == null) throw new ArgumentNullException(nameof(recorded));
            if (failed == null) throw new ArgumentNullException(nameof(failed));

            error = null;
            if (_disposed || _recording != null)
                return null;

            var session = new RecordingSession(this, recorded, failed);
            var inner = _host.StartRecording(modifiersChanged, session.OnRecorded, session.OnFailed, out error);
            if (inner == null)
                return null;

            session.Inner = inner;
            _recording = session;
            RecordingChanged?.Invoke(this, EventArgs.Empty);
            return session;
        }

        private void EndRecording(RecordingSession session)
        {
            if (!ReferenceEquals(_recording, session))
                return;

            _recording = null;
            RecordingChanged?.Invoke(this, EventArgs.Empty);
        }

        internal GestureList GetGestures(HotkeyEntry entry) => entry.Getter(_settings);

        internal void SetGestures(HotkeyEntry entry, GestureList gestures)
        {
            gestures ??= GestureList.Empty;
            if (Equals(GetGestures(entry), gestures))
                return;

            // a gesture belongs to one action: whichever other hotkey held one of these loses it,
            // and is rebound first so this entry's registration can take the OS binding. Rows
            // hidden by a feature switch are included — their gesture would otherwise collide the
            // moment the feature comes back.
            foreach (var other in _entries)
            {
                if (other == entry || other.Scope != entry.Scope)
                    continue;

                var current = GetGestures(other);
                var remaining = current.Except(gestures);
                if (ReferenceEquals(remaining, current))
                    continue;

                other.Setter(_settings, remaining);
                other.SyncShortcuts(remaining);
                Rebind(other);
            }

            entry.Setter(_settings, gestures);

            // explicit-save policy: persisting the gesture is a UI-layer responsibility.
            if (SettingsRoot.Current != null)
                SettingsService.Save(SettingsRoot.Current);

            entry.SyncShortcuts(gestures);
            Rebind(entry);
        }

        private void Rebind(HotkeyEntry entry)
        {
            foreach (var shortcut in entry.Shortcuts)
                shortcut.DetachRegistration();

            if (_disposed)
                return;

            if (entry.IsLocal)
            {
                UpdateLocalShortcutStatus();
                return;
            }

            // a combination the OS needs for itself (Cmd+Q, Alt+Tab) is never bound, whoever owns
            // the action — not even one saved before the recorder refused it: it would be
            // swallowed in every app. It stays in the list, so the row shows it and can remove it.
            var bindable = new List<HotkeyShortcut>();
            foreach (var shortcut in entry.Shortcuts)
            {
                if (_isReserved(shortcut.Gesture))
                    shortcut.SetStatus(false, ReservedMessage);
                else
                    bindable.Add(shortcut);
            }

            if (!_actions.TryGetValue(entry.Id, out var action) || action == null)
            {
                // no action wired (yet): nothing to register, no status to show
                foreach (var shortcut in bindable)
                    shortcut.SetStatus(false, "");
                return;
            }

            if (_switchedOff.Contains(entry.Id))
            {
                foreach (var shortcut in bindable)
                    shortcut.SetStatus(false, "This feature is turned off in settings.");
                return;
            }

            foreach (var shortcut in bindable)
            {
                // held by the standby capturer as a system hotkey: hooking it here would swallow it
                if (IsCapturerHeld(entry.Id) && _capturerArmed && _heldByCapturer.Contains(shortcut.Gesture))
                    shortcut.SetStatus(true, "");
                else
                    shortcut.AttachRegistration(_host.RegisterTrigger(shortcut.Gesture, action));
            }
        }

        private void UpdateLocalShortcutStatus()
        {
            foreach (var entry in _entries.Where(e => e.IsLocal))
            {
                foreach (var shortcut in entry.Shortcuts)
                {
                    // the overlay is its own process with its own key handling: only a free bare
                    // letter reaches it, and nothing else on the system competes for one
                    if (entry.Scope == HotkeyScope.CaptureOverlay)
                    {
                        shortcut.SetStatus(false, CaptureOverlayKeys.MagnifierError(shortcut.Gesture));
                        continue;
                    }

                    var error = _isReserved(shortcut.Gesture) ? ReservedMessage
                        : !DrawOnScreen.DrawHotkeys.CanUseForLocalShortcut(shortcut.Gesture)
                            ? "This combination is already used by a drawing tool or command."
                            : _entries.Any(other => !other.IsLocal && other.Shortcuts.Any(global =>
                                global.IsRegistered && Equals(global.Gesture, shortcut.Gesture)))
                                ? "This combination is already active as a global shortcut."
                                : entry.Id == HotkeyId.Eyedropper && _settings.ZoomGridShortcut.Contains(shortcut.Gesture)
                                    ? "The pixel grid uses this combination while zoomed or drawing on a screenshot."
                                    : "";
                    shortcut.SetStatus(false, error);
                }
            }
        }

        private const string ReservedMessage =
            "This combination is reserved by the system, so it cannot be a global hotkey.";

        public void Dispose()
        {
            if (_disposed)
                return;

            _disposed = true;
            _host.RecordingAvailable -= OnHostRecordingAvailable;

            foreach (var shortcut in _entries.SelectMany(e => e.Shortcuts))
            {
                shortcut.DetachRegistration();
                shortcut.SetStatus(false, "");
            }

            _recording?.Dispose();
            (_host as IDisposable)?.Dispose();

            if (Current == this)
                Current = null;
        }

        /// <summary>The manager's side of one recording: ends <see cref="IsRecording"/> exactly
        /// once, whichever way the recording ends, in a finally so a throwing callback or host call
        /// cannot leave it stuck.</summary>
        private sealed class RecordingSession : IDisposable
        {
            private readonly HotkeyManager _manager;
            private readonly Action<HotkeyGesture> _recorded;
            private readonly Action<string> _failed;

            public IDisposable Inner { get; set; }

            public RecordingSession(HotkeyManager manager, Action<HotkeyGesture> recorded, Action<string> failed)
            {
                _manager = manager;
                _recorded = recorded;
                _failed = failed;
            }

            public void OnRecorded(HotkeyGesture gesture)
            {
                // the recording is over before the owner hears what it recorded
                try
                {
                    _manager.EndRecording(this);
                }
                finally
                {
                    _recorded(gesture);
                }
            }

            public void OnFailed(string error)
            {
                try
                {
                    _manager.EndRecording(this);
                }
                finally
                {
                    _failed(error);
                }
            }

            public void Dispose()
            {
                try
                {
                    Inner?.Dispose();
                }
                finally
                {
                    _manager.EndRecording(this);
                }
            }
        }
    }
}
