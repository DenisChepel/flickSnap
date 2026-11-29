//! Scanning sweep and selectable OCR result panel.
//!
//! The band was a fragment shader with a gaussian falloff and a rounded-rect
//! clip. egui has neither a scissor nor a shader here, so it is built as a
//! horizontal strip mesh instead: one row per sample across the band's
//! visible width, each row's x-extent the selection's rounded chord at that
//! height intersected with this monitor, each row's vertex alpha the
//! gaussian. Clamping the row edges rather than clipping them is what makes
//! two hosts tile a seam exactly.
//!
//! The geometry is authored in virtual-desktop physical pixels and converted
//! per host by [`Local`], because everything here can straddle a seam and a
//! straddling shape must come out the same physical size on both sides.

use std::sync::Arc;
use std::time::Instant;

use egui::{Color32, Context, FontId, Mesh, Painter, Shape};

use crate::interaction::OcrState;
use crate::ocr::{anim, OcrOutcome};
use crate::ui::components::panel::{
    theme::{self, tokens},
    widgets,
};
use crate::ui::components::{InputCtx, Local};
use crate::ui::egui_host::REPAINT_FLOOR;
use crate::ui::shared::{aabb_intersects, UiMonitor};
use flicksnap_shared::geometry::{RectExt, ScreenRect, ScreenRectF};

/// Peak opacity of the sweep band.
pub const SWEEP_ALPHA: f32 = 0.30;
/// Rows sampled across the band's visible width (±3.5σ). The band is a
/// smooth gradient over about a tenth of the region's height, so this is
/// far more than enough for the alpha ramp to read as continuous.
const ROWS: usize = 32;
/// Extra row pitch inside the corner arcs, where the chord curves and a
/// straight edge between two far-apart rows would cut the curve.
const CORNER_ROW_PX: f32 = 2.0;

/// What this host draws of the OCR overlay. The region and the radius are
/// virtual-desktop physical pixels, as every straddling overlay's are.
#[derive(Clone)]
pub struct OcrInputs {
    pub region: ScreenRect,
    /// The selection's corner radius in physical px, 0 for square. The
    /// region IS the frozen selection, so the band stops at the same curve
    /// the desktop pass draws the border around.
    pub radius: f32,
    pub phase: Phase,
}

/// The two phases that draw anything. `Retracting` and `Idle` do not: the
/// only exit animation is the region's colour fade, which belongs to the
/// desktop pass.
#[derive(Clone)]
pub enum Phase {
    Scanning { anchor: Instant },
    Lifted { req: u64, outcome: Arc<OcrOutcome> },
}

impl PartialEq for OcrInputs {
    /// Never the recognised text itself: `req` is unique within the cycle,
    /// so two inputs carrying the same request carry the same outcome, and
    /// comparing thousands of glyphs per host per tick would not.
    fn eq(&self, o: &Self) -> bool {
        self.region == o.region
            && self.radius == o.radius
            && match (&self.phase, &o.phase) {
                (
                    Phase::Scanning {
                        anchor: a,
                    },
                    Phase::Scanning {
                        anchor: b,
                    },
                ) => a == b,
                (
                    Phase::Lifted {
                        req: ra,
                        ..
                    },
                    Phase::Lifted {
                        req: rb,
                        ..
                    },
                ) => ra == rb,
                _ => false,
            }
    }
}

/// Scanning may span displays. The result uses the same monitor as the OCR tray.
pub fn inputs(index: usize, monitor: &UiMonitor, c: &InputCtx<'_>) -> Option<OcrInputs> {
    let mon = monitor.bounds.to_f32();
    let radius = c.input.selection_radius.max(0.0);
    match &c.input.ocr {
        OcrState::Scanning {
            anchor,
            region,
            ..
        } => aabb_intersects(region.to_f32(), mon).then_some(OcrInputs {
            region: *region,
            radius,
            phase: Phase::Scanning {
                anchor: *anchor,
            },
        }),
        OcrState::Lifted {
            req,
            region,
            outcome,
        } => (result_host(c.monitors, *region) == Some(index)).then(|| OcrInputs {
            region: *region,
            radius,
            phase: Phase::Lifted {
                req: *req,

                outcome: outcome.clone(),
            },
        }),
        OcrState::Idle
        | OcrState::Retracting {
            ..
        } => None,
    }
}

