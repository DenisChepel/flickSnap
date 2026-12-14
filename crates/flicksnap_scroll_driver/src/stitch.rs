//! Frame registration and the composite image.
//!
//! The problem is deliberately narrower than general image registration:
//! consecutive frames photograph the same fixed screen region, the content
//! under it only ever moves up (we only scroll down), and the movement is a
//! pure vertical translation. What breaks the naive version of that model
//! is everything a live page does while "holding still": sticky headers and
//! footers that do not move with the content, sidebars pinned beside it, a
//! blinking caret, ClearType shimmer, a video playing in a corner, images
//! that are still loading. ShareX's stitcher — whose overall shape this
//! keeps — matches rows with exact `memcmp` and is defeated by a single
//! animated pixel; this one matches tolerantly and then verifies, so sparse
//! noise costs a little confidence instead of the whole match.
//!
//! Per offered frame, against the last *registered* frame:
//!
//! 1. **Live columns.** Only columns that changed between the two frames
//!    can say where the content went. A column that did not change is
//!    either blank, which is no evidence at any displacement, or pinned to
//!    the screen while the page scrolled past it: a fixed sidebar, a docked
//!    panel. The second kind is worse than useless, because at the true
//!    displacement its pixels disagree, and on a pair whose content is
//!    blank where the verifier looks that disagreement alone rejects a
//!    correct match (a fixed sidebar beside the gap between two rows of
//!    video thumbnails stopped every capture of one video site after three
//!    frames). So everything below runs on the columns between the side
//!    margins whose clipped mean difference across the pair reaches
//!    [`CHROME_MAD`]. A pair with no such column is the page not moving,
//!    and short-circuits to `dy == 0`, which is what the driver's end
//!    detection eats.
//! 2. **Row profiles.** Each row is reduced to its mean luma over the live
//!    columns (the side margins hold scrollbars and ragged edges — same
//!    exclusion rule as the driver's settle comparison). Coarse matching
//!    happens on these H-element vectors, never on full frames.
//! 3. **Sticky chrome.** Rows static across the pair (per-row mean absolute
//!    luma difference under [`CHROME_MAD`]) are walked off the top and the
//!    bottom, capped at a third of the frame each; the rows between them
//!    are the content band everything else operates on. The estimate is
//!    taken from the first pair that registers with movement and then
//!    frozen, because the composite's geometry is built on it: the seams
//!    are placed inside the band, so a band that moved mid-run would
//!    duplicate or skip the difference.
//! 4. **Coarse dy.** Normalized cross-correlation of the two profiles over
//!    every dy that leaves [`MIN_OVERLAP`] rows of overlap. Windows with
//!    degenerate variance (a blank page has a flat profile — there is
//!    nothing to correlate) are skipped rather than allowed to divide by
//!    almost-zero and vote nonsense.
//! 5. **Verification.** The global correlation maximum alone cannot be
//!    trusted: uniform text lines — articles, code, chat logs — make the
//!    profile near-periodic, so the curve peaks at every multiple of the
//!    line pitch, all within a whisker of each other, and capture noise
//!    decides which multiple comes out on top. What tells the multiples
//!    apart is exactly what a row mean averages away (a line number, a
//!    changed word), so raw pixels get the final say over a *field* of
//!    candidates: the top [`NCC_PEAKS_MAX`] local maxima reaching
//!    [`NCC_ACCEPT`] are each checked at their dy and its ±2 neighbors, by
//!    mean absolute luma difference over a [`VERIFY_STRIP`]-row strip of
//!    the overlap. Sparse noise raises this a little; a wrong dy raises it
//!    an order of magnitude. The best-agreeing candidate under
//!    [`VERIFY_MAD_MAX`] wins. The strip is laid on the most trustworthy
//!    rows of the overlap that can hold it. Best are rows the reference
//!    had not just revealed: rows a frame shows for the first time may
//!    still be loading or fading in, and differ in the next frame for
//!    reasons that have nothing to do with the displacement. Within those
//!    rows the strip sits in the middle, furthest from any chrome the walk
//!    under-counted, unless the middle is blank: a strip with nothing on
//!    it agrees equally at every dy, so it moves to the nearest window
//!    with [`VERIFY_DETAIL_MIN`] of detail.
//! 6. **Verification scan.** The walk over-reads on lined text — rows a
//!    line-pitch apart differ by a few glyphs, so it marches inward through
//!    real content from both ends — and once the frozen band is narrower
//!    than the scroll step, the correct dy is not even expressible inside
//!    it. Widening the band to the whole frame does not rescue it either:
//!    scored there the true alignment sits opposite real chrome on both
//!    edges, so its correlation collapses below hypotheses that are plainly
//!    wrong. Content that changed between the two captures (an image that
//!    finished loading) lowers the correlation of the true alignment as
//!    well, sometimes under [`NCC_ACCEPT`]. The strip does not care — it
//!    lands in settled content and reads ~0 at the true dy — so when the
//!    in-band sweep fails, every displacement is verified directly and the
//!    best-agreeing one wins. Same strip, same threshold, so this widens
//!    what is considered and never what is accepted.
//! 7. **Fallback.** A failed match is first tested against the cheaper
//!    hypothesis that the page never moved: scrolling decorrelates
//!    essentially every content row, while the usual verification-breaker
//!    on an unmoved page — a playing video, an animated ad — is a bounded
//!    band. If fewer than [`MOVED_FRACTION_MIN`] of the committed content
//!    band's rows changed, the result is `dy == 0` with the reference
//!    kept, which is what feeds the driver's end detection at the bottom
//!    of an animated page. Otherwise the content did move but the
//!    displacement could not be measured — most often a frame
//!    photographed mid-repaint — and the stitcher returns
//!    [`AppendResult::Hold`] rather than guess a step: a guess that
//!    overshoots the true displacement silently drops the difference
//!    from the composite, and no consumer of the image can detect the
//!    missing rows afterwards. Holding is lossless — the reference
//!    stays, so a later frame registers against it with the full
//!    accumulated displacement. Every seam in the composite is verified;
//!    the only degraded outcome is stopping short of the page bottom
//!    ([`Quality::Partial`]), never a plausible-looking wrong image.
//!
//! ## The composite
//!
//! **Seams.** Every row of the page is on screen in several frames, and it
//! is taken from the one that saw it nearest the middle of the content
//! band, which puts each seam halfway between two registered frames'
//! centers. Both edges of the viewport misbehave, and the middle is the
//! furthest from either. The bottom is where content has only just
//! arrived: a lazily loaded image is still a placeholder there, and a
//! scroll-triggered fade has barely begun. Both edges are also where
//! pinned elements sit that the full-width chrome walk does not catch, such
//! as a chat button in a corner or a cookie notice narrower than the page;
//! rows taken at an edge would carry one copy of such an element per step.
//! For the same reason a row is never taken from the frame that revealed
//! it when the next frame shows it inside its content band too.
//! Rows of the last registered frame below its seam stay pending until the
//! next frame registers or the run finishes, when they go in whole, chrome
//! footer included, so a real page bottom (which often *is* the "footer")
//! appears exactly once. Frame 0 contributes from its first row: its header
//! rows are real content, seen once, at the top. A frame verified as not
//! having moved replaces the pending one: the same position seen later,
//! with whatever was still loading given longer to arrive.
//!
//! **Fixed columns.** A sidebar pinned to the screen spans the whole height
//! of every frame, so no row band can describe it and every seam would
//! carry a slice of it. Each registered pair therefore votes per column,
//! across the full width: pixels that changed in place say the column
//! scrolls, pixels that disagree at the measured displacement say it stayed
//! put. At finish, the columns from either edge up to the last one that
//! clearly stayed put are drawn the way a browser's full-page screenshot
//! draws a fixed element: as it was on the first screen, and below that in
//! the column's own background: its most common color on that screen, if
//! that color covers most of it. A column with no such color (a gradient,
//! a picture) carries on as its last row on the first screen left it, since
//! any one color picked for it would differ from its neighbors' and stripe
//! the sidebar. The walk from the edge passes columns that have not committed either way
//! (blank ones, a scrollbar, an animation) and stops at the first that
//! clearly scrolls. A pinned element that covers only part of a column's
//! height, or one that becomes pinned partway down the page (CSS
//! `position: sticky`), is outside this model.
//!
//! Negative dy is not even hypothesized: we never scroll up, and elastic
//! bounce is absorbed by the driver's settle loop.
//!
//! Cost per append: one pass over the pair for the live columns, profiles
//! and detail, one chrome walk (all O(W·H) over bytes), an O(H²) f32
//! correlation sweep on the profiles, and five 48-row strips per coarse
//! peak tried — one peak on the typical page, at most [`NCC_PEAKS_MAX`] —
//! a few milliseconds for a 2000 px frame, and never a full-frame 2-D
//! correlation. A registered step adds one O(W·H) column vote. The
//! verification scan is the one exception, one strip per candidate
//! displacement — tens of milliseconds, paid only on a pair the in-band
//! sweep has already failed.

use std::ops::Range;

use crate::frame::Frame;

/// Minimum rows of overlap a dy hypothesis must leave between the two
/// frames. Below this the correlation has too little evidence to mean
/// anything, so the search space is `0 ..= content_len - MIN_OVERLAP`.
const MIN_OVERLAP: usize = 32;

/// Coarse gate: the best profile correlation must reach this before the
/// strip verification is consulted at all. An aligned pair scores close to
/// 1.0 even through noise; an unrelated pair hovers near 0.
const NCC_ACCEPT: f64 = 0.85;

/// Local maxima of the correlation curve offered to strip verification,
/// strongest first. One would do for aperiodic content, where the true dy
/// is the clear global maximum. But a page of uniform text lines has a
/// near-periodic profile: the curve peaks at every multiple of the line
/// pitch, all within a whisker of each other, and whichever noise the two
/// captures picked up decides which multiple ranks first. Only the strip —
/// raw pixels, where the lines actually differ — can tell the multiples
/// apart, so it must be shown every plausible peak, not just the winner.
/// Eight covers several pitch multiples either side of the true step; the
/// cost cap is eight five-strip verifications on a pair whose every peak
/// fails.
const NCC_PEAKS_MAX: usize = 8;

/// Rows in the raw-pixel verification strip.
const VERIFY_STRIP: usize = 48;

/// Mean absolute luma difference (0–255 scale) the verification strip may
/// show before the candidate is rejected. Carets, ClearType shimmer and a
/// percent of salt noise land around 1–2; a misregistration by even one row
/// of text lands around 10.
const VERIFY_MAD_MAX: f32 = 6.0;

/// Mean luma difference between vertically adjacent rows (over the live
/// columns) a verification strip needs before it is trusted to tell a
/// displacement from its neighbors. Misaligning a strip by one row costs
/// about this much MAD, so below the 1–2 that capture noise adds (see
/// [`VERIFY_MAD_MAX`]) the candidates around the true dy are
/// indistinguishable, and on a blank strip they tie exactly.
const VERIFY_DETAIL_MIN: f32 = 3.0;

/// Per-row mean absolute luma difference below which a row counts as static
/// during sticky-chrome detection. Loose enough that sparse noise does not
/// break a genuinely static row, tight enough that scrolled content —
/// which decorrelates whole rows — always registers as moving. The same
/// yardstick, per column, decides which columns are live.
const CHROME_MAD: f32 = 2.0;

/// Winsorization cap for the chrome walk's per-pixel differences. A static
/// chrome row with a few salted pixels on it has *sparse, huge* differences
/// — one random pixel against dark chrome is a ~145-level outlier, and a
/// handful of those pushes an honest row past [`CHROME_MAD`], which
/// un-detects the footer and leaves its rows to poison the correlation
/// window. Clipping each pixel's contribution keeps sparse outliers sparse
/// while a genuinely scrolled row — where *every* pixel moves — still
/// clears the threshold several times over. The verification strip stays
/// unclipped: there, large differences are exactly the evidence of a wrong
/// dy that the check exists to find.
const CHROME_CLIP: i32 = 24;

/// Profile variance (per element) below which a correlation window is
/// treated as blank and skipped. A flat profile correlates equally well at
/// every offset, which is to say not at all.
const VAR_EPS: f64 = 1e-3;

