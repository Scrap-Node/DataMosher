import { FRAME } from '../core/api';
import type { FrameRange } from '../core/sequence';
import type { ViewWindow } from '../core/view-window';

/** Les couleurs de la timeline, lues dans les jetons de la lib. */
export interface TimelineColors {
  inter: string;
  key: string;
  duplicated: string;
  deleted: string;
  deletedStroke: string;
  bent: string;
  current: string;
  pasted: string;
  selection: string;
}

/** Ce que la timeline montre en plus des frames : la sélection et les points de collage. */
export interface TimelineMarks {
  selection: FrameRange;
  pastes: { after: number; total: number }[];
}

/**
 * Prépare un canvas à la taille de son élément, en pixels physiques : sans ça,
 * le tracé serait flou sur un écran Retina.
 */
export function prepare(
  canvas: HTMLCanvasElement,
): { ctx: CanvasRenderingContext2D; w: number; h: number } | null {
  const ctx = canvas.getContext('2d');
  if (!ctx) return null;
  const dpr = window.devicePixelRatio || 1;
  const rect = canvas.getBoundingClientRect();
  const w = Math.max(1, Math.floor(rect.width));
  const h = Math.max(1, Math.floor(rect.height));
  canvas.width = w * dpr;
  canvas.height = h * dpr;
  ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
  ctx.clearRect(0, 0, w, h);
  return { ctx, w, h };
}

/**
 * Un tic par frame : gris pour une P-frame, cuivre pour une I-frame, plus haut
 * et vert pour une frame dupliquée, bas et barré de rouille pour une frame
 * supprimée. Une frame touchée par une destruction d'octets porte en plus un
 * repère bleu-gris en haut de colonne. Un trait d'encre marque la frame
 * courante. Une plage sélectionnée se teinte en fond ; un collage se marque
 * d'un trait vert entre deux tics, à son point d'insertion, avec son nombre
 * de frames quand la place le permet.
 */
export function drawTimeline(
  canvas: HTMLCanvasElement,
  frames: number[],
  current: number,
  view: ViewWindow,
  c: TimelineColors,
  marks: TimelineMarks,
): void {
  const p = prepare(canvas);
  const n = frames.length;
  if (!p || n === 0) return;
  const { ctx, w, h } = p;
  const startIdx = Math.max(0, Math.floor(view.start * n) - 1);
  const endIdx = Math.min(n, Math.ceil(view.end * n) + 1);

  // la sélection en fond, sous les tics ; une seule frame n'est pas une plage
  const { first, last } = marks.selection;
  if (last > first) {
    const x0 = Math.max(0, view.toView(first / n) * w);
    const x1 = Math.min(w, view.toView((last + 1) / n) * w);
    if (x1 > x0) {
      ctx.fillStyle = c.selection;
      ctx.fillRect(x0, 0, x1 - x0, h);
    }
  }

  for (let i = startIdx; i < endIdx; i++) {
    const f = frames[i];
    const x0 = view.toView(i / n) * w;
    const x1 = view.toView((i + 1) / n) * w;
    if (x1 < 0 || x0 > w) continue;
    const bw = Math.max(1, x1 - x0);

    let color = c.inter;
    let barH = h * 0.4;
    if (f & FRAME.keyframe) {
      color = c.key;
      barH = h * 0.7;
    }
    // sous le repère de destruction, en haut de colonne : jamais de chevauchement
    if (f & FRAME.duplicated) {
      color = c.duplicated;
      barH = h * 0.8;
    }
    if (f & FRAME.deleted) {
      color = c.deleted;
      barH = h * 0.3;
    }
    ctx.fillStyle = color;
    ctx.fillRect(x0, h - barH, bw, barH);

    if (f & FRAME.bent) {
      ctx.fillStyle = c.bent;
      ctx.fillRect(x0, 0, bw, Math.max(1, h * 0.12));
    }
    if (f & FRAME.deleted) {
      ctx.strokeStyle = c.deletedStroke;
      ctx.lineWidth = Math.max(1, bw * 0.8);
      ctx.beginPath();
      ctx.moveTo(x0, h * 0.15);
      ctx.lineTo(x0 + bw, h * 0.85);
      ctx.stroke();
    }
  }

  drawPasteMarks(ctx, marks.pastes, n, view, w, h, c.pasted);

  const x = view.toView((current + 0.5) / n) * w;
  if (x >= -2 && x <= w + 2) {
    ctx.fillStyle = c.current;
    ctx.fillRect(Math.max(0, x - 1), 0, 2, h);
  }
}

/**
 * Un collage joue entre la frame `after` et la suivante : un trait vert à cette
 * frontière, coiffé d'un petit triangle, et « +N » à sa droite tant qu'il ne
 * mord pas sur la marque suivante.
 */
function drawPasteMarks(
  ctx: CanvasRenderingContext2D,
  pastes: TimelineMarks['pastes'],
  n: number,
  view: ViewWindow,
  w: number,
  h: number,
  color: string,
): void {
  if (pastes.length === 0) return;
  ctx.fillStyle = color;
  ctx.font = `600 10px ${getComputedStyle(ctx.canvas).fontFamily || 'sans-serif'}`;
  ctx.textBaseline = 'top';
  const xs = pastes.map((p) => view.toView((p.after + 1) / n) * w);
  for (let i = 0; i < pastes.length; i++) {
    const x = xs[i];
    if (x < -40 || x > w + 2) continue;
    ctx.fillRect(x - 1, 0, 2, h);
    ctx.beginPath();
    ctx.moveTo(x - 4, 0);
    ctx.lineTo(x + 4, 0);
    ctx.lineTo(x, 5);
    ctx.closePath();
    ctx.fill();

    const label = `+${pastes[i].total}`;
    const room = (i + 1 < xs.length ? xs[i + 1] : w) - x - 6;
    if (ctx.measureText(label).width <= room) ctx.fillText(label, x + 3, 2);
  }
}

/**
 * La mini-carte : toute la vidéo d'un coup d'œil. Seules les frames qui
 * comptent y figurent : I-frames, supprimées, dupliquées, et les points de
 * collage, sur toute la hauteur.
 */
export function drawOverview(
  canvas: HTMLCanvasElement,
  frames: number[],
  c: TimelineColors,
  pastes: TimelineMarks['pastes'],
): void {
  const p = prepare(canvas);
  const n = frames.length;
  if (!p || n === 0) return;
  const { ctx, w, h } = p;
  for (let i = 0; i < n; i++) {
    const f = frames[i];
    let color: string | null = null;
    if (f & FRAME.keyframe) color = c.key;
    if (f & FRAME.duplicated) color = c.duplicated;
    if (f & FRAME.deleted) color = c.deleted;
    if (!color) continue;
    ctx.fillStyle = color;
    ctx.fillRect((i / n) * w, h * 0.25, Math.max(1, w / n), h * 0.5);
  }
  ctx.fillStyle = c.pasted;
  for (const paste of pastes) ctx.fillRect(((paste.after + 1) / n) * w - 1, 0, 2, h);
}