pub fn result_host(monitors: &[UiMonitor], region: ScreenRect) -> Option<usize> {
    let monitor = crate::ui::shared::pick_monitor_containing_center(monitors, region)?;
    monitors
        .iter()
        .position(|m| m.bounds == monitor.bounds)
}

pub fn text_id(req: u64) -> egui::Id {
    egui::Id::unique(("ocr-text", req))
}

fn popup_id(req: u64) -> egui::Id {
    egui::Id::unique(("ocr-popup", req))
}

pub fn popup_bounds(ctx: &Context, req: u64) -> Option<egui::Rect> {
    ctx.data(|data| data.get_temp(popup_id(req).with("bounds")))
}

const GAP: f32 = 10.0;
const PAD: f32 = 12.0;
const HEADER_HEIGHT: f32 = tokens::KEY_TILE;
const SECTION_GAP: f32 = 8.0;
const TEXT_INSET: f32 = 8.0;
const BODY_OFFSET: f32 = HEADER_HEIGHT + 2.0 * SECTION_GAP + tokens::DIVIDER.width;
const TEXT_SIZE: f32 = 14.0;
const EXPANDED_WIDTH: f32 = 820.0;
const EXPANDED_HEIGHT: f32 = 580.0;

fn layout_text(ctx: &Context, text: &str, width: f32, color: Color32) -> Arc<egui::Galley> {
    let job = egui::text::LayoutJob::simple(text.to_owned(), FontId::proportional(TEXT_SIZE), color, width.max(1.0));
    ctx.fonts_mut(|fonts| fonts.layout_job(job))
}

fn visible_text_height(galley: &egui::Galley) -> f32 {
    if galley.mesh_bounds.is_positive() {
        galley.mesh_bounds.bottom()
    } else {
        galley.size().y
    }
}

fn place_popup(screen: egui::Rect, selection: egui::Rect, tray: Option<egui::Rect>, size: egui::Vec2) -> egui::Rect {
    use egui::{pos2, Rect};

    let size = size.min(screen.size());
    let at = |x, y| {
        let min = pos2(x, y).clamp(screen.min, screen.max - size);
        Rect::from_min_size(min, size)
    };
    let candidates = [
        at(selection.right() + GAP, selection.top()),
        at(selection.left() - size.x - GAP, selection.top()),
        at(selection.left(), selection.bottom() + GAP),
        at(selection.left(), selection.top() - size.y - GAP),
    ];
    if let Some(rect) = candidates
        .into_iter()
        .find(|rect| !rect.intersects(selection) && tray.is_none_or(|tray| !rect.intersects(tray.expand(4.0))))
    {
        return rect;
    }

    let center = screen.center() - size / 2.0;
    let Some(tray) = tray.filter(|tray| at(center.x, center.y).intersects(tray.expand(4.0))) else {
        return at(center.x, center.y);
    };
    // The tray stays usable even when the popup covers part of the selection.
    let tray = tray.expand(GAP).intersect(screen);
    let area = outside_tray(screen, tray)
        .into_iter()
        .max_by(|a, b| {
            let area_a = a.size().min(size);
            let area_b = b.size().min(size);
            (area_a.x * area_a.y).total_cmp(&(area_b.x * area_b.y))
        })
        .unwrap_or(screen);
    Rect::from_center_size(area.center(), size.min(area.size()))
}

