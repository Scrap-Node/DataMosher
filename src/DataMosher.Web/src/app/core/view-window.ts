/** Fenêtre minimale par défaut, pour ne pas zoomer jusqu'à l'absurde. */
export const DEFAULT_MIN_SPAN = 1e-4;

const clamp = (v: number, lo: number, hi: number) => Math.min(hi, Math.max(lo, v));

/**
 * Fenêtre de temps visible, en fractions [0, 1] du signal. Même calcul que
 * `DataGlitchCore.Core.ViewWindow` côté serveur : le front décide du zoom, le
 * serveur recalcule les rendus sur la fenêtre demandée.
 */
export class ViewWindow {
  static readonly full = new ViewWindow(0, 1);

  readonly start: number;
  /**
   * Stockée telle quelle, et non déduite de `end` : sur une fenêtre étroite en
   * fin de fichier, la soustraction perd assez de bits pour repasser sous le
   * minimum et faire dériver le zoom.
   */
  readonly span: number;

  constructor(start: number, end: number) {
    if (end < start) [start, end] = [end, start];
    this.span = clamp(end - start, DEFAULT_MIN_SPAN, 1);
    this.start = clamp(start, 0, 1 - this.span);
  }

  get end(): number {
    return Math.min(1, this.start + this.span);
  }

  get isFull(): boolean {
    return this.span >= 1 - 1e-9;
  }

  /** Facteur de grossissement par rapport au fichier entier. */
  get magnification(): number {
    return this.span <= 0 ? 1 : 1 / this.span;
  }

  /** Fraction du signal → position [0, 1] dans la fenêtre. */
  toView(fraction: number): number {
    return this.span <= 0 ? 0 : (fraction - this.start) / this.span;
  }

  /** Position [0, 1] dans la fenêtre → fraction du signal. */
  toFile(position: number): number {
    return this.start + position * this.span;
  }

  /** Zoome autour d'un point, qui reste sous le pointeur. `factor` > 1 rapproche. */
  zoomAt(anchor: number, factor: number, minSpan = DEFAULT_MIN_SPAN): ViewWindow {
    if (factor <= 0 || Number.isNaN(factor)) return this;
    minSpan = clamp(minSpan, DEFAULT_MIN_SPAN, 1);
    const span = clamp(this.span / factor, minSpan, 1);
    // part de la fenêtre à gauche de l'ancre, conservée après le zoom
    const left = clamp((anchor - this.start) / this.span, 0, 1);
    const start = clamp(anchor - left * span, 0, 1 - span);
    return new ViewWindow(start, start + span);
  }

  /** Fait glisser la fenêtre, sans changer son échelle. */
  panBy(delta: number): ViewWindow {
    const start = clamp(this.start + delta, 0, 1 - this.span);
    return new ViewWindow(start, start + this.span);
  }

  /** Recentre la fenêtre sur un point, sans changer son échelle. */
  centeredOn(fraction: number): ViewWindow {
    const start = clamp(fraction - this.span / 2, 0, 1 - this.span);
    return new ViewWindow(start, start + this.span);
  }

  equals(other: ViewWindow): boolean {
    return other.start === this.start && other.span === this.span;
  }
}
