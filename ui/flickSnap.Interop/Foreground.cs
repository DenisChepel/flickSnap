namespace FlickSnap.Interop
{
    /// <summary>
    /// Hands this process's foreground rights to another process, so it may bring a window to the
    /// front once (<c>flicksnap_process_allow_foreground_windows</c>, the same call flicksnap_capture and
    /// the shell extension make), and tells whether a fullscreen app holds the foreground.
    /// </summary>
    /// <remarks>Windows only: there is no foreground lock to hand over elsewhere, so off Windows
    /// every member returns false. Best-effort on Windows too: the grant works only while this
    /// process still holds the rights, so callers make it while they are the foreground app, and a
    /// refusal is false rather than an exception.</remarks>
    public static unsafe class Foreground
    {
        /// <summary>Lets <paramref name="processId"/> take the foreground once. False when nothing
        /// happened, and always for a processId of zero or less: the export reads 0 as "any
        /// process", which is reachable only through <see cref="AllowAny"/>. Any thread.</summary>
        public static bool Allow(int processId) => processId > 0 && Grant((uint)processId);

        /// <summary>Lets whichever process comes forward next take the foreground once
        /// (<c>ASFW_ANY</c>), for when the process that will raise a window is not known by pid.
        /// Any thread.</summary>
        public static bool AllowAny() => Grant(0);

        /// <summary>
        /// Whether an app that sits above every desktop window holds the foreground: a fullscreen
        /// Store app or a Direct3D game in exclusive mode, by the shell's notification state
        /// (<c>flicksnap_process_fullscreen_app_in_front_windows</c>). A window of ours that was
        /// refused the foreground while this is true is behind that app, not merely unfocused: a
        /// fullscreen Store app sits above every desktop window, topmost ones included. False off
        /// Windows. Any thread.
        /// </summary>
        public static bool IsFullscreenAppInFront()
        {
            InteropLibrary.Require();
            byte inFront;
            int status = NativeMethods.flicksnap_process_fullscreen_app_in_front_windows(&inFront);
            if (status == (int)InteropStatus.Unsupported)
                return false;
            Native.Check(status, "flicksnap_process_fullscreen_app_in_front_windows");
            return inFront != 0;
        }

        private static bool Grant(uint processId)
        {
            InteropLibrary.Require();
            int status = NativeMethods.flicksnap_process_allow_foreground_windows(processId);
            if (status == (int)InteropStatus.Unsupported || status == (int)InteropStatus.Os)
                return false;
            Native.Check(status, "flicksnap_process_allow_foreground_windows");
            return true;
        }
    }
}