fn outside_tray(screen: egui::Rect, tray: egui::Rect) -> [egui::Rect; 4] {
    use egui::{pos2, Rect};

    [
        Rect::from_min_max(screen.min, pos2(screen.right(), tray.top())),
        Rect::from_min_max(pos2(screen.left(), tray.bottom()), screen.max),
        Rect::from_min_max(screen.min, pos2(tray.left(), screen.bottom())),
        Rect::from_min_max(pos2(tray.right(), screen.top()), screen.max),
    ]
}

fn expanded_space(screen: egui::Rect, selection: egui::Rect, tray: Option<egui::Rect>, compact: egui::Rect) -> (egui::Rect, bool, bool) {
    let grow_left = compact.right() < selection.left();
    let grow_up = compact.bottom() < selection.top();
    let mut space = screen;
    // Keep the compact panel's corner on the side nearest the selection.
    if grow_left {
        space.max.x = compact.right();
    } else {
        space.min.x = compact.left();
    }
    if grow_up {
        space.max.y = compact.bottom();
    } else {
        space.min.y = compact.top();
    }

    if let Some(tray) = tray {
        let tray = tray.expand(4.0).intersect(screen);
        space = outside_tray(screen, tray)
            .into_iter()
            .filter(|area| area.contains_rect(compact))
            .map(|area| area.intersect(space))
            .max_by(|a, b| {
                let usable = |rect: &egui::Rect| rect.width().min(EXPANDED_WIDTH) * rect.height().min(EXPANDED_HEIGHT);
                usable(a).total_cmp(&usable(b))
            })
            .unwrap_or(compact);
    }
    (space, grow_left, grow_up)
}

