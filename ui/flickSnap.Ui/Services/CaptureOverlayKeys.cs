using System.Text;
using FlickSnap.Config;

namespace FlickSnap.UI
{
    /// <summary>
    /// The keys the capture overlay (flicksnap_capture) takes for its magnifier toggle: a bare
    /// letter it does not already answer to. Hand-mirrored from the overlay's
    /// <c>settings::RESERVED_OVERLAY_KEYS</c> and its <c>--magnifier-keys</c> flag
    /// (CAPTURE_PROTOCOL.md); a Rust test pins that list to the overlay's own key handlers.
    /// </summary>
    internal static class CaptureOverlayKeys
    {
        /// <summary>The letters the overlay already uses: its strips' accelerators, the M and D
        /// toggles and the pre-capture F, A, T and Q.</summary>
        public const string Reserved = "abcdefhilmoqrstuv";

        /// <summary>The overlay's own default for <c>--magnifier-keys</c>.</summary>
        public const string DefaultMagnifierLetters = "x";

        /// <summary>The lowercase letter <paramref name="gesture"/> is, or null for anything with a
        /// modifier or a key that is not A-Z.</summary>
        public static char? LetterOf(HotkeyGesture gesture)
        {
            if (gesture == null || gesture.Modifiers != HotkeyModifiers.None
                || gesture.Key < HotkeyKey.A || gesture.Key > HotkeyKey.Z)
                return null;
            return (char)('a' + (gesture.Key - HotkeyKey.A));
        }

        /// <summary>Why <paramref name="gesture"/> cannot toggle the magnifier, or "" when it can.</summary>
        public static string MagnifierError(HotkeyGesture gesture)
        {
            if (LetterOf(gesture) is not { } letter)
                return "The capture overlay only takes a single letter key, without modifiers.";
            return Reserved.IndexOf(letter) >= 0
                ? "The capture overlay already uses this key."
                : "";
        }

        /// <summary>The usable letters of <paramref name="shortcuts"/>, in order and each once: what
        /// the shell passes as <c>--magnifier-keys</c> ("" when none is usable).</summary>
        public static string MagnifierLetters(GestureList shortcuts)
        {
            var letters = new StringBuilder();
            foreach (var gesture in shortcuts ?? SettingsHotkey.DefaultCaptureMagnifierShortcuts)
            {
                if (MagnifierError(gesture).Length == 0 && LetterOf(gesture) is { } letter
                    && letters.ToString().IndexOf(letter) < 0)
                    letters.Append(letter);
            }
            return letters.ToString();
        }
    }
}