/// Fraction of the committed content band's rows that must have changed
/// before a failed registration may be blamed on scrolling (and become a
/// hold). Below it, the change is a bounded animated band on an otherwise
/// unmoved page and the honest answer is `dy == 0` — real scrolling
/// decorrelates essentially every row, so it clears this threshold several
/// times over.
const MOVED_FRACTION_MIN: f32 = 0.30;

/// Luma difference at which a pixel casts a vote on whether its column
/// scrolled. The boundary [`CHROME_CLIP`] draws between shimmer and real
/// change, for the same reason.
const COLUMN_VOTE_DIFF: i32 = CHROME_CLIP;

/// Votes a column needs, over the whole run, before it is classified at
/// all. Fewer means the column is close to blank, and it does not matter
/// how a blank column is drawn.
const COLUMN_VOTES_MIN: u32 = 16;

/// How many times one hypothesis's votes must outnumber the other's for
/// the column to count as decided. Capture noise votes evenly for both;
/// a pinned sidebar votes for staying put on every textured row and
/// against it on none.
const COLUMN_VOTE_MARGIN: u32 = 8;

/// What happened when a frame was offered to the stitcher.
pub enum AppendResult {
    /// Registered: `dy` rows of new content were added to the composite.
    /// `dy == 0` means the page did not move — the frame is the previous
    /// one again, modulo noise.
    Appended { dy: u32 },
    /// Could not register this frame against the reference, but the run is
    /// still healthy: the reference is kept, so a later frame — most
    /// simply a re-capture of the unmoved page once a mid-repaint artifact
    /// has cleared — registers against it with the full accumulated
    /// displacement. A held frame costs time, never content.
    Hold,
    /// Registration has failed in a way that will not recover. Whatever has
    /// been composited so far is still good and must still be written —
    /// captured content is never discarded.
    Failed,
}

/// How much to trust the finished composite. Every seam in it is verified
/// either way; the only question is whether the run covered everything
/// that was on screen.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Quality {
    /// Every seam was verified and no frame was left unresolved.
    Exact,
    /// The run ended on unresolved holds; the composite stops short of
    /// what was on screen.
    Partial,
}

/// The finished image: RGBA (the order `image` wants for a PNG), top-down,
/// `width * height * 4` bytes.
pub struct Composite {
    pub rgba: Vec<u8>,
    pub width: u32,
    pub height: u32,
    pub quality: Quality,
}

pub struct Stitcher {
    width: u32,
    /// Height of every incoming frame — the viewport. Fixed for the run.
    frame_h: u32,
    /// Column range `[c0, c1)` matching may use: the side margins are
    /// excluded exactly as in the driver's settle comparison, and for the
    /// same reason — that is where scrollbars live. Each pair narrows it
    /// further to its live columns.
    c0: usize,
    c1: usize,
    /// The first frame, kept until [`Stitcher::finish`]: fixed columns are
    /// drawn as it shows them, and which columns are fixed is only known
    /// once the whole run has voted.
    frame0: Frame,
    /// The last *registered* frame. Registration is always against this —
    /// held frames deliberately do not replace it — and its rows from
    /// [`Stitcher::pending_from`] down are not in the composite yet.
    reference: Frame,
    /// First row of `reference` the composite does not have yet.
    pending_from: u32,
    /// Rows at the bottom of the reference's content band that it was the
    /// first frame to show: the last registered `dy`, or zero once a later
    /// look at the same position has replaced it.
    fresh: u32,
    /// Full-width rows already placed, top-down.
    committed: Vec<u8>,
    committed_rows: u32,
    /// Session sticky-chrome estimate, each side capped at a third of the
    /// frame. Taken once — from the first pair that registers with
    /// movement, since a static-but-animated pair would "detect" its
    /// animation boundary as chrome — and then frozen for the rest of the
    /// run.
    ///
    /// Frozen because the composite's geometry is built on it: the seams
    /// are placed inside the content band, so a band that moved mid-run
    /// would duplicate or skip rows at the seam. Re-estimating per pair is
    /// only safe for *matching*, never for placing seams.
    header: u32,
    footer: u32,
    /// Whether [`Stitcher::header`]/[`Stitcher::footer`] are the frozen
    /// session estimate rather than the initial zeros.
    chrome_locked: bool,
    /// Per column across the full width, the run's evidence on whether it
    /// scrolls with the page (see the module docs).
    column_votes: Vec<ColumnVotes>,
    /// Holds not yet resolved by a later verified registration. Any
    /// verified result resolves them — `dy > 0` folds the held frames'
    /// displacement into a measured seam, and a verified `dy == 0` proves
    /// the screen still matches the reference, so the held frames showed
    /// nothing the composite lacks. Nonzero at finish means content on
    /// screen never made it into the composite.
    consecutive_holds: u32,
    frames: u32,
}

/// What the pair analysis concluded about one offered frame.
enum Verdict {
    /// Verified at the reference's position: the page did not move.
    Unmoved,
    /// Not verified, but too little changed for the page to have scrolled
    /// (see [`MOVED_FRACTION_MIN`]).
    Still,
    /// Verified at displacement `dy > 0`, measured inside this chrome band.
    Scrolled { dy: u32, header: u32, footer: u32 },
    /// The content moved, by an amount that could not be verified. The
    /// numbers are for the log line.
    Unregistered {
        header: u32,
        footer: u32,
        pair_header: u32,
        pair_footer: u32,
    },
}

impl Stitcher {
    /// Start a composite from the first frame, captured before any
    /// scrolling. It is the only frame whose header rows are real content
    /// rather than chrome repeated at a seam, so the composite starts with
    /// all of it.
    pub fn new(frame0: Frame) -> Self {
        let side = side_ignore(frame0.width);
        let (c0, c1) = band(frame0.width, side);
        Self {
            width: frame0.width,
            frame_h: frame0.height,
            c0,
            c1,
            column_votes: vec![ColumnVotes::default(); frame0.width as usize],
            frame0: frame0.clone(),
            reference: frame0,
            pending_from: 0,
            fresh: 0,
            committed: Vec::new(),
            committed_rows: 0,
            header: 0,
            footer: 0,
            chrome_locked: false,
            consecutive_holds: 0,
            frames: 1,
        }
    }

    /// Offer the frame captured after one scroll step.
    pub fn append(&mut self, frame: Frame) -> AppendResult {
        if frame.width != self.width || frame.height != self.frame_h {
            // The region is fixed for the whole run, so this can only mean
            // the capture came back malformed.
            error!(
                "frame is {}x{} but the composite is {}x{}",
                frame.width, frame.height, self.width, self.frame_h
            );
            return AppendResult::Failed;
        }

        match self.judge(&frame) {
            Verdict::Unmoved => {
                // The content is where the reference shows it, so the newer
                // frame is the same picture taken later. Whatever was still
                // loading or fading in has had longer, and the reference's
                // pending rows are what the composite will be given. The
                // same holds for the first screen, until something moves.
                if self.frames == 1 {
                    self.frame0 = frame.clone();
                }
                self.reference = frame;
                self.fresh = 0;
                self.consecutive_holds = 0;
                AppendResult::Appended {
                    dy: 0,
                }
            }
            Verdict::Still => {
                // Unverified, so the frame is not trusted as a picture of
                // the same position; it only reports that nothing scrolled.
                // Zero keeps the reference and feeds the driver's end
                // detection, which is what lets a page with a video at the
                // bottom finish instead of appending the same screenful
                // until a hard cap.
                info!(
                    "registration failed but under {:.0}% of the content band moved; reporting no movement",
                    MOVED_FRACTION_MIN * 100.0
                );
                self.consecutive_holds = 0;
                AppendResult::Appended {
                    dy: 0,
                }
            }
            Verdict::Scrolled {
                dy,
                header,
                footer,
            } => {
                // A scrolled pair: its chrome observation is trustworthy, so
                // commit it, and place the seam with the same band the match
                // was computed against — mixing estimates would shear the
                // seam by their difference.
                self.header = header;
                self.footer = footer;
                self.chrome_locked = true;
                vote_columns(&mut self.column_votes, &self.reference, &frame, header, footer, dy);
                let seam = self.seam(dy);
                self.commit_reference_rows(seam);
                self.pending_from = seam - dy;
                self.reference = frame;
                self.fresh = dy;
                self.frames += 1;
                self.consecutive_holds = 0;
                AppendResult::Appended {
                    dy,
                }
            }
            Verdict::Unregistered {
                header,
                footer,
                pair_header,
                pair_footer,
            } => {
                // The content moved but the displacement could not be
                // measured — most often a frame photographed mid-repaint.
                // A guessed step that overshoots the true one silently
                // drops the difference from the composite, so hold
                // instead: the reference stays, and a later frame (a
                // clean look at the same position, or the next scroll)
                // registers against it with the full displacement.
                self.consecutive_holds += 1;
                // The chrome numbers make this line answer "why did my
                // capture stop early" from the log alone: a runaway walk
                // shows up as a pair walk of hundreds of rows.
                warn!(
                    "frame after {} registered frames failed verification (hold #{}; chrome band {header}+{footer}, pair walked {pair_header}+{pair_footer})",
                    self.frames, self.consecutive_holds
                );
                AppendResult::Hold
            }
        }
    }

    /// Frames that made it into the composite, first one included. Read by
    /// the status/done events and the frame cap.
    pub fn frames(&self) -> u32 {
        self.frames
    }

    /// Composite height in pixels so far, pending rows included. Read by the
    /// status/done events and the height cap.
    pub fn height(&self) -> u32 {
        self.committed_rows + self.frame_h - self.pending_from
    }

    pub fn finish(self) -> Composite {
        let height = self.height();
        let stride = self.reference.stride();
        // Everything placed, then the pending rest of the last registered
        // frame — its footer band included, so a real page bottom shows
        // once.
        let mut bgra = self.committed;
        bgra.extend_from_slice(&self.reference.bgra[self.pending_from as usize * stride..]);

        if let Some(bands) = fixed_bands(&self.column_votes) {
            info!(
                "fixed columns: {}px on the left, {}px on the right",
                bands.left,
                self.width as usize - bands.right
            );
            paint_fixed_columns(&mut bgra, height as usize, &self.frame0, self.header, self.footer, &bands);
        }

        let quality = if self.consecutive_holds > 0 {
            Quality::Partial
        } else {
            Quality::Exact
        };

        Composite {
            rgba: bgra_to_rgba(bgra),
            width: self.width,
            height,
            quality,
        }
    }

    /// Run the pair analysis (module docs, steps 1–7) for one offered frame.
    fn judge(&self, frame: &Frame) -> Verdict {
        let Some(pair) = Pair::new(&self.reference, frame, self.c0, self.c1, self.fresh as usize) else {
            // Not one column changed: the page did not move.
            return Verdict::Unmoved;
        };
        let (pair_header, pair_footer) = pair.chrome();
        // Once frozen the session estimate governs, and this pair's own
        // observation is discarded: chrome belongs to the page, and the
        // seam geometry may not move under the composite.
        let cap = self.frame_h / 3;
        let (header, footer) = if self.chrome_locked {
            (self.header, self.footer)
        } else {
            (pair_header.min(cap), pair_footer.min(cap))
        };

        match pair.register(header, footer) {
            // Verified "did not move" — some rows changed (an animation, a
            // caret) but the content is where it was. An unmoved pair must
            // not commit chrome, or an animation boundary would masquerade
            // as a header.
            Some(0) => Verdict::Unmoved,
            Some(dy) => Verdict::Scrolled {
                dy,
                header,
                footer,
            },
            // A failed registration has two very different causes with the
            // same symptom: the content scrolled but could not be verified,
            // or it never moved and something animated (a video, a GIF ad)
            // broke the verification. What separates them is how much of
            // the frame changed — scrolling decorrelates essentially every
            // content row, an animation touches a bounded band — so test
            // the did-not-move hypothesis first.
            None if pair.moved_fraction(self.header, self.footer) < MOVED_FRACTION_MIN => Verdict::Still,
            None => Verdict::Unregistered {
                header,
                footer,
                pair_header,
                pair_footer,
            },
        }
    }