pub fn show(ctx: &Context, p: &Painter, o: &OcrInputs, monitor: &UiMonitor, tray: Option<ScreenRect>) -> bool {
    let local = Local::of(monitor);
    match &o.phase {
        Phase::Scanning {
            anchor,
        } => {
            let band = anim::sweep_band(anim::scan_phase(anchor.elapsed().as_secs_f32()));
            if let Some(mesh) = sweep_mesh(&sweep_strips(o.region.to_f32(), o.radius, band, monitor.bounds.to_f32()), &local) {
                p.add(Shape::mesh(mesh));
            }
            ctx.request_repaint_after(REPAINT_FLOOR);
            false
        }
        Phase::Lifted {
            req,
            outcome,
        } => {
            let id = popup_id(*req);
            let expanded = ctx.data(|d| {
                d.get_temp::<bool>(id.with("expanded"))
                    .unwrap_or_default()
            });
            let screen = ctx.viewport_rect().shrink(GAP);
            let text_color = Color32::from_rgb(236, 238, 244);
            let text = &outcome.full_text;
            let scale = local.ppp;
            let height_at_width = |width| {
                let inset = 2.0 * (PAD + TEXT_INSET);
                let text_height = visible_text_height(&layout_text(ctx, text, width - inset, text_color));
                ((text_height + BODY_OFFSET + inset) * scale).ceil() / scale
            };
            let selection = local.rect(o.region.to_f32());
            let tray = tray.map(|r| local.rect(r.to_f32()));
            let width = 490.0_f32.min(screen.width());
            let compact = place_popup(screen, selection, tray, egui::vec2(width, height_at_width(width).min(240.0)));
            let rect = if expanded {
                let (mut space, grow_left, grow_up) = expanded_space(screen, selection, tray, compact);
                let width = space.width().min(EXPANDED_WIDTH);
                let height = height_at_width(width)
                    .max(compact.height())
                    .min(EXPANDED_HEIGHT)
                    .min(space.height());
                if grow_left {
                    space.min.x = space.right() - width;
                } else {
                    space.max.x = space.left() + width;
                }
                if grow_up {
                    space.min.y = space.bottom() - height;
                } else {
                    space.max.y = space.top() + height;
                }
                space
            } else {
                compact
            };
            ctx.data_mut(|d| d.insert_temp(id.with("bounds"), rect));

            let mut over_button = false;
            egui::Area::new(id)
                .order(egui::Order::Middle)
                .fixed_pos(rect.min)
                .fade_in(false)
                .constrain(false)
                .show(ctx, |ui| {
                    ui.set_width(rect.width());
                    let frame = theme::tray_frame();
                    // Frame::paint takes its content rectangle, inside the inset and stroke.
                    ui.painter()
                        .add(frame.paint(rect.shrink(tokens::PAD)));
                    ui.set_clip_rect(rect);
                    let inner = rect.shrink(PAD);
                    let header = egui::Rect::from_min_size(inner.min, egui::vec2(inner.width(), HEADER_HEIGHT));
                    ui.scope_builder(
                        egui::UiBuilder::new()
                            .max_rect(header)
                            .layout(egui::Layout::right_to_left(egui::Align::Center)),
                        |ui| {
                            let label = if expanded { "Restore" } else { "Expand" };
                            let button = widgets::text_action(ui, label, id.with("size"), egui::vec2(84.0, HEADER_HEIGHT));
                            over_button = button.contains_pointer();
                            if button.clicked() {
                                ctx.data_mut(|d| d.insert_temp(id.with("expanded"), !expanded));
                                ctx.request_repaint();
                            }
                        },
                    );
                    ui.painter().text(
                        header.left_center(),
                        egui::Align2::LEFT_CENTER,
                        "Recognized text",
                        FontId::new(14.0, crate::ui::fonts::SEMIBOLD.clone()),
                        text_color,
                    );
                    let divider_y = header.bottom() + SECTION_GAP + tokens::DIVIDER.width / 2.0;
                    ui.painter()
                        .hline(inner.x_range(), divider_y, tokens::DIVIDER);
                    let text_box = egui::Rect::from_min_max(egui::pos2(inner.left(), inner.top() + BODY_OFFSET), inner.max);
                    ui.painter()
                        .rect_stroke(text_box, tokens::RADIUS, tokens::DIVIDER, egui::StrokeKind::Inside);
                    let body = text_box.shrink(TEXT_INSET);
                    if body.height() <= 0.0 {
                        return;
                    }
                    ui.scope_builder(egui::UiBuilder::new().max_rect(body), |ui| {
                        ui.set_clip_rect(body.intersect(rect));
                        let draw_text = |ui: &mut egui::Ui| {
                            let mut text = text.as_str();
                            let mut layouter = |ui: &egui::Ui, value: &dyn egui::TextBuffer, width: f32| {
                                layout_text(ui.ctx(), value.as_str(), width, text_color)
                            };
                            ui.add(
                                egui::TextEdit::multiline(&mut text)
                                    .id(text_id(*req))
                                    .font(FontId::proportional(TEXT_SIZE))
                                    .layouter(&mut layouter)
                                    .margin(egui::Margin::ZERO)
                                    .frame(egui::Frame::NONE)
                                    .desired_rows(1)
                                    .desired_width(f32::INFINITY),
                            );
                        };
                        let ink_height = visible_text_height(&layout_text(ctx, text, body.width(), text_color));
                        // For a fitting result the visible last glyph defines the bottom inset.
                        if ink_height <= body.height() + 0.5 / scale {
                            draw_text(ui);
                        } else {
                            egui::ScrollArea::vertical()
                                .max_height(body.height())
                                .min_scrolled_height(0.0)
                                .auto_shrink([false, false])
                                .show(ui, draw_text);
                        }
                    });
                });
            over_button
        }
    }
}

