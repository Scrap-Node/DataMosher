import { FRAME } from '../core/api';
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
 * courante.
 */
export function drawTimeline(
  canvas: HTMLCanvasElement,
  frames: number[],
  current: number,
  view: ViewWindow,
  c: TimelineColors,
): void {
  const p = prepare(canvas);
  const n = frames.length;
  if (!p || n === 0) return;
  const { ctx, w, h } = p;
  const startIdx = Math.max(0, Math.floor(view.start * n) - 1);
  const endIdx = Math.min(n, Math.ceil(view.end * n) + 1);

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

  const x = view.toView((current + 0.5) / n) * w;
  if (x >= -2 && x <= w + 2) {
    ctx.fillStyle = c.current;
    ctx.fillRect(Math.max(0, x - 1), 0, 2, h);
  }
}

/**
 * La mini-carte : toute la vidéo d'un coup d'œil. Seules les frames qui
 * comptent y figurent : I-frames, supprimées, dupliquées.
 */
export function drawOverview(canvas: HTMLCanvasElement, frames: number[], c: TimelineColors): void {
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
}