    /// Where the composite switches from the reference to the frame just
    /// registered `dy` below it, in the reference's rows: halfway between
    /// the two frames' band centers, so every row comes from the frame that
    /// saw it nearer the middle (module docs, "Seams"), and no lower than
    /// the rows the reference was the first to show.
    ///
    /// Never above `header + dy`, the first row the new frame shows below
    /// its own header: the rest of the page must come out of the new
    /// frame's content band, not from under its chrome. Never below the
    /// reference's band either. On a step wider than the band the two
    /// bounds cross and the band bound wins, so the new frame supplies rows
    /// above its own header — the frozen band was over-read in that case,
    /// and those rows are content.
    fn seam(&self, dy: u32) -> u32 {
        let top = self.header;
        let bottom = self.frame_h - self.footer;
        let seam = ((top + bottom) / 2 + dy / 2)
            .min(bottom.saturating_sub(self.fresh))
            .max(top + dy)
            .min(bottom);
        // Each pending start is a seam moved up by its step, so it sits at or
        // above both the band's center and the reference's fresh rows: the
        // seam never cuts above what is already placed.
        debug_assert!(self.pending_from <= seam, "seam {seam} above pending row {}", self.pending_from);
        seam
    }

    /// Place the reference's pending rows down to `seam` (exclusive).
    fn commit_reference_rows(&mut self, seam: u32) {
        let stride = self.reference.stride();
        self.committed
            .extend_from_slice(&self.reference.bgra[self.pending_from as usize * stride..seam as usize * stride]);
        self.committed_rows += seam - self.pending_from;
    }
}

/// One (reference, frame) pair, reduced to what registration looks at: the
/// columns that changed between the two, and each frame's rows measured
/// over those columns alone.
struct Pair<'a> {
    reference: &'a Frame,
    cur: &'a Frame,
    /// Live columns, as `[start, end)` runs, ascending.
    cols: Vec<(usize, usize)>,
    /// [`Stitcher::fresh`]: rows at the bottom of the reference's content
    /// band that the verification strip avoids when it can.
    fresh: usize,
    ref_profile: Vec<f32>,
    cur_profile: Vec<f32>,
    /// Prefix sums of `cur`'s vertical detail: entry `y` is the sum, over
    /// rows `0..y`, of each row's mean difference from the row below it.
    detail: Vec<f64>,
}

impl<'a> Pair<'a> {
    /// `None` when not one column in `[c0, c1)` changed: the pair is the
    /// same picture, within tolerance.
    fn new(reference: &'a Frame, cur: &'a Frame, c0: usize, c1: usize, fresh: usize) -> Option<Self> {
        let cols = live_columns(reference, cur, c0, c1);
        if cols.is_empty() {
            return None;
        }
        Some(Self {
            ref_profile: profile(reference, &cols),
            cur_profile: profile(cur, &cols),
            detail: detail_prefix(cur, &cols),
            reference,
            cur,
            cols,
            fresh,
        })
    }

    fn height(&self) -> usize {
        self.cur.height as usize
    }

    fn row_mad(&self, y_ref: usize, y_cur: usize, clip: i32) -> f32 {
        row_mad(self.reference, y_ref, self.cur, y_cur, &self.cols, clip)
    }

    /// Walk static rows off the top and bottom of the pair. Live columns
    /// changed somewhere by construction, so some row is always moving and
    /// the walk always stops inside the frame.
    fn chrome(&self) -> (u32, u32) {
        let h = self.height();
        let is_static = |y: usize| self.row_mad(y, y, CHROME_CLIP) < CHROME_MAD;
        let mut header = 0;
        while header < h && is_static(header) {
            header += 1;
        }
        let mut footer = 0;
        while footer < h - header && is_static(h - 1 - footer) {
            footer += 1;
        }
        (header as u32, footer as u32)
    }

    /// Fraction of the committed content band's rows that changed in place
    /// (clipped row MAD at or above [`CHROME_MAD`], same yardstick as the
    /// chrome walk). The *committed* chrome bounds the band, not this
    /// pair's walk: on an unmoved pair the walk runs through the static
    /// content and stops at the animation, which would shrink the band to
    /// little but the animated rows and read as movement everywhere. The
    /// committed header and footer are each capped at a third of the
    /// frame, so the band is never empty.
    fn moved_fraction(&self, header: u32, footer: u32) -> f32 {
        let top = header as usize;
        let bottom = self.height() - footer as usize;
        let moved = (top..bottom)
            .filter(|&y| self.row_mad(y, y, CHROME_CLIP) >= CHROME_MAD)
            .count();
        moved as f32 / (bottom - top) as f32
    }

    /// Coarse profile correlation, then raw-strip verification of the
    /// surviving peaks. `None` means no candidate survived — the caller
    /// drops to the fallback.
    fn register(&self, header: u32, footer: u32) -> Option<u32> {
        let (header, footer) = (header as usize, footer as usize);
        if let Some(dy) = self.register_in_band(header, footer) {
            return Some(dy);
        }
        // The chrome estimate is a heuristic and lined text defeats it: rows
        // one line-pitch apart differ by a few glyphs, so the static-row walk
        // marches inward from both ends through ordinary content. That shrinks
        // the searchable band, and with it the largest displacement the sweep
        // can express — a scroll step wider than the band has no correct
        // hypothesis to offer, so every peak is spurious and the pair can
        // never register. Content that changed between the captures — an
        // image that finished loading — fails the sweep the other way: it
        // pulls the true alignment's correlation under the gate. Retry once
        // across the whole frame, where the true dy is always representable. `dy` is a property of the scroll, not
        // of the band it was measured in, so the caller still places the seam
        // against the frozen band and it stays continuous. The strip check is
        // untouched: this widens what is considered, never what is accepted.
        // Correlation cannot rank the answer here. Scored across the whole
        // frame the true alignment sits opposite real chrome on both edges,
        // so its NCC collapses below hypotheses that are outright wrong, and
        // no threshold or peak budget recovers it. The strip is unbothered —
        // it lands in content and reads ~0 at the true dy — so let it do the
        // searching: walk every displacement and keep the best-verified one.
        // This is the last resort before holding, it runs only when the
        // in-band sweep has already failed, and it accepts nothing the
        // in-band path would have rejected: the same strip and the same
        // threshold decide.
        self.register_by_strip_scan(header, footer)
    }

    /// Exhaustive verification scan over the full frame: the displacement
    /// whose strip agrees best, provided it agrees well enough. `footer`
    /// bounds the hypotheses, not the comparison: the seam can sit no lower
    /// than `frame_h - footer`, so a dy wider than that span has new content
    /// below the seam's reach and cannot be placed without dropping rows —
    /// it is not a measurable step here, whatever the strip would say about
    /// it.
    fn register_by_strip_scan(&self, header: usize, footer: usize) -> Option<u32> {
        let h = self.height();
        let max_dy = (h - MIN_OVERLAP).min(h - footer);
        let mut best: Option<(usize, f32)> = None;
        for dy in 0..=max_dy {
            // Only a strip that beats the best so far matters, so each one is
            // read just until it cannot: on a wrong displacement that is a
            // row or two, which is what keeps this scan affordable.
            let limit = best.map_or(VERIFY_MAD_MAX, |(_, m)| m);
            let better = self
                .strip_mad_within(header, footer, dy, limit)
                .filter(|mad| best.is_none_or(|(_, m)| *mad < m));
            if let Some(mad) = better {
                best = Some((dy, mad));
            }
        }
        best.map(|(dy, _)| dy as u32)
    }

    /// One registration attempt within an explicit chrome band.
    ///
    /// Every peak is verified and the **best-agreeing** candidate wins, not
    /// the first one that merely passes. The distinction only shows up when
    /// two hypotheses both verify, and then it is the whole ball game: on
    /// text whose lines are told apart by little more than their line
    /// numbers, a strip laid over the *wrong* multiple of the line pitch
    /// disagrees in a few glyphs out of a full row — a MAD of one or two,
    /// comfortably inside [`VERIFY_MAD_MAX`] — while the true displacement
    /// reads ~0. Since correlation cannot rank near-identical multiples
    /// either (their NCC differs in the third decimal, so noise decides the
    /// order), taking the first passing peak is taking a coin flip, and
    /// losing it composites a screen of duplicated content that nothing
    /// downstream can detect. Measured on a 400-line document scrolled three
    /// lines at a time: every step registered ~18 lines out, and every seam
    /// in the composite jumped back a screen.
    ///
    /// Ties go to the smaller displacement — with equal evidence, the
    /// hypothesis that claims less is the one that leaves the *next* pair
    /// something to register against.
    fn register_in_band(&self, header: usize, footer: usize) -> Option<u32> {
        let h = self.height();
        let n = h - header - footer;
        if n < MIN_OVERLAP {
            return None;
        }
        let max_dy = n - MIN_OVERLAP;
        // The profiles locate a seam to within a row or two; raw pixels pick
        // the exact one, over every peak's dy and its ±2 neighbors.
        let mut chosen: Option<(usize, f32)> = None;
        for (peak_dy, _) in self.coarse_peaks(header, footer) {
            for delta in [0isize, -1, 1, -2, 2] {
                let Some(dy) = peak_dy
                    .checked_add_signed(delta)
                    .filter(|d| *d <= max_dy)
                else {
                    continue;
                };
                let mad = self.strip_mad(header, footer, dy);
                if mad <= VERIFY_MAD_MAX && chosen.is_none_or(|(cdy, m)| mad < m || (mad == m && dy < cdy)) {
                    chosen = Some((dy, mad));
                }
            }
        }
        chosen.map(|(dy, _)| dy as u32)
    }

    /// The correlation sweep, reduced to the dy hypotheses worth verifying —
    /// the local maxima of the NCC curve that reach [`NCC_ACCEPT`],
    /// strongest first, at most [`NCC_PEAKS_MAX`] of them. Local maxima, not
    /// the top samples: the curve around any peak is smooth, so the K best
    /// samples would be K neighbors of the global maximum, and the whole
    /// point is to surface *distinct* hypotheses. The caller guarantees the
    /// content band is at least [`MIN_OVERLAP`] rows.
    fn coarse_peaks(&self, header: usize, footer: usize) -> Vec<(usize, f64)> {
        let h = self.height();
        let n = h - header - footer;
        let a = &self.ref_profile[header..h - footer];
        let b = &self.cur_profile[header..h - footer];

        // Prefix sums (in f64: sums of squares over thousands of ~255²
        // terms would lose the variance to f32 cancellation) make every
        // window's mean and variance O(1); only the dot product is O(L)
        // per candidate, giving the O(H²) sweep the module doc budgets for.
        let mut sa = vec![0f64; n + 1];
        let mut sa2 = vec![0f64; n + 1];
        let mut sb = vec![0f64; n + 1];
        let mut sb2 = vec![0f64; n + 1];
        for i in 0..n {
            let (av, bv) = (a[i] as f64, b[i] as f64);
            sa[i + 1] = sa[i] + av;
            sa2[i + 1] = sa2[i] + av * av;
            sb[i + 1] = sb[i] + bv;
            sb2[i + 1] = sb2[i] + bv * bv;
        }

        // score(dy) = NCC of prev[header+dy ..] against cur[.. -dy]: the
        // reference's rows reappear higher up in the new frame after a
        // downward scroll. dy starts at 0 — negative dy is not a
        // hypothesis we entertain. Skipped (degenerate-variance) windows
        // keep NEG_INFINITY, which also makes their computed neighbors
        // eligible as peaks.
        let max_dy = n - MIN_OVERLAP;
        let mut ncc = vec![f64::NEG_INFINITY; max_dy + 1];
        for (dy, score) in ncc.iter_mut().enumerate() {
            let l = (n - dy) as f64;
            let dot: f64 = a[dy..]
                .iter()
                .zip(&b[..n - dy])
                .map(|(x, y)| *x as f64 * *y as f64)
                .sum();
            let sum_a = sa[n] - sa[dy];
            let sum_a2 = sa2[n] - sa2[dy];
            let sum_b = sb[n - dy];
            let sum_b2 = sb2[n - dy];
            let var_a = sum_a2 - sum_a * sum_a / l;
            let var_b = sum_b2 - sum_b * sum_b / l;
            if var_a / l < VAR_EPS || var_b / l < VAR_EPS {
                continue;
            }
            *score = (dot - sum_a * sum_b / l) / (var_a * var_b).sqrt();
        }

        let mut peaks: Vec<(usize, f64)> = Vec::new();
        for (dy, &v) in ncc.iter().enumerate() {
            if v < NCC_ACCEPT {
                continue;
            }
            let left = dy
                .checked_sub(1)
                .map_or(f64::NEG_INFINITY, |i| ncc[i]);
            let right = ncc
                .get(dy + 1)
                .copied()
                .unwrap_or(f64::NEG_INFINITY);
            if v >= left && v > right {
                peaks.push((dy, v));
            }
        }
        peaks.sort_by(|x, y| y.1.total_cmp(&x.1));
        peaks.truncate(NCC_PEAKS_MAX);
        peaks
    }