/// One row of the band as `(y, x0, x1, alpha)`, in virtual-desktop physical
/// px, top to bottom.
///
/// Rows are sampled uniformly across the band's visible width, with extra
/// edges through both corner zones so the curved chord is not cut by a
/// straight edge spanning it. Each row's x-extent is the region's rounded
/// chord at that height clamped to `clip`, and the rows themselves are
/// clamped to `clip` vertically — clamped, not cut, so the alpha at the
/// clamped edge is exactly the alpha the neighbouring host computes there
/// and the two tile a seam with no scissor.
pub fn sweep_strips(region: ScreenRectF, radius: f32, band: f32, clip: ScreenRectF) -> Vec<(f32, f32, f32, f32)> {
    let (l, t, r, b) = (region.left(), region.top(), region.right(), region.bottom());
    let (w, h) = (r - l, b - t);
    if w <= 0.0 || h <= 0.0 {
        return Vec::new();
    }
    let rad = radius.clamp(0.0, (w / 2.0).min(h / 2.0));
    // Past 3.5σ the gaussian is under 0.3 % of peak: nothing to draw.
    let (v0, v1) = ((band - 3.5 * anim::SWEEP_SIGMA).max(0.0), (band + 3.5 * anim::SWEEP_SIGMA).min(1.0));
    if v1 <= v0 {
        return Vec::new();
    }
    let (y_lo, y_hi) = ((t + v0 * h).max(clip.top()), (t + v1 * h).min(clip.bottom()));
    if y_hi <= y_lo {
        return Vec::new();
    }

    let mut ys: Vec<f32> = (0..=ROWS)
        .map(|i| t + (v0 + (v1 - v0) * i as f32 / ROWS as f32) * h)
        .collect();
    if rad > 0.0 {
        let mut y = t;
        while y <= t + rad {
            ys.push(y);
            y += CORNER_ROW_PX;
        }
        let mut y = b - rad;
        while y <= b {
            ys.push(y);
            y += CORNER_ROW_PX;
        }
    }
    ys.push(y_lo);
    ys.push(y_hi);
    ys.retain(|y| *y >= y_lo && *y <= y_hi);
    ys.sort_by(f32::total_cmp);
    ys.dedup();

    let chord = |y: f32| {
        let dy = ((y - (t + h / 2.0)).abs() - (h / 2.0 - rad)).max(0.0);
        let inset = rad - (rad * rad - dy * dy).max(0.0).sqrt();
        ((l + inset).max(clip.left()), (r - inset).min(clip.right()))
    };
    let alpha = |y: f32| {
        let dv = (y - t) / h - band;
        SWEEP_ALPHA * (-(dv * dv) / (2.0 * anim::SWEEP_SIGMA * anim::SWEEP_SIGMA)).exp()
    };
    ys.iter()
        .map(|&y| {
            let (x0, x1) = chord(y);
            (y, x0, x1, alpha(y))
        })
        // A row narrower than nothing, or one whose alpha rounds to zero in
        // eight bits, is not worth two triangles.
        .filter(|r| r.2 > r.1 && r.3 * 255.0 >= 0.5)
        .collect()
}

/// Stitch consecutive rows into a quad strip, in this host's points. The
/// vertex colours are premultiplied white, exactly what the old shader
/// wrote, so the interpolation between two rows is the same gradient.
pub fn sweep_mesh(rows: &[(f32, f32, f32, f32)], local: &Local) -> Option<Mesh> {
    let mut m = Mesh::default();
    for w in rows.windows(2) {
        let ((y0, a0, b0, al0), (y1, a1, b1, al1)) = (w[0], w[1]);
        let c0 = Color32::from_white_alpha((al0 * 255.0).round() as u8);
        let c1 = Color32::from_white_alpha((al1 * 255.0).round() as u8);
        let i = m.vertices.len() as u32;
        m.colored_vertex(local.pos(a0, y0), c0);
        m.colored_vertex(local.pos(b0, y0), c0);
        m.colored_vertex(local.pos(a1, y1), c1);
        m.colored_vertex(local.pos(b1, y1), c1);
        m.add_triangle(i, i + 1, i + 2);
        m.add_triangle(i + 1, i + 3, i + 2);
    }
    (!m.indices.is_empty()).then_some(m)
}

