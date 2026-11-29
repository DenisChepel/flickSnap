//! Pure animation math for the OCR sweep and retract effects.
//!
//! Everything here is a pure function of an absolute time `t` (seconds since
//! the phase's shared anchor `Instant`) — the ONLY form that is both
//! frame-rate independent and consistent across render workers running at
//! different refresh rates. No function stores state, and every output is
//! clamped so a worker that wakes up late (or early, from timer skew) still
//! draws a sane frame.

/// Minimum time the scanning sweep stays visible.
pub const MIN_SCAN_SECS: f32 = 0.3;
/// One full sweep of the scanning band.
pub const SCAN_PERIOD_SECS: f32 = 1.2;
/// Duration of the selection's return to color after dismissing the result.
pub const RETRACT_DURATION_SECS: f32 = 0.18;
/// Duration of the entry dim ramp.
const DIM_RAMP_SECS: f32 = 0.28;
/// The region dim — ONE level for the whole mode. It ramps in when OCR is
/// pressed, HOLDS through the reveal, and fades out on exit. There is
/// deliberately no deeper "lifted" dim: an earlier build darkened a second
/// time as the text rendered, which read as the screenshot dimming twice
/// (owner call). Composed with the desaturation in desktop.wgsl,
/// this leaves the region at ~65% of its luma — darkened, never crushed.
pub const DIM_MAX: f32 = 0.35;

/// Width (σ) of the sweep band's gaussian falloff, in region-height units.
/// Defined here rather than inside the overlay so the travel overshoot
/// below and the falloff cannot drift apart — both are read by
/// `ui::components::ocr::show::sweep_strips`, which samples the band into
/// rows of vertex alpha.
pub const SWEEP_SIGMA: f32 = 0.10;

/// How far past the region's top/bottom edges the band CENTER travels, in
/// region-height units. At 3.5σ the gaussian is under 0.3% of peak —
/// visually nothing — so the band has fully exited the bottom when the
/// phase wraps and re-enters from above the top after it: back-to-back
/// passes loop with no visible jump. (The old band traveled exactly
/// [0, 1], which popped a half-band at every wrap.)
const SWEEP_OVERSHOOT: f32 = 3.5 * SWEEP_SIGMA;

/// Cubic ease-out, clamped to [0, 1] on both ends — deliberately no
/// overshoot, because lifted quads sample the desktop texture and any
/// overshoot would reveal pixels outside the line rect.
pub fn ease_out(t: f32) -> f32 {
    let t = t.clamp(0.0, 1.0);
    1.0 - (1.0 - t).powi(3)
}

/// Exit fade, 1 -> 0 over [`RETRACT_DURATION_SECS`]: the dim and
/// desaturation ride this back to color together while the (already
/// vanished) text is gone. Exactly 0 at the duration, which is when the
/// app thread flips Retracting -> Idle — a mismatch would pop the region
/// bright or leave it stuck dark.
pub fn retract_fade(t: f32) -> f32 {
    1.0 - ease_out(t / RETRACT_DURATION_SECS)
}

/// Source-region dim on OCR entry, ramping 0 -> DIM_MAX in step with the
/// desaturation (`render::desktop::grayscale_fade` runs on a near-equal
/// duration) so the two read as one darkening. It never goes deeper —
/// see [`DIM_MAX`].
pub fn dim_amount(t: f32) -> f32 {
    DIM_MAX * ease_out(t / DIM_RAMP_SECS)
}

/// Phase of the scanning sweep in [0, 1) — a plain fract so it never
/// accumulates error and stays finite no matter how long the scan runs.
pub fn scan_phase(t: f32) -> f32 {
    (t.max(0.0) / SCAN_PERIOD_SECS).fract()
}

/// Band center for a phase in [0, 1): sweeps TOP → BOTTOM of the region,
/// overshooting both edges by [`SWEEP_OVERSHOOT`] so the loop wrap happens
/// entirely off-screen (see the constant's comment).
pub fn sweep_band(phase: f32) -> f32 {
    -SWEEP_OVERSHOOT + phase.clamp(0.0, 1.0) * (1.0 + 2.0 * SWEEP_OVERSHOOT)
}

/// When the app thread may leave Scanning, given that the recognition
/// result arrived `t_ready` seconds into the phase.
///
/// A successful result waits for the end of the current sweep so the
/// result panel appears after the scanning band has left the region.
pub fn scan_release_secs(t_ready: f32, align_to_pass: bool) -> f32 {
    let floor = t_ready.max(MIN_SCAN_SECS);
    if !align_to_pass {
        return floor;
    }
    SCAN_PERIOD_SECS * (floor / SCAN_PERIOD_SECS).ceil()
}

#[cfg(test)]
mod tests {
    use super::*;