    /// Mean absolute luma difference of the verification strip at
    /// hypothesis `dy`.
    fn strip_mad(&self, header: usize, footer: usize, dy: usize) -> f32 {
        self.strip_mad_within(header, footer, dy, f32::INFINITY)
            .expect("an unbounded strip is always read to the end")
    }

    /// [`Pair::strip_mad`], or `None` as soon as the rows read so far put it
    /// over `limit`: every row adds a non-negative amount, so the rest
    /// cannot bring it back.
    fn strip_mad_within(&self, header: usize, footer: usize, dy: usize, limit: f32) -> Option<f32> {
        let (start, len) = self.strip(header, footer, dy);
        let budget = limit * len as f32;
        let mut sum = 0f32;
        for y in start..start + len {
            sum += self.row_mad(y + dy, y, i32::MAX);
            if sum > budget {
                return None;
            }
        }
        Some(sum / len as f32)
    }

    /// The verification strip at hypothesis `dy`, as `(first row, rows)` of
    /// the current frame.
    ///
    /// The rows it may use, best first: the overlap inside both content
    /// bands short of the reference's fresh rows, if a whole strip fits
    /// there; the overlap inside both content bands, which every in-band
    /// hypothesis leaves at least [`MIN_OVERLAP`] of; and the whole frame's
    /// overlap, for the scan's hypotheses wider than the band. Within them
    /// the strip is [`VERIFY_STRIP`] rows in the middle, unless the middle
    /// has too little detail to verify anything, in which case it is the
    /// nearest window that has [`VERIFY_DETAIL_MIN`]. Rows with no such
    /// window keep the middle.
    fn strip(&self, header: usize, footer: usize, dy: usize) -> (usize, usize) {
        let h = self.height();
        let band_end = (h - footer).saturating_sub(dy);
        let settled_end = band_end.saturating_sub(self.fresh);
        let rows = if settled_end >= header + VERIFY_STRIP {
            header..settled_end
        } else if band_end >= header + MIN_OVERLAP {
            header..band_end
        } else {
            0..h - dy
        };
        let len = VERIFY_STRIP.min(rows.len());
        let (first, last) = (rows.start, rows.end - len);
        let middle = first + (last - first) / 2;
        let detailed = |start: usize| self.mean_detail(start..start + len) >= VERIFY_DETAIL_MIN;
        let outward = (1..=(last - first)).flat_map(|k| {
            [
                middle.checked_sub(k).filter(|s| *s >= first),
                Some(middle + k).filter(|s| *s <= last),
            ]
        });
        let start = std::iter::once(Some(middle))
            .chain(outward)
            .flatten()
            .find(|&s| detailed(s))
            .unwrap_or(middle);
        (start, len)
    }

    /// Mean vertical detail of `cur` across `rows`: how much its adjacent
    /// rows differ, over the live columns.
    fn mean_detail(&self, rows: Range<usize>) -> f32 {
        let pairs = rows.len().saturating_sub(1);
        if pairs == 0 {
            return 0.0;
        }
        ((self.detail[rows.end - 1] - self.detail[rows.start]) / pairs as f64) as f32
    }
}

/// One column's votes, over every registered step of the run, on whether it
/// scrolls with the page.
#[derive(Clone, Copy, Default)]
struct ColumnVotes {
    /// Pixels that differ from the reference at the same position: the
    /// column did not stay put.
    changed_in_place: u32,
    /// Pixels that differ from the reference at the measured displacement:
    /// the column did not move with the page.
    broke_with_scroll: u32,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum ColumnKind {
    /// Moves with the page.
    Scrolls,
    /// Pinned to the screen.
    Fixed,
    /// Too little evidence, or evidence both ways (a scrollbar thumb, an
    /// animation, a column that is fixed for part of its height).
    Undecided,
}

impl ColumnVotes {
    fn kind(self) -> ColumnKind {
        let (moved, stayed) = (self.changed_in_place, self.broke_with_scroll);
        if moved + stayed < COLUMN_VOTES_MIN {
            ColumnKind::Undecided
        } else if stayed >= moved * COLUMN_VOTE_MARGIN {
            ColumnKind::Fixed
        } else if moved >= stayed * COLUMN_VOTE_MARGIN {
            ColumnKind::Scrolls
        } else {
            ColumnKind::Undecided
        }
    }
}

/// Count one registered step's votes: every pixel of the overlap inside the
/// content band, compared with the reference at the same position and at
/// the measured displacement.
fn vote_columns(votes: &mut [ColumnVotes], reference: &Frame, cur: &Frame, header: u32, footer: u32, dy: u32) {
    let stride = cur.stride();
    let (header, dy) = (header as usize, dy as usize);
    let end = (cur.height as usize - footer as usize).saturating_sub(dy);
    for y in header..end {
        let now = &cur.bgra[y * stride..(y + 1) * stride];
        let same = &reference.bgra[y * stride..(y + 1) * stride];
        let moved = &reference.bgra[(y + dy) * stride..(y + dy + 1) * stride];
        let pixels = now
            .as_chunks::<4>()
            .0
            .iter()
            .zip(same.as_chunks::<4>().0)
            .zip(moved.as_chunks::<4>().0);
        for (vote, ((now, same), moved)) in votes.iter_mut().zip(pixels) {
            let l = luma(now);
            if (l - luma(same)).abs() >= COLUMN_VOTE_DIFF {
                vote.changed_in_place += 1;
            }
            if (l - luma(moved)).abs() >= COLUMN_VOTE_DIFF {
                vote.broke_with_scroll += 1;
            }
        }
    }
}

/// The fixed columns at the edges: `[0, left)` and `[right, width)`.
struct FixedBands {
    left: usize,
    right: usize,
}

/// Walk in from each edge to the last column that is clearly fixed, passing
/// undecided ones and stopping at the first that clearly scrolls. `None`
/// when neither edge has one, and when no column scrolls at all: without
/// content to compare against, "fixed" means nothing.
fn fixed_bands(votes: &[ColumnVotes]) -> Option<FixedBands> {
    let kinds: Vec<ColumnKind> = votes.iter().map(|v| v.kind()).collect();
    let first_scrolling = kinds
        .iter()
        .position(|k| *k == ColumnKind::Scrolls)?;
    let last_scrolling = kinds
        .iter()
        .rposition(|k| *k == ColumnKind::Scrolls)?;
    let left = kinds[..first_scrolling]
        .iter()
        .rposition(|k| *k == ColumnKind::Fixed)
        .map_or(0, |x| x + 1);
    let right = kinds[last_scrolling + 1..]
        .iter()
        .position(|k| *k == ColumnKind::Fixed)
        .map_or(kinds.len(), |x| last_scrolling + 1 + x);
    (left > 0 || right < kinds.len()).then_some(FixedBands {
        left,
        right,
    })
}

/// Draw the fixed columns over the composite: frame 0's pixels down to the
/// footer of the first screen, then each column's fill down to the final
/// footer, which stays as the last frame shows it.
///
/// The fill is the column's background where it has a solid one. Where it
/// has none — a gradient, a picture, the noise of a translucent material —
/// no single color stands for it, and per-column picks would stripe the
/// sidebar, so the column instead carries on as its last row on the first
/// screen left it.
fn paint_fixed_columns(bgra: &mut [u8], height: usize, frame0: &Frame, header: u32, footer: u32, bands: &FixedBands) {
    let stride = frame0.stride();
    let screen_end = frame0.height as usize - footer as usize;
    let fill_end = height - footer as usize;
    let columns = (0..bands.left).chain(bands.right..frame0.width as usize);
    for x in columns {
        let at = |y: usize| y * stride + x * 4;
        let background = solid_background(frame0, x, header as usize..screen_end).unwrap_or_else(|| {
            let last = at(screen_end - 1);
            frame0.bgra[last..last + 4]
                .try_into()
                .expect("a pixel is four bytes")
        });
        for y in 0..screen_end {
            bgra[at(y)..at(y) + 4].copy_from_slice(&frame0.bgra[at(y)..at(y) + 4]);
        }
        for y in screen_end..fill_end {
            bgra[at(y)..at(y) + 4].copy_from_slice(&background);
        }
    }
}

/// The solid background of column `x` over `rows`: its most common pixel,
/// the color a pinned sidebar's text and icons sit on, provided it covers
/// more than half the rows. `None` when no color does.
fn solid_background(frame: &Frame, x: usize, rows: Range<usize>) -> Option<[u8; 4]> {
    let stride = frame.stride();
    let mut pixels: Vec<[u8; 4]> = rows
        .map(|y| {
            let i = y * stride + x * 4;
            [frame.bgra[i], frame.bgra[i + 1], frame.bgra[i + 2], frame.bgra[i + 3]]
        })
        .collect();
    pixels.sort_unstable();
    let total = pixels.len();
    pixels
        .chunk_by(|a, b| a == b)
        .max_by_key(|run| run.len())
        .filter(|run| run.len() * 2 > total)
        .map(|run| run[0])
}

/// Per-side column margin excluded from all matching. Identical to the
/// driver's settle-comparison rule (`drive::side_ignore`), deliberately:
/// "has it stopped moving" and "where did it move to" must ignore the same
/// scrollbar, or the settle loop hands the stitcher frames it then trips on.
fn side_ignore(width: u32) -> u32 {
    50.max(width / 20).min(width / 3)
}

/// Matching band `[c0, c1)` in columns. A region narrower than its margins
/// is used whole — better to match on scrollbar pixels than on nothing.
fn band(width: u32, side: u32) -> (usize, usize) {
    if side * 2 >= width {
        (0, width as usize)
    } else {
        (side as usize, (width - side) as usize)
    }
}

/// Rec. 601 luma in 8-bit fixed point (29 + 150 + 77 = 256); `px` is BGRA.
#[inline]
fn luma(px: &[u8]) -> i32 {
    ((29 * px[0] as u32 + 150 * px[1] as u32 + 77 * px[2] as u32 + 128) >> 8) as i32
}

/// Luma of row `y` of `frame` over the column runs `cols`, in order.
fn row_lumas<'f>(frame: &'f Frame, y: usize, cols: &'f [(usize, usize)]) -> impl Iterator<Item = i32> + 'f {
    let row = &frame.bgra[y * frame.stride()..(y + 1) * frame.stride()];
    cols.iter().flat_map(move |&(c0, c1)| {
        row[c0 * 4..c1 * 4]
            .as_chunks::<4>()
            .0
            .iter()
            .map(|px| luma(px))
    })
}

fn column_count(cols: &[(usize, usize)]) -> usize {
    cols.iter().map(|(c0, c1)| c1 - c0).sum()
}

/// The columns of `[c0, c1)` whose clipped mean luma difference between `a`
/// and `b`, over every row, reaches [`CHROME_MAD`], as ascending
/// `[start, end)` runs.
fn live_columns(a: &Frame, b: &Frame, c0: usize, c1: usize) -> Vec<(usize, usize)> {
    let whole = [(c0, c1)];
    let mut sums = vec![0u32; c1 - c0];
    for y in 0..a.height as usize {
        let diffs = row_lumas(a, y, &whole).zip(row_lumas(b, y, &whole));
        for (sum, (la, lb)) in sums.iter_mut().zip(diffs) {
            *sum += (la - lb).abs().min(CHROME_CLIP) as u32;
        }
    }
    let threshold = CHROME_MAD * a.height as f32;
    let mut runs: Vec<(usize, usize)> = Vec::new();
    for (i, sum) in sums.iter().enumerate() {
        if (*sum as f32) < threshold {
            continue;
        }
        let x = c0 + i;
        match runs.last_mut() {
            Some((_, end)) if *end == x => *end = x + 1,
            _ => runs.push((x, x + 1)),
        }
    }
    runs
}

/// Per-row mean luma over the column runs — one frame reduced to H numbers.
fn profile(frame: &Frame, cols: &[(usize, usize)]) -> Vec<f32> {
    let n = column_count(cols) as f32;
    (0..frame.height as usize)
        .map(|y| row_lumas(frame, y, cols).sum::<i32>() as f32 / n)
        .collect()
}

/// Prefix sums of each row's mean absolute luma difference from the row
/// below it, over the column runs (see [`Pair::detail`]).
fn detail_prefix(frame: &Frame, cols: &[(usize, usize)]) -> Vec<f64> {
    let n = column_count(cols) as f64;
    let h = frame.height as usize;
    let mut prefix = vec![0f64; h];
    for y in 1..h {
        let step: i32 = row_lumas(frame, y - 1, cols)
            .zip(row_lumas(frame, y, cols))
            .map(|(a, b)| (a - b).abs())
            .sum();
        prefix[y] = prefix[y - 1] + step as f64 / n;
    }
    prefix
}

/// Mean absolute luma difference between row `ya` of `a` and row `yb` of
/// `b`, over the column runs, with each pixel's contribution clipped to
/// `clip` (pass `i32::MAX` for the plain mean — see [`CHROME_CLIP`] for why
/// the chrome walk clips).
fn row_mad(a: &Frame, ya: usize, b: &Frame, yb: usize, cols: &[(usize, usize)], clip: i32) -> f32 {
    let sum: u32 = row_lumas(a, ya, cols)
        .zip(row_lumas(b, yb, cols))
        .map(|(la, lb)| (la - lb).abs().min(clip) as u32)
        .sum();
    sum as f32 / column_count(cols) as f32
}

/// In-place channel swap. The capture path keeps everything in the BGRA
/// order `GetDIBits` produces; PNG encoding is the first and only consumer
/// that cares.
fn bgra_to_rgba(mut buf: Vec<u8>) -> Vec<u8> {
    for px in buf.as_chunks_mut::<4>().0.iter_mut() {
        px.swap(0, 2);
    }
    buf
}

#[cfg(test)]
mod tests {
    use super::*;