/// Every bubble this host can see, laid out and painted.
///
/// Every line is laid out on every pass: egui's galley cache is the cache,
/// and the first Lifted pass — the one with the band still off the top edge
/// and nothing yet revealed — is where the whole page's glyphs enter the
/// atlas, which is why a line below its reveal time is measured before it is
/// skipped.
#[cfg(test)]
mod tests {
    use super::*;
    use crate::interaction::InteractionState;
    use crate::ui::shared::monitor_index_at;

    fn region() -> ScreenRectF {
        ScreenRectF::from_xy_size(100.0, 200.0, 400.0, 300.0)
    }

    /// A clip big enough to hold anything the tests build, so a row is
    /// clamped only where a test asks for it.
    fn wide_clip() -> ScreenRectF {
        ScreenRectF::from_exact(-10_000.0, -10_000.0, 10_000.0, 10_000.0)
    }

    fn monitors() -> [UiMonitor; 2] {
        [
            UiMonitor {
                bounds: ScreenRect::from_xy_size(0, 0, 1920, 1080),
                dpi_scale: 1.0,
                is_primary: true,
            },
            UiMonitor {
                bounds: ScreenRect::from_xy_size(1920, 0, 1920, 1080),
                dpi_scale: 1.0,
                is_primary: false,
            },
        ]
    }

    fn ctx<'a>(input: &'a InteractionState, monitors: &'a [UiMonitor]) -> InputCtx<'a> {
        InputCtx {
            input,
            monitors,
            cursor_index: monitor_index_at(monitors, input.virtual_cursor),
            accent: Color32::RED,
            hovered_monitor_name: None,
        }
    }

    fn outcome() -> Arc<OcrOutcome> {
        Arc::new(OcrOutcome {
            lines: Vec::new(),
            full_text: String::new(),
            text_angle: 0.0,
        })
    }

    /// The band's shape: alpha climbs to the row nearest its centre and
    /// falls away either side, which is the whole of what the old gaussian
    /// fragment did.
    #[test]
    fn sweep_rows_are_monotone_either_side_of_the_band() {
        let rows = sweep_strips(region(), 0.0, 0.5, wide_clip());
        assert!(rows.len() > 8, "{} rows", rows.len());
        let peak = rows
            .iter()
            .enumerate()
            .max_by(|a, b| a.1 .3.total_cmp(&b.1 .3))
            .expect("a peak row")
            .0;
        for w in rows[..=peak].windows(2) {
            assert!(w[1].3 >= w[0].3, "rising side dips at y = {}", w[1].0);
        }
        for w in rows[peak..].windows(2) {
            assert!(w[1].3 <= w[0].3, "falling side climbs at y = {}", w[1].0);
        }
    }

    /// The loop wrap must happen with the band invisible, or every pass
    /// would start and end with a half band popping at an edge.
    #[test]
    fn sweep_is_invisible_at_the_wrap() {
        for phase in [0.0, 1.0] {
            let band = anim::sweep_band(phase);
            let peak = sweep_strips(region(), 0.0, band, wide_clip())
                .iter()
                .map(|r| r.3)
                .fold(0.0f32, f32::max);
            assert!(peak < 0.012 * SWEEP_ALPHA, "phase {phase} shows {peak}");
        }
    }

    /// The rounded selection's chord: rows inside a corner arc are inset on
    /// both sides, rows on the straight part are the region's full width.
    #[test]
    fn corner_rows_are_narrower_than_straight_rows() {
        let r = region();
        let rad = 16.0;
        // A band centred on the very top of the region reaches into the top
        // corner arc.
        let rows = sweep_strips(r, rad, 0.0, wide_clip());
        let top_row = rows.first().expect("rows at the top edge");
        assert!(top_row.1 > r.left(), "the top row is not inset");
        assert!(top_row.2 < r.right(), "the top row is not inset");

        let middle = sweep_strips(r, rad, 0.5, wide_clip());
        for row in &middle {
            assert_eq!((row.1, row.2), (r.left(), r.right()), "a straight row is inset");
        }
    }

