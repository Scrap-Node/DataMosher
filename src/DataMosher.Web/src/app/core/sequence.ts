import { FRAME, type Clip, type Insertion, type MoshState } from './api';

/** Ce que le front sait du montage : les drapeaux par frame, les duplications et les collages. */
export type Montage = Pick<MoshState, 'frames' | 'duplicates' | 'insertions'>;

/** Une plage de la timeline, bornes comprises. */
export interface FrameRange {
  first: number;
  last: number;
}

/** Une place sur la timeline : une frame, et le rang parmi celles qui jouent à cet endroit. */
export interface Place {
  frame: number;
  slot: number;
}

/** Occurrences propres d'une frame dans la sortie : 0 si supprimée, N si dupliquée ×N, sinon 1. */
export function ownCount(m: Montage, frame: number): number {
  const flags = m.frames[frame] ?? 0;
  if (flags & FRAME.deleted) return 0;
  if (flags & FRAME.duplicated) return m.duplicates[frame] ?? 1;
  return 1;
}

/** Les collages qui jouent après une frame, dans l'ordre. */
export function pastesAfter(m: Montage, frame: number): Insertion[] {
  return m.insertions.filter((p) => p.after === frame);
}

/** Les frames d'une copie d'un collage, sans ses I-frames s'il les laisse de côté. */
export function pastedFrames(m: Montage, paste: Insertion): number[] {
  const frames: number[] = [];
  for (let f = paste.first; f < paste.first + paste.count; f++) {
    if (paste.pFramesOnly && (m.frames[f] ?? 0) & FRAME.keyframe) continue;
    frames.push(f);
  }
  return frames;
}

/**
 * Les frames sources qui jouent à une position de la timeline, dans l'ordre :
 * ses occurrences propres, puis ce qui est collé après elle. Vide pour une
 * frame supprimée que rien ne suit. Le rang d'une frame dans cette liste est
 * le `slot` que le serveur attend pour son aperçu.
 */
export function sourcesAt(m: Montage, frame: number): number[] {
  const sources: number[] = [];
  for (let i = ownCount(m, frame); i > 0; i--) sources.push(frame);
  for (const paste of pastesAfter(m, frame)) {
    const copy = pastedFrames(m, paste);
    for (let t = 0; t < paste.times; t++) for (const f of copy) sources.push(f);
  }
  return sources;
}

/**
 * Image par image : d'abord les frames qui jouent à la même position (copies
 * d'une duplication, frames collées), puis la position voisine. En reculant,
 * on arrive sur la dernière frame qui joue à la position précédente.
 */
export function step(m: Montage, at: Place, delta: number): Place {
  const n = m.frames.length;
  if (delta > 0) {
    if (at.slot + 1 < sourcesAt(m, at.frame).length) return { frame: at.frame, slot: at.slot + 1 };
    return at.frame + 1 < n ? { frame: at.frame + 1, slot: 0 } : at;
  }
  if (delta < 0) {
    if (at.slot > 0) return { frame: at.frame, slot: at.slot - 1 };
    if (at.frame === 0) return at;
    return { frame: at.frame - 1, slot: Math.max(0, sourcesAt(m, at.frame - 1).length - 1) };
  }
  return at;
}

/**
 * L'image d'un clip où commencer la lecture : celle de la place demandée, ou
 * à défaut ce qui joue à cette position ou après (une frame supprimée laisse
 * jouer la suivante), ou le début du clip.
 */
export function clipIndex(clip: Pick<Clip, 'positions' | 'slots'>, at: Place): number {
  let fallback = -1;
  for (let i = 0; i < clip.positions.length; i++) {
    if (clip.positions[i] === at.frame && clip.slots[i] === at.slot) return i;
    if (fallback < 0 && clip.positions[i] >= at.frame) fallback = i;
  }
  return Math.max(0, fallback);
}

/** Les points de collage, chacun avec le nombre de frames collées après lui. */
export function pasteMarks(m: Montage): { after: number; total: number }[] {
  const totals = new Map<number, number>();
  for (const p of m.insertions) totals.set(p.after, (totals.get(p.after) ?? 0) + p.total);
  return [...totals].map(([after, total]) => ({ after, total })).sort((a, b) => a.after - b.after);
}

/** Nombre de frames d'une plage, et combien sont des I-frames. */
export function describeRange(m: Montage, range: FrameRange): { count: number; keyframes: number } {
  let keyframes = 0;
  for (let f = range.first; f <= range.last; f++)
    if ((m.frames[f] ?? 0) & FRAME.keyframe) keyframes++;
  return { count: range.last - range.first + 1, keyframes };
}