    // ── Synthetic page ─────────────────────────────────────────────────
    //
    // A deterministic tall "document" scrolled behind sticky chrome. All
    // content is grayscale on purpose: B == R makes the BGRA→RGBA swap the
    // identity, so composites can be compared byte-for-byte against
    // expectations built in the same order.

    /// Viewport width. `side_ignore(300)` = 50 per side, so the matching
    /// band is columns [50, 250).
    const W: u32 = 300;
    /// Viewport height; the chrome cap is H/3 = 80, comfortably above the
    /// injected chrome.
    const VIEW_H: u32 = 240;
    const HDR: u32 = 30;
    const FTR: u32 = 20;
    /// Content rows visible at once.
    const C_LEN: u32 = VIEW_H - HDR - FTR;
    /// Total document height. The furthest scroll position is
    /// `PAGE_H - C_LEN` = 1010.
    const PAGE_H: u32 = 1200;
    const BOTTOM: u32 = PAGE_H - C_LEN;

    /// xorshift64 — deterministic, no crates.
    struct Rng(u64);

    impl Rng {
        fn new(seed: u64) -> Self {
            Rng(seed.max(1))
        }

        fn next(&mut self) -> u64 {
            let mut x = self.0;
            x ^= x << 13;
            x ^= x >> 7;
            x ^= x << 17;
            self.0 = x;
            x
        }

        fn below(&mut self, n: u64) -> u64 {
            self.next() % n
        }
    }

    /// The document: horizontal blocks of random luma (text-line structure,
    /// so profiles have real variance) plus per-pixel noise (so no two rows
    /// are ever byte-identical and matching cannot luck into a wrong dy).
    fn build_page() -> Vec<u8> {
        let mut rng = Rng::new(0x5eed_cafe);
        let mut page = Vec::with_capacity((PAGE_H * W * 4) as usize);
        let mut y = 0;
        while y < PAGE_H {
            let level = 40 + rng.below(176) as i32;
            let rows = (6 + rng.below(20) as u32).min(PAGE_H - y);
            for _ in 0..rows {
                for _ in 0..W {
                    let v = (level + rng.below(33) as i32 - 16).clamp(0, 255) as u8;
                    page.extend_from_slice(&[v, v, v, 255]);
                }
            }
            y += rows;
        }
        page
    }

    /// Sticky chrome pixels: a fixed function of position, so they are
    /// identical in every frame — exactly what makes chrome sticky.
    fn chrome_pixel(y: u32, x: u32, base: u8) -> u8 {
        base.wrapping_add(((x * 7 + y * 13) % 40) as u8)
    }

    fn push_chrome_rows(out: &mut Vec<u8>, rows: u32, base: u8) {
        for y in 0..rows {
            for x in 0..W {
                let v = chrome_pixel(y, x, base);
                out.extend_from_slice(&[v, v, v, 255]);
            }
        }
    }

    /// The viewport with the document scrolled to `pos`: sticky header,
    /// `C_LEN` document rows, sticky footer.
    fn render(page: &[u8], pos: u32) -> Frame {
        let stride = (W * 4) as usize;
        let mut bgra = Vec::with_capacity((VIEW_H * W * 4) as usize);
        push_chrome_rows(&mut bgra, HDR, 200);
        bgra.extend_from_slice(&page[pos as usize * stride..(pos + C_LEN) as usize * stride]);
        push_chrome_rows(&mut bgra, FTR, 15);
        Frame {
            bgra,
            width: W,
            height: VIEW_H,
        }
    }

    /// What a perfect stitch of a scroll ending at `last_pos` looks like:
    /// the header once, the document from the top down to the last visible
    /// row, the footer once.
    fn expected_composite(page: &[u8], last_pos: u32) -> Vec<u8> {
        let stride = (W * 4) as usize;
        let mut out = Vec::new();
        push_chrome_rows(&mut out, HDR, 200);
        out.extend_from_slice(&page[..(last_pos + C_LEN) as usize * stride]);
        push_chrome_rows(&mut out, FTR, 15);
        out
    }

    /// 1% salt noise everywhere plus, optionally, a "caret": a small black
    /// rectangle at a fixed viewport position that the toggling caller
    /// blinks on and off between frames.
    fn corrupt(frame: &mut Frame, rng: &mut Rng, caret: bool) {
        for _ in 0..(W * VIEW_H / 100) {
            let i = rng.below((W * VIEW_H) as u64) as usize * 4;
            let v = rng.below(256) as u8;
            frame.bgra[i..i + 3].copy_from_slice(&[v, v, v]);
        }
        if caret {
            let stride = frame.stride();
            for y in 100..114 {
                for x in 120..122 {
                    let i = y * stride + x * 4;
                    frame.bgra[i..i + 3].copy_from_slice(&[0, 0, 0]);
                }
            }
        }
    }

    fn blank(v: u8) -> Frame {
        Frame {
            bgra: [v, v, v, 255].repeat((W * VIEW_H) as usize),
            width: W,
            height: VIEW_H,
        }
    }

    /// Byte equality of two `W`-wide images, reported as the first pixel
    /// that differs rather than as two multi-megabyte arrays.
    #[track_caller]
    fn assert_same_image(actual: &[u8], expected: &[u8]) {
        let stride = (W * 4) as usize;
        assert_eq!(actual.len() / stride, expected.len() / stride, "image heights differ");
        if let Some(i) = actual
            .iter()
            .zip(expected)
            .position(|(a, b)| a != b)
        {
            let (y, x) = (i / stride, i % stride / 4);
            panic!(
                "images differ first at row {y}, column {x}: {:?} != {:?}",
                &actual[y * stride + x * 4..][..4],
                &expected[y * stride + x * 4..][..4]
            );
        }
    }

    fn append_dy(st: &mut Stitcher, frame: Frame) -> u32 {
        match st.append(frame) {
            AppendResult::Appended {
                dy,
            } => dy,
            AppendResult::Hold => panic!("frame unexpectedly held"),
            AppendResult::Failed => panic!("frame unexpectedly failed"),
        }
    }

    // ── The deliverable: §5.8 ──────────────────────────────────────────

    #[test]
    fn reconstructs_a_scrolled_page_exactly() {
        let page = build_page();
        let positions = [130u32, 260, 390, 520, 650, 780, 910, BOTTOM];
        let mut st = Stitcher::new(render(&page, 0));

        let mut prev = 0;
        for pos in positions {
            // Every measured dy is the true scroll distance — the partial
            // last page included, where the step shrinks to whatever room
            // the document had left.
            assert_eq!(append_dy(&mut st, render(&page, pos)), pos - prev, "step to {pos}");
            prev = pos;
            // The chrome the first registered pair saw is the chrome the
            // whole run uses: every append lands rows ending at
            // `frame_h - footer`, so a value that drifted would duplicate
            // rows at the seam where it grew and skip them where it shrank.
            assert!(st.chrome_locked);
            assert_eq!((st.header, st.footer), (HDR, FTR), "chrome moved at {pos}");
        }

        // The bottom: the same viewport again is zero new rows, twice —
        // the driver's end-detection contract.
        for _ in 0..2 {
            assert_eq!(append_dy(&mut st, render(&page, BOTTOM)), 0);
        }

        assert_eq!(st.frames(), 1 + positions.len() as u32);
        assert_eq!(st.height(), HDR + PAGE_H + FTR);

        let composite = st.finish();
        assert_eq!(composite.quality, Quality::Exact);
        assert_eq!(composite.width, W);
        assert_eq!(composite.height, HDR + PAGE_H + FTR);
        // Byte-exact reconstruction: header once, whole document, footer
        // once — proving the chrome was cropped at every seam and kept
        // exactly where it belongs. (Grayscale content, so the RGBA swap
        // does not disturb the comparison.)
        assert_same_image(&composite.rgba, &expected_composite(&page, BOTTOM));
    }

    /// An over-read chrome band must not make a scroll unmeasurable. On
    /// lined text the static-row walk marches inward through real content
    /// (rows a line-pitch apart differ by a few glyphs), and once the band
    /// is narrower than the scroll step there is no correct hypothesis
    /// inside it — the sweep can only offer spurious peaks, every one of
    /// which the strip rejects. Observed live: a 740 px viewport read as
    /// 246 header + 242 footer, leaving a largest expressible dy of 220
    /// against real steps of 228.
    #[test]
    fn a_scroll_wider_than_the_chrome_band_still_registers() {
        let page = build_page();
        let mut st = Stitcher::new(render(&page, 0));
        // Freeze the pathological estimate: the cap on both sides leaves 80
        // content rows, so the in-band sweep tops out at dy = 48.
        let cap = VIEW_H / 3;
        st.header = cap;
        st.footer = cap;
        st.chrome_locked = true;
        let in_band_max_dy = VIEW_H - 2 * cap - MIN_OVERLAP as u32;
        assert!(in_band_max_dy < 100, "the step must be unrepresentable in-band to test the retry");

        assert_eq!(
            append_dy(&mut st, render(&page, 100)),
            100,
            "the full-frame retry should measure the true step"
        );
        // The retry measures dy; it must not adopt its own band as the
        // session chrome, or the append geometry would move under the
        // composite.
        assert_eq!((st.header, st.footer), (cap, cap));
    }