    /// Two hosts tile a seam by clamping their rows to their own monitor:
    /// nothing is drawn outside it, and the clamped edge keeps the alpha the
    /// neighbour computes there.
    #[test]
    fn rows_are_clamped_to_the_clip() {
        let r = region();
        let clip = ScreenRectF::from_exact(200.0, 300.0, 400.0, 400.0);
        let rows = sweep_strips(r, 0.0, 0.5, clip);
        assert!(!rows.is_empty());
        for (y, x0, x1, _) in rows {
            assert!(y >= clip.top() && y <= clip.bottom(), "row at {y} escapes the clip");
            assert!(x0 >= clip.left() && x1 <= clip.right(), "row spans {x0}..{x1}");
        }
        // A monitor the band cannot reach draws nothing at all.
        let elsewhere = ScreenRectF::from_exact(2000.0, 0.0, 3000.0, 1000.0);
        assert!(sweep_strips(r, 0.0, 0.5, elsewhere).is_empty());
    }

    #[test]
    fn popup_stays_on_screen_and_clear_of_the_tray() {
        let screen = egui::Rect::from_min_size(egui::pos2(10.0, 10.0), egui::vec2(880.0, 640.0));
        let selection = egui::Rect::from_min_size(egui::pos2(120.0, 100.0), egui::vec2(310.0, 105.0));
        let tray = egui::Rect::from_min_size(egui::pos2(400.0, 340.0), egui::vec2(340.0, 42.0));
        let compact = place_popup(screen, selection, Some(tray), egui::vec2(400.0, 140.0));
        assert!(screen.contains_rect(compact) && !compact.intersects(selection) && !compact.intersects(tray));
        let (space, _, _) = expanded_space(screen, selection, Some(tray), compact);
        assert_eq!(space.min, compact.min);
        assert!(screen.contains_rect(space) && !space.intersects(selection) && !space.intersects(tray));
        assert!(space.contains_rect(compact) && space.height() > compact.height());

        let compact = place_popup(screen, screen, Some(tray), egui::vec2(720.0, 560.0));
        let (space, _, _) = expanded_space(screen, screen, Some(tray), compact);
        assert!(screen.contains_rect(space) && !space.intersects(tray));
        assert!(space.contains_rect(compact) && space.width() >= 200.0 && space.height() >= 200.0);
    }

    #[test]
    fn popup_expands_away_from_the_selection() {
        let screen = egui::Rect::from_min_size(egui::Pos2::ZERO, egui::vec2(1000.0, 700.0));
        let selection = egui::Rect::from_min_max(egui::pos2(750.0, 500.0), screen.max);
        let size = egui::vec2(400.0, 140.0);

        let compact = place_popup(screen, selection, None, size);
        let (space, grow_left, grow_up) = expanded_space(screen, selection, None, compact);
        assert!(grow_left && !grow_up);
        assert_eq!(space.right_top(), compact.right_top());
        assert!(space.width() > compact.width() && !space.intersects(selection));

        let selection = egui::Rect::from_min_max(egui::pos2(200.0, 500.0), egui::pos2(800.0, 660.0));
        let compact = place_popup(screen, selection, None, size);
        let (space, grow_left, grow_up) = expanded_space(screen, selection, None, compact);
        assert!(!grow_left && grow_up);
        assert_eq!(space.left_bottom(), compact.left_bottom());
        assert!(space.height() > compact.height() && !space.intersects(selection));
    }

    #[test]
    fn lifted_panel_stays_on_the_tray_monitor() {
        let m = monitors();
        let mut input = InteractionState::new();
        input.ocr = OcrState::Lifted {
            req: 1,
            region: ScreenRect::from_xy_size(1700, 200, 350, 300),

            outcome: outcome(),
        };
        assert!(inputs(0, &m[0], &ctx(&input, &m)).is_some());
        assert!(inputs(1, &m[1], &ctx(&input, &m)).is_none());
    }
}