    /// The clamp is what protects render workers that wake before a line's
    /// reveal time (negative argument) or long after it finished.
    #[test]
    fn ease_out_endpoints_and_clamping() {
        assert_eq!(ease_out(0.0), 0.0);
        assert_eq!(ease_out(1.0), 1.0);
        assert_eq!(ease_out(-1.0), 0.0);
        assert_eq!(ease_out(5.0), 1.0);
    }

    /// A non-monotone ease would make lines jitter backwards mid-rise.
    #[test]
    fn ease_out_is_monotone() {
        let mut prev = ease_out(0.0);
        for step in 1..=100 {
            let v = ease_out(step as f32 / 100.0);
            assert!(v >= prev, "ease_out regressed at step {step}");
            prev = v;
        }
    }

    /// The exit fade starts fully applied, ends at exactly zero at the
    /// duration the app thread waits before flipping to Idle, and never
    /// climbs back up — the region must settle to color, once.
    #[test]
    fn retract_fade_reverses_to_zero_monotonically() {
        assert_eq!(retract_fade(0.0), 1.0);
        assert_eq!(retract_fade(RETRACT_DURATION_SECS), 0.0);
        assert_eq!(retract_fade(99.0), 0.0);
        let mut prev = retract_fade(0.0);
        for step in 1..=50 {
            let v = retract_fade(step as f32 * RETRACT_DURATION_SECS / 50.0);
            assert!(v <= prev, "fade climbed at step {step}");
            prev = v;
        }
    }

    /// fract-based phase: periodic, bounded, and still finite after long
    /// scans (a huge t through a naive accumulator would lose precision).
    #[test]
    fn scan_phase_periodic_and_finite() {
        let a = scan_phase(0.3);
        let b = scan_phase(0.3 + SCAN_PERIOD_SECS);
        assert!((a - b).abs() < 1e-4);
        for t in [0.0, 0.5, 123.4, 10_000.0] {
            let p = scan_phase(t);
            assert!(p.is_finite() && (0.0..1.0).contains(&p), "t={t} -> {p}");
        }
    }

    /// Dim tracks the reveal ramp and tops out at DIM_MAX.
    #[test]
    fn dim_ramps_to_max() {
        assert_eq!(dim_amount(0.0), 0.0);
        assert_eq!(dim_amount(DIM_RAMP_SECS), DIM_MAX);
        assert_eq!(dim_amount(99.0), DIM_MAX);
    }

    /// Direction pin: the band center must INCREASE with phase (v grows
    /// downward in quad space, so increasing = top → bottom), and must sit
    /// far enough off-screen at both ends of the pass that the wrap is
    /// invisible.
    #[test]
    fn sweep_band_travels_top_to_bottom_and_wraps_off_screen() {
        let mut prev = sweep_band(0.0);
        for step in 1..=100 {
            let v = sweep_band(step as f32 / 100.0);
            assert!(v > prev, "band reversed at step {step}");
            prev = v;
        }
        // Off-screen by >= 3σ at both endpoints: gaussian falloff there is
        // < e^{-4.5} ≈ 1.1% of an already-0.3-alpha band — sub-perceptual.
        assert!(sweep_band(0.0) <= -3.0 * SWEEP_SIGMA);
        assert!(sweep_band(1.0) >= 1.0 + 3.0 * SWEEP_SIGMA);
    }

    /// Seamlessness at the wrap, measured the way the fragment shader sees
    /// it: the band's intensity anywhere inside the region must be nothing
    /// on the last frame of a pass AND on the first frame of the next.
    #[test]
    fn sweep_band_is_invisible_at_the_wrap() {
        for v in [0.0f32, 0.5, 1.0] {
            for band in [sweep_band(0.0), sweep_band(1.0)] {
                let dv = v - band;
                let fall = (-(dv * dv) / (2.0 * SWEEP_SIGMA * SWEEP_SIGMA)).exp();
                assert!(fall < 0.012, "band {band} still visible at v={v}: {fall}");
            }
        }
    }

    /// Success release is wrap-aligned (a whole multiple of the period);
    /// failure release keeps only the flash floor.
    #[test]
    fn scan_release_aligns_success_to_the_pass_wrap() {
        // Warm result: held to the end of the first full pass.
        let r = scan_release_secs(0.03, true);
        assert_eq!(r, SCAN_PERIOD_SECS);
        // Slow result mid-second-pass: held to the end of that pass.
        let r = scan_release_secs(SCAN_PERIOD_SECS + 0.05, true);
        assert!((r - 2.0 * SCAN_PERIOD_SECS).abs() < 1e-4);
        // Wrap-aligned releases are always whole passes.
        for t in [0.0f32, 0.9, 1.3, 7.77] {
            let r = scan_release_secs(t, true);
            let passes = r / SCAN_PERIOD_SECS;
            assert!((passes - passes.round()).abs() < 1e-4, "t={t} -> {r}");
            assert!(r >= t);
        }
        // Failures: just the anti-flash floor.
        assert_eq!(scan_release_secs(0.01, false), MIN_SCAN_SECS);
        assert_eq!(scan_release_secs(0.7, false), 0.7);
    }
}