    #[test]
    fn tolerates_noise_jitter_and_a_caret() {
        let page = build_page();
        let mut rng = Rng::new(0xabc_def);
        // The scripted steps carry ±1 px jitter; the stitcher measures
        // actual displacement, so the assertions still expect exact dy.
        let positions = [131u32, 259, 391, 520, 649, 781, 910, BOTTOM];

        let mut frame0 = render(&page, 0);
        corrupt(&mut frame0, &mut rng, false);
        let mut st = Stitcher::new(frame0);

        let mut prev = 0;
        for (i, pos) in positions.iter().copied().enumerate() {
            let mut frame = render(&page, pos);
            corrupt(&mut frame, &mut rng, i % 2 == 0);
            assert_eq!(append_dy(&mut st, frame), pos - prev, "step to {pos}");
            prev = pos;
        }

        let composite = st.finish();
        // Every seam verified despite the noise: salt and the caret raise
        // the strip MAD by ~1, far under the acceptance threshold.
        assert_eq!(composite.quality, Quality::Exact);
        assert_eq!(composite.height, HDR + PAGE_H + FTR);

        // Reconstruction modulo noise: only the salted pixels and the
        // caret may disagree with the clean expectation.
        let expected = expected_composite(&page, BOTTOM);
        let matching = composite
            .rgba
            .as_chunks::<4>()
            .0
            .iter()
            .zip(expected.as_chunks::<4>().0.iter())
            .filter(|(a, b)| a == b)
            .count();
        let total = (composite.height * W) as usize;
        let fraction = matching as f64 / total as f64;
        assert!(fraction > 0.97, "only {fraction:.4} of pixels survived the stitch intact");
    }

    #[test]
    fn nothing_scrolled_reports_zero_dy_every_time() {
        let page = build_page();
        let mut st = Stitcher::new(render(&page, 0));
        for _ in 0..3 {
            assert_eq!(append_dy(&mut st, render(&page, 0)), 0);
        }
        // The composite is exactly the one frame — the driver turns this
        // into the `no_movement` result.
        assert_eq!(st.frames(), 1);
        assert_eq!(st.height(), VIEW_H);
        let composite = st.finish();
        assert_eq!(composite.quality, Quality::Exact);
        assert_eq!(composite.height, VIEW_H);
        assert_same_image(&composite.rgba, &render(&page, 0).bgra);
    }

    #[test]
    fn a_blank_page_never_registers() {
        // Uniform frames in different shades: clearly not identical, but
        // their profiles are flat — the degenerate-variance guard must
        // refuse to correlate them rather than report a confident garbage
        // dy. With nothing measurable, each becomes a hold.
        let mut st = Stitcher::new(blank(200));
        assert!(matches!(st.append(blank(210)), AppendResult::Hold));
        assert!(matches!(st.append(blank(190)), AppendResult::Hold));
        let composite = st.finish();
        // Unresolved holds at the end mean on-screen content never made it
        // into the composite.
        assert_eq!(composite.quality, Quality::Partial);
        assert_eq!(composite.height, VIEW_H);
    }

    #[test]
    fn holds_an_unmatchable_frame_and_catches_up() {
        let page = build_page();
        let mut st = Stitcher::new(render(&page, 0));

        // A frame with nothing to register: held, not appended — and the
        // reference deliberately stays frame 0.
        assert!(matches!(st.append(blank(200)), AppendResult::Hold));
        assert_eq!(st.frames(), 1);

        // The next frame registers against that same reference with the
        // full accumulated displacement: the held frame cost nothing.
        assert_eq!(append_dy(&mut st, render(&page, 150)), 150);

        let composite = st.finish();
        assert_eq!(composite.quality, Quality::Exact);
        assert_eq!(composite.height, VIEW_H + 150);
    }

    /// A frame photographed mid-repaint: everything above the tear still
    /// shows the old scroll position, everything below it the new one.
    fn torn(page: &[u8], old_pos: u32, new_pos: u32, tear_row: u32) -> Frame {
        let stride = (W * 4) as usize;
        let mut frame = render(page, new_pos);
        let old = render(page, old_pos);
        frame.bgra[..tear_row as usize * stride].copy_from_slice(&old.bgra[..tear_row as usize * stride]);
        frame
    }

    #[test]
    fn a_torn_frame_is_held_and_the_recapture_loses_no_rows() {
        let page = build_page();
        let mut st = Stitcher::new(render(&page, 0));
        assert_eq!(append_dy(&mut st, render(&page, 100)), 100);

        // Mid-repaint at the 200 → 230 step: the top 30 content rows are
        // from the old position, the rest from the new. Neither alignment
        // explains more than half the overlap, so registration must
        // refuse the frame — appending it under any assumed step would
        // splice rows from two positions into one seam and leave the
        // difference silently missing from the page.
        let torn_frame = torn(&page, 200, 230, HDR + 30);
        assert!(matches!(st.append(torn_frame), AppendResult::Hold));
        assert_eq!(st.frames(), 2);

        // A clean look at the same position registers against the
        // unchanged reference with the full accumulated displacement:
        // the held frame cost nothing.
        assert_eq!(append_dy(&mut st, render(&page, 230)), 130);

        let mut prev = 230;
        for pos in [360u32, 490, 620, 750, 880, BOTTOM] {
            assert_eq!(append_dy(&mut st, render(&page, pos)), pos - prev, "step to {pos}");
            prev = pos;
        }
        for _ in 0..2 {
            assert_eq!(append_dy(&mut st, render(&page, BOTTOM)), 0);
        }

        let composite = st.finish();
        assert_eq!(composite.quality, Quality::Exact);
        assert_eq!(composite.height, HDR + PAGE_H + FTR);
        // Byte-exact reconstruction: every document row is present exactly
        // once — nothing was dropped at the seam the torn frame disturbed.
        assert_same_image(&composite.rgba, &expected_composite(&page, BOTTOM));
    }

    // ── Periodic content ───────────────────────────────────────────────
    //
    // Uniform text lines on a fixed pitch, the shape of an article, a code
    // listing or a chat log. The row profile is exactly periodic — each
    // line's distinguishing marker adds luma in one column block and
    // subtracts the same amount in another, so the row *mean* cannot see
    // it — which makes every pitch multiple an equally good coarse
    // hypothesis. Only raw pixels can identify the true alignment.

    /// Line pitch of the periodic page.
    const PITCH: u32 = 38;
    /// Rows of "text" at the top of each line; the rest is background.
    const LINE_TEXT: u32 = 28;

    /// Per-line marker amplitude. The cycle is longer than any whole-line
    /// shift the coarse search can hypothesize on this viewport, and every
    /// pairwise difference within the cycle is at least 25 luma levels, so
    /// a strip laid over misaligned lines always fails verification.
    fn marker(line: u32) -> i32 {
        [10, 60, 110, 35, 85][(line % 5) as usize]
    }

    fn build_periodic_page() -> Vec<u8> {
        let mut page = Vec::with_capacity((PAGE_H * W * 4) as usize);
        for y in 0..PAGE_H {
            let (line, r) = (y / PITCH, y % PITCH);
            for x in 0..W {
                let v = if r >= LINE_TEXT {
                    230
                } else if (60..110).contains(&x) {
                    128 + marker(line)
                } else if (110..160).contains(&x) {
                    128 - marker(line)
                } else {
                    // Row-varying structure outside the marker blocks, so
                    // even a ±1-row misalignment fails the strip loudly.
                    30 + 24 * (r % 8) as i32
                };
                let v = v as u8;
                page.extend_from_slice(&[v, v, v, 255]);
            }
        }
        page
    }

    /// Capture noise for the periodic page, concentrated where it biases
    /// the coarse pass: coherent per-row luma offsets on rows that sit
    /// inside the true hypothesis's correlation window but outside every
    /// larger-dy window, so the true peak scores measurably below the
    /// wrong pitch multiples while staying above the acceptance gate. The
    /// rows also lie outside the true dy's verification strip, so they do
    /// not disturb the strip check. They are what the capture saw, though,
    /// and they sit above the dampened frame's seam, so the composite
    /// carries them: see [`dampen_composite`].
    fn dampen_true_alignment(frame: &mut Frame) {
        dampen_rows(&mut frame.bgra, DAMPENED_ROWS);
    }

    /// Viewport rows [`dampen_true_alignment`] offsets.
    const DAMPENED_ROWS: Range<usize> = 108..130;

    /// The expected composite of a run whose frame at `pos` was dampened:
    /// the seams take those rows from that frame.
    fn dampen_composite(composite: &mut [u8], pos: u32) {
        let pos = pos as usize;
        dampen_rows(composite, DAMPENED_ROWS.start + pos..DAMPENED_ROWS.end + pos);
    }

    fn dampen_rows(bgra: &mut [u8], rows: Range<usize>) {
        let stride = (W * 4) as usize;
        for y in rows {
            let off: i32 = if y % 2 == 0 { 25 } else { -25 };
            for b in bgra[y * stride..(y + 1) * stride]
                .iter_mut()
                .enumerate()
                .filter(|(i, _)| i % 4 != 3)
                .map(|(_, b)| b)
            {
                *b = (*b as i32 + off).clamp(0, 255) as u8;
            }
        }
    }

    #[test]
    fn periodic_lines_register_the_verified_peak_not_the_correlation_maximum() {
        let page = build_periodic_page();
        let mut st = Stitcher::new(render(&page, 0));

        let mut cur = render(&page, 76);
        dampen_true_alignment(&mut cur);

        // The trap must actually be set: the coarse pass ranks some wrong
        // pitch multiple above the true displacement of 76 (two lines),
        // while the true displacement survives as a lesser peak. A search
        // that verified only the global maximum would fail this pair on
        // every retry.
        let pair = Pair::new(&st.reference, &cur, st.c0, st.c1, 0).expect("a scrolled pair must not read as static");
        let (ph, pf) = pair.chrome();
        let peaks = pair.coarse_peaks(ph as usize, pf as usize);
        assert!(
            peaks
                .iter()
                .any(|&(dy, _)| (74..=78).contains(&dy)),
            "true dy is not among the coarse peaks: {peaks:?}"
        );
        assert!(
            !(74..=78).contains(&peaks[0].0),
            "the decoy failed: the true dy won the coarse pass outright: {peaks:?}"
        );
        drop(pair);

        // Verification, offered every peak, picks the true one exactly.
        assert_eq!(append_dy(&mut st, cur), 76);

        // The rest of the scroll — including the next pair, whose
        // reference still carries the noisy rows — and the reconstruction
        // must come out byte-exact: no line lost, none doubled.
        let mut prev = 76;
        while prev < BOTTOM {
            let pos = (prev + 76).min(BOTTOM);
            assert_eq!(append_dy(&mut st, render(&page, pos)), pos - prev, "step to {pos}");
            prev = pos;
        }
        for _ in 0..2 {
            assert_eq!(append_dy(&mut st, render(&page, BOTTOM)), 0);
        }

        let composite = st.finish();
        assert_eq!(composite.quality, Quality::Exact);
        assert_eq!(composite.height, HDR + PAGE_H + FTR);
        let mut expected = expected_composite(&page, BOTTOM);
        dampen_composite(&mut expected, 76);
        assert_same_image(&composite.rgba, &expected);
    }

    /// The same trap with a faint discriminator, which is the shape real
    /// lined text takes: the lines are identical except for a line number,
    /// so a strip laid over the *wrong* pitch multiple disagrees only
    /// slightly and passes verification too. Nothing then separates the
    /// hypotheses but which agrees *better* — measured against a 400-line
    /// document on macOS, taking the first passing peak instead registered
    /// ~18 lines out on every step and composited a screen of duplicated
    /// content per seam.
    fn faint_tint(line: u32) -> i32 {
        [0, 2, 4, 6, 8][(line % 5) as usize]
    }

    fn build_faintly_lined_page() -> Vec<u8> {
        let mut page = Vec::with_capacity((PAGE_H * W * 4) as usize);
        for y in 0..PAGE_H {
            let (line, r) = (y / PITCH, y % PITCH);
            for _ in 0..W {
                // Strong structure *within* a line, so the row profiles have
                // real variance to correlate — and a faint per-line tint,
                // which is all that distinguishes one pitch multiple from
                // another. A wrong multiple therefore disagrees by a couple
                // of luma levels: enough to be seen, nowhere near enough to
                // be rejected.
                let v = if r >= LINE_TEXT {
                    230 - faint_tint(line)
                } else {
                    30 + 24 * (r % 8) as i32 + faint_tint(line)
                };
                let v = v as u8;
                page.extend_from_slice(&[v, v, v, 255]);
            }
        }
        page
    }

    #[test]
    fn faintly_lined_text_registers_the_best_agreeing_peak_not_the_first_passing_one() {
        let page = build_faintly_lined_page();
        let mut st = Stitcher::new(render(&page, 0));

        // Two lines: the small step a real wheel notch produces, which is
        // the case that leaves the most ambiguity — every one of the pitch
        // multiples that fits the overlap looks nearly as good.
        let dy_true = 2 * PITCH;
        let mut cur = render(&page, dy_true);
        dampen_true_alignment(&mut cur);

        let pair = Pair::new(&st.reference, &cur, st.c0, st.c1, 0).expect("a scrolled pair must not read as static");
        let (ph, pf) = pair.chrome();
        let peaks = pair.coarse_peaks(ph as usize, pf as usize);

        // The trap: a wrong multiple ranks first *and* verifies, so a search
        // that stopped at the first passing peak would return it.
        let first = peaks[0].0;
        assert!(
            !(dy_true as usize - 2..=dy_true as usize + 2).contains(&first),
            "the decoy failed: the true dy won the coarse pass outright: {peaks:?}"
        );
        assert!(
            pair.strip_mad(ph as usize, pf as usize, first) <= VERIFY_MAD_MAX,
            "the decoy failed: the leading wrong peak does not verify, so first-passing would have skipped it"
        );
        drop(pair);

        // …and the truth is what comes out, exactly.
        assert_eq!(append_dy(&mut st, cur), dy_true);

        let mut prev = dy_true;
        while prev < BOTTOM {
            let pos = (prev + dy_true).min(BOTTOM);
            assert_eq!(append_dy(&mut st, render(&page, pos)), pos - prev, "step to {pos}");
            prev = pos;
        }
        let composite = st.finish();
        assert_eq!(composite.height, HDR + BOTTOM + C_LEN + FTR);
        let mut expected = expected_composite(&page, BOTTOM);
        dampen_composite(&mut expected, dy_true);
        assert_same_image(&composite.rgba, &expected);
    }

    // ── Lined text without chrome ──────────────────────────────────────
    //
    // A plain editor or terminal: every line is the same base pattern on a
    // fixed pitch, no sticky chrome anywhere, and only a small marker
    // block telling the lines apart. Lines five apart differ by a single
    // clipped marker block — under the chrome walk's threshold — so on a
    // five-line scroll the walk reads screenfuls of ordinary content as
    // chrome from both ends. Only the sparse "heading" lines ever break
    // the walk, wherever heading meets body across the pair.

    /// Line pitch and text rows per line of the lined page.
    const LN_PITCH: u32 = 24;
    const LN_TEXT: u32 = 20;

    /// Two 15-column marker blocks per line, lumas walking a cyclic Gray
    /// path on a 3×3 grid ordered so that lines *five* apart sit adjacent
    /// on the cycle: exactly one block changes between them, and
    /// (15/200) · CHROME_CLIP ≈ 1.8 keeps such a row under the walk's
    /// threshold while the unclipped strip sees the full ≥ 115-level jump
    /// — the same row reads as chrome to the walk and screams at the
    /// verifier. Any two distinct codes differ somewhere by ≥ 115, and
    /// the cycle is nine lines, longer than any hypothesis the sweep can
    /// reach, so every whole-line misalignment fails the strip.
    fn line_marker(line: u32) -> (i32, i32) {
        const GRAY: [(i32, i32); 9] = [(0, 0), (0, 1), (0, 2), (1, 2), (1, 0), (1, 1), (2, 1), (2, 2), (2, 0)];
        let (a, b) = GRAY[((line * 2) % 9) as usize];
        (a * 115, b * 115)
    }

    fn build_lined_page() -> Vec<u8> {
        let mut page = Vec::with_capacity((PAGE_H * W * 4) as usize);
        for y in 0..PAGE_H {
            let (line, r) = (y / LN_PITCH, y % LN_PITCH);
            let (ma, mb) = line_marker(line);
            for x in 0..W {
                let v = if r >= LN_TEXT {
                    230
                } else if (60..75).contains(&x) {
                    ma
                } else if (80..95).contains(&x) {
                    mb
                } else {
                    // Every ninth line is a darker "heading" — the only
                    // rows that ever break the walk on this page.
                    let base = 60 + 24 * (r % 8) as i32;
                    if line % 9 == 0 {
                        base - 45
                    } else {
                        base
                    }
                };
                let v = v as u8;
                page.extend_from_slice(&[v, v, v, 255]);
            }
        }
        page
    }

    /// A chromeless viewport: the page slice itself.
    fn render_bare(page: &[u8], pos: u32) -> Frame {
        let stride = (W * 4) as usize;
        Frame {
            bgra: page[pos as usize * stride..(pos + VIEW_H) as usize * stride].to_vec(),
            width: W,
            height: VIEW_H,
        }
    }

    #[test]
    fn lined_text_freezes_the_chrome_an_honest_pair_saw() {
        let page = build_lined_page();
        let mut st = Stitcher::new(render_bare(&page, 0));

        // A two-line step first: marker codes two lines apart differ, so
        // the walk stops at once (line 0 is a heading; only line 9's
        // trailing background rows read as footer) and the pair freezes
        // an honest, near-zero estimate for the chromeless page.
        assert_eq!(append_dy(&mut st, render_bare(&page, 48)), 48);
        assert!(st.chrome_locked);
        assert_eq!((st.header, st.footer), (0, 4));

        // Five-line steps from here: each pair's own walk reads dozens of
        // content rows as chrome, and every one of those readings is
        // discarded — the frozen estimate keeps the band wide enough that
        // the true dy stays expressible in-band.
        let mut prev = 48;
        for pos in [168u32, 288, 408, 528, 648, 768, 888] {
            assert_eq!(append_dy(&mut st, render_bare(&page, pos)), pos - prev, "step to {pos}");
            assert_eq!((st.header, st.footer), (0, 4), "chrome inflated at {pos}");
            prev = pos;
        }
        assert_eq!(append_dy(&mut st, render_bare(&page, 960)), 72);
        for _ in 0..2 {
            assert_eq!(append_dy(&mut st, render_bare(&page, 960)), 0);
        }

        let composite = st.finish();
        assert_eq!(composite.quality, Quality::Exact);
        assert_eq!(composite.height, PAGE_H);
        // The whole page, byte-exact: nothing the over-reading walks saw
        // ever moved a seam.
        assert_same_image(&composite.rgba, &page);
    }

    #[test]
    fn an_over_read_first_pair_still_measures_via_the_strip_scan() {
        let page = build_lined_page();
        // Framed so the nearest heading sits lines away from both edges:
        // on the first five-line step the walk reads 72 header and 28
        // footer rows of plain content as chrome, and the 140-row band
        // that leaves tops out at dy = 108 — the true 120 px step is not
        // a representable hypothesis in-band.
        let mut st = Stitcher::new(render_bare(&page, 24));
        assert_eq!(append_dy(&mut st, render_bare(&page, 144)), 120);
        assert!(st.chrome_locked);
        assert_eq!((st.header, st.footer), (72, 28));

        // The frozen over-read keeps the band too narrow for every later
        // five-line step too, so each one rides the scan — and the seams
        // still assemble losslessly, because the walk only over-counts:
        // every seam sits in rows that translate with the content.
        let mut prev = 144;
        for pos in [264u32, 384, 504, 624, 744, 864] {
            assert_eq!(append_dy(&mut st, render_bare(&page, pos)), pos - prev, "step to {pos}");
            prev = pos;
        }
        assert_eq!(append_dy(&mut st, render_bare(&page, 960)), 96);
        for _ in 0..2 {
            assert_eq!(append_dy(&mut st, render_bare(&page, 960)), 0);
        }
        assert_eq!((st.header, st.footer), (72, 28));

        let composite = st.finish();
        assert_eq!(composite.quality, Quality::Exact);
        assert_eq!(composite.height, PAGE_H - 24);
        // Byte-exact from the first captured row down: an over-read costs
        // extra work, never rows.
        assert_same_image(&composite.rgba, &page[24 * (W as usize) * 4..]);
    }

    #[test]
    fn registration_failure_after_a_verified_step_still_holds() {
        let page = build_page();
        let mut st = Stitcher::new(render(&page, 0));
        assert_eq!(append_dy(&mut st, render(&page, 130)), 130);

        // A frame unrelated to anything before it: per-pixel random, so
        // its profile has healthy variance but correlates with nothing,
        // and far more of it changed than any bounded animation. A
        // verified step behind it earns no guess — the frame is held and
        // the reference stays where it is.
        let mut rng = Rng::new(0x9e37_79b9);
        let mut garbage = blank(0);
        for px in garbage
            .bgra
            .as_chunks_mut::<4>()
            .0
            .iter_mut()
        {
            let v = rng.below(256) as u8;
            px[..3].copy_from_slice(&[v, v, v]);
        }
        assert!(matches!(st.append(garbage), AppendResult::Hold));
        assert_eq!(st.frames(), 2);

        let composite = st.finish();
        // The held frame contributed nothing; ending on it means the
        // composite stops short of what was on screen.
        assert_eq!(composite.quality, Quality::Partial);
        assert_eq!(composite.height, VIEW_H + 130);
    }

    /// An animated block mid-viewport: contents are a pure function of
    /// `phase`, so consecutive frames differ inside the block and nowhere
    /// else. It spans the verification strip's rows and most of the
    /// matching band's columns — enough churn to defeat the NCC gate and
    /// the strip check both — while staying under [`MOVED_FRACTION_MIN`]
    /// of the content band.
    fn paint_animation(frame: &mut Frame, phase: u64) {
        let mut rng = Rng::new(0xA111_0000 + phase);
        let stride = frame.stride();
        for y in ANIMATED_ROWS {
            for x in 60..240usize {
                let v = rng.below(256) as u8;
                let i = y * stride + x * 4;
                frame.bgra[i..i + 3].copy_from_slice(&[v, v, v]);
            }
        }
    }

    /// Viewport rows [`paint_animation`] churns.
    const ANIMATED_ROWS: Range<usize> = 100..150;

    #[test]
    fn an_animated_block_at_the_page_bottom_still_ends_via_zero_dy() {
        // Scroll a page to its bottom, then keep wheeling while a
        // video/GIF plays in the viewport. The page no longer moves, but
        // every consecutive pair differs inside the animation, so plain
        // registration fails; the did-not-move hypothesis is what turns
        // each of those failures into the `dy == 0` the driver's end
        // detection needs, instead of holds that would stop the run at
        // the driver's cap with the bottom "unfinished".
        let page = build_page();
        let positions = [130u32, 260, 390, 520, 650, 780, 910, BOTTOM];
        let mut st = Stitcher::new(render(&page, 0));
        let mut prev = 0;
        for pos in positions {
            assert_eq!(append_dy(&mut st, render(&page, pos)), pos - prev, "step to {pos}");
            prev = pos;
        }

        // Bottom reached; the animation churns on. Every append must
        // report dy == 0 so the driver's end detection (two consecutive
        // zeros) fires — termination by dy == 0, not by the frame, height
        // or time caps.
        let animated = |phase| {
            let mut frame = render(&page, BOTTOM);
            paint_animation(&mut frame, phase);
            frame
        };
        for phase in 0..4 {
            assert_eq!(append_dy(&mut st, animated(phase)), 0, "animated frame at phase {phase}");
        }

        // Nothing was appended for the animated frames: the composite is
        // the exact reconstruction, not the bottom screenful duplicated
        // four more times. The block itself shows whichever phase the last
        // verified look at the bottom caught, as a still of a playing video
        // would.
        assert_eq!(st.height(), HDR + PAGE_H + FTR);
        let composite = st.finish();
        assert_eq!(composite.quality, Quality::Exact);
        let stride = (W * 4) as usize;
        let block = (BOTTOM as usize + ANIMATED_ROWS.start) * stride..(BOTTOM as usize + ANIMATED_ROWS.end) * stride;
        let mut expected = expected_composite(&page, BOTTOM);
        expected[block.clone()].copy_from_slice(&composite.rgba[block.clone()]);
        assert_same_image(&composite.rgba, &expected);
        assert!(
            (0..4).any(
                |phase| composite.rgba[block.clone()] == animated(phase).bgra[ANIMATED_ROWS.start * stride..ANIMATED_ROWS.end * stride]
            ),
            "the animated block is not any phase that was on screen"
        );
    }

    #[test]
    fn a_persistently_unverifiable_stream_only_ever_holds() {
        // Frames of pure noise: nearly every row reads as moved, so the
        // did-not-move hypothesis correctly rejects them, yet nothing ever
        // verifies. Every one must be held — an unverified seam never
        // reaches the composite — and it is the driver's consecutive-hold
        // cap that ends such a stream, keeping everything verified so far.
        let page = build_page();
        let mut st = Stitcher::new(render(&page, 0));
        assert_eq!(append_dy(&mut st, render(&page, 130)), 130);

        let mut rng = Rng::new(0x0dd_ba11);
        let mut garbage = || {
            let mut f = blank(0);
            for px in f.bgra.as_chunks_mut::<4>().0.iter_mut() {
                let v = rng.below(256) as u8;
                px[..3].copy_from_slice(&[v, v, v]);
            }
            f
        };
        for i in 0..4 {
            assert!(matches!(st.append(garbage()), AppendResult::Hold), "hold #{i}");
        }

        // Holding discards nothing already verified, and adds nothing
        // unverified: the composite is exactly the two registered frames,
        // disclosed as stopping short.
        assert_eq!(st.frames(), 2);
        let composite = st.finish();
        assert_eq!(composite.quality, Quality::Partial);
        assert_eq!(composite.height, VIEW_H + 130);
    }

    #[test]
    fn a_malformed_frame_fails() {
        let page = build_page();
        let mut st = Stitcher::new(render(&page, 0));
        let narrow = Frame {
            bgra: vec![0; ((W - 1) * VIEW_H * 4) as usize],
            width: W - 1,
            height: VIEW_H,
        };
        assert!(matches!(st.append(narrow), AppendResult::Failed));
    }

    #[test]
    fn finish_swaps_channels() {
        let st = Stitcher::new(Frame {
            bgra: vec![1, 2, 3, 255],
            width: 1,
            height: 1,
        });
        assert_eq!(st.finish().rgba, vec![3, 2, 1, 255]);
    }

    // ── Fixed sidebars ─────────────────────────────────────────────────
    //
    // A menu pinned to the left of the viewport and a narrow panel pinned
    // to the right, while the page scrolls between them. Both span the
    // whole content band, so no row band describes them: every seam would
    // carry a slice of each.

    /// The left sidebar is columns `[0, SIDEBAR)`: it reaches past the left
    /// matching margin (50), as a real one does.
    const SIDEBAR: usize = 90;
    /// The right panel is columns `[PANEL, W)`, inside the right margin.
    const PANEL: usize = 270;
    const SIDEBAR_BG: u8 = 20;

    /// Sidebar pixel at viewport row `y`: background, with 12-row "menu
    /// entries" every 36 rows in the text columns of each side. Entries
    /// cover a third of the rows, so the background is each column's most
    /// common color.
    fn sidebar_pixel(y: usize, x: usize) -> u8 {
        let text = (10..80).contains(&x) || (278..292).contains(&x);
        if text && (y / 12).is_multiple_of(3) {
            150 + ((x * 3 + y * 5) % 60) as u8
        } else {
            SIDEBAR_BG
        }
    }

    fn render_with_sidebars(page: &[u8], pos: u32) -> Frame {
        let mut frame = render(page, pos);
        let stride = frame.stride();
        for y in HDR as usize..(VIEW_H - FTR) as usize {
            for x in (0..SIDEBAR).chain(PANEL..W as usize) {
                let v = sidebar_pixel(y, x);
                frame.bgra[y * stride + x * 4..][..3].copy_from_slice(&[v, v, v]);
            }
        }
        frame
    }

    /// Document rows of [`build_gapped_page`] that are blank.
    const GAP: Range<u32> = 300..370;

    /// [`build_page`] with a blank band in it: the gap between two rows of
    /// thumbnails, where a verification strip finds nothing to compare.
    fn build_gapped_page() -> Vec<u8> {
        let mut page = build_page();
        let stride = (W * 4) as usize;
        for px in page[GAP.start as usize * stride..GAP.end as usize * stride]
            .as_chunks_mut::<4>()
            .0
        {
            *px = [128, 128, 128, 255];
        }
        page
    }

    #[test]
    fn fixed_sidebars_are_drawn_once_and_never_break_registration() {
        let page = build_gapped_page();
        let mut st = Stitcher::new(render_with_sidebars(&page, 0));
        let mut prev = 0;
        for pos in [100u32, 190, 280, 370, 460, 550, 640, 730, 820, 910, BOTTOM] {
            let cur = render_with_sidebars(&page, pos);
            if pos == 280 {
                // The trap: a 90-row step after a 90-row step leaves the
                // middle of the overlap (viewport rows 56..104) on the blank
                // gap, where only the sidebar has anything to compare — and
                // the sidebar disagrees at the true displacement, because it
                // did not move. Counted in, it fails a correct match.
                let dy = (pos - prev) as usize;
                let middle = 56..104;
                assert!(
                    (GAP.start..GAP.end).contains(&(pos + middle.start as u32 - HDR))
                        && (GAP.start..GAP.end).contains(&(pos + middle.end as u32 - HDR)),
                    "the strip's middle must land on the gap"
                );
                let matching = [(st.c0, st.c1)];
                let with_sidebar: f32 = middle
                    .clone()
                    .map(|y| row_mad(&st.reference, y + dy, &cur, y, &matching, i32::MAX))
                    .sum::<f32>()
                    / middle.len() as f32;
                assert!(
                    with_sidebar > VERIFY_MAD_MAX,
                    "the decoy failed: the sidebar alone does not fail the true dy ({with_sidebar})"
                );
            }
            assert_eq!(append_dy(&mut st, cur), pos - prev, "step to {pos}");
            prev = pos;
        }
        for _ in 0..2 {
            assert_eq!(append_dy(&mut st, render_with_sidebars(&page, BOTTOM)), 0);
        }

        let composite = st.finish();
        assert_eq!(composite.quality, Quality::Exact);
        assert_eq!(composite.height, HDR + PAGE_H + FTR);

        // The page whole, with each pinned column drawn the way a full-page
        // render draws it: as the first screen showed it, then its
        // background, then the footer.
        let mut expected = expected_composite(&page, BOTTOM);
        let first_screen = render_with_sidebars(&page, 0);
        let stride = (W * 4) as usize;
        let screen_end = (VIEW_H - FTR) as usize;
        for y in 0..composite.height as usize - FTR as usize {
            for x in (0..SIDEBAR).chain(PANEL..W as usize) {
                let i = y * stride + x * 4;
                let px = if y < screen_end {
                    first_screen.bgra[i..i + 4]
                        .try_into()
                        .unwrap()
                } else {
                    [SIDEBAR_BG, SIDEBAR_BG, SIDEBAR_BG, 255]
                };
                expected[i..i + 4].copy_from_slice(&px);
            }
        }
        assert_same_image(&composite.rgba, &expected);
    }

    #[test]
    fn fixed_bands_reach_the_last_fixed_column_from_each_edge() {
        let fixed = ColumnVotes {
            changed_in_place: 0,
            broke_with_scroll: 40,
        };
        let scrolls = ColumnVotes {
            changed_in_place: 40,
            broke_with_scroll: 0,
        };
        let blank = ColumnVotes::default();
        // A scrollbar: its thumb moved, which agrees with neither hypothesis.
        let mixed = ColumnVotes {
            changed_in_place: 30,
            broke_with_scroll: 30,
        };

        // Margin, sidebar, gutter | content with a blank column | panel,
        // scrollbar. Undecided columns are passed on the way in from an
        // edge, but a band ends at its last fixed column.
        let bands = fixed_bands(&[blank, fixed, fixed, blank, scrolls, blank, scrolls, fixed, mixed]).unwrap();
        assert_eq!((bands.left, bands.right), (3, 7));
        // Nothing scrolls: there is no page for anything to be fixed beside.
        assert!(fixed_bands(&[fixed, blank, fixed]).is_none());
        // Nothing fixed: nothing to draw.
        assert!(fixed_bands(&[blank, scrolls, mixed]).is_none());
    }

    // ── Content that fades in ──────────────────────────────────────────

    /// The viewport at `pos` on a page whose content fades in as it is
    /// scrolled into view: rows the previous look (at `prev`) did not show
    /// are drawn at a third of their contrast, as an image still fading in
    /// or a placeholder still waiting for its image is.
    fn render_fading(page: &[u8], pos: u32, prev: u32) -> Frame {
        let mut frame = render(page, pos);
        let stride = frame.stride();
        let revealed = (prev + C_LEN).saturating_sub(pos) + HDR;
        for y in revealed as usize..(VIEW_H - FTR) as usize {
            for b in frame.bgra[y * stride..(y + 1) * stride]
                .iter_mut()
                .enumerate()
                .filter(|(i, _)| i % 4 != 3)
                .map(|(_, b)| b)
            {
                *b = 100 + *b / 3;
            }
        }
        frame
    }

    #[test]
    fn content_still_fading_in_is_taken_from_a_later_frame() {
        // At 60 rows a step, halfway between two frames' centers is above
        // the rows the earlier one revealed; at 70 it falls among them, and
        // only the rule against taking a row from the frame that revealed
        // it keeps them out.
        for step in [60u32, 70] {
            let page = build_page();
            let mut st = Stitcher::new(render(&page, 0));
            let mut prev = 0;
            for pos in (step..BOTTOM)
                .step_by(step as usize)
                .chain([BOTTOM])
            {
                let cur = render_fading(&page, pos, prev);
                // The trap: every frame's newly revealed rows are faded, so
                // a stitcher that took rows as they arrived would keep them
                // so.
                assert_ne!(cur.bgra, render(&page, pos).bgra);
                assert_eq!(append_dy(&mut st, cur), pos - prev, "{step}-row steps: step to {pos}");
                prev = pos;
            }
            // The bottom finishes fading in while the driver makes sure the
            // page has ended.
            for _ in 0..2 {
                assert_eq!(append_dy(&mut st, render(&page, BOTTOM)), 0);
            }

            let composite = st.finish();
            assert_eq!(composite.quality, Quality::Exact);
            assert_eq!(composite.height, HDR + PAGE_H + FTR);
            // No faded row anywhere: each came from a frame that had seen it
            // before, and the bottom from the last, settled look.
            assert_same_image(&composite.rgba, &expected_composite(&page, BOTTOM));
        }
    }

    #[test]
    fn a_solid_background_is_one_color_covering_most_of_the_column() {
        let column = |values: &[u8]| Frame {
            bgra: values
                .iter()
                .flat_map(|&v| [v, v, v, 255])
                .collect(),
            width: 1,
            height: values.len() as u32,
        };
        // A sidebar column: background with a few rows of text on it.
        let menu = column(&[20, 20, 180, 20, 175, 20, 20, 20]);
        assert_eq!(solid_background(&menu, 0, 0..8), Some([20, 20, 20, 255]));
        // A gradient: every row its own color, none standing for the rest.
        let gradient = column(&[10, 20, 30, 40, 50, 60, 70, 80]);
        assert_eq!(solid_background(&gradient, 0, 0..8), None);
        // Half is not most.
        let split = column(&[20, 20, 20, 20, 90, 91, 92, 93]);
        assert_eq!(solid_background(&split, 0, 0..8), None);
    }

    #[test]
    fn a_fixed_column_without_a_solid_background_carries_on_as_its_last_row() {
        // One 4-row screen, two columns: a fixed gradient column and a
        // scrolling one, no chrome. The composite is three screens tall.
        let (w, h, height) = (2usize, 4usize, 12usize);
        let frame0 = Frame {
            bgra: (0..h)
                .flat_map(|y| [[10 * y as u8 + 10; 4], [200; 4]])
                .flatten()
                .collect(),
            width: w as u32,
            height: h as u32,
        };
        let mut composite = vec![0u8; height * w * 4];
        let bands = FixedBands {
            left: 1,
            right: w,
        };
        paint_fixed_columns(&mut composite, height, &frame0, 0, 0, &bands);
        let column: Vec<u8> = (0..height)
            .map(|y| composite[y * w * 4])
            .collect();
        // The first screen as it was, then its last row continued — not
        // whichever gradient step a vote of colors happened to pick.
        assert_eq!(column, [10, 20, 30, 40, 40, 40, 40, 40, 40, 40, 40, 40]);
        // The scrolling column is not touched.
        assert!((0..height).all(|y| composite[y * w * 4 + 4] == 0));
    }
}
