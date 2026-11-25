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

  /**
   * La fenêtre `[start, end]`, ramenée dans le fichier. Comme le cœur depuis
   * sa 0.7.1 : une borne qui n'est pas un nombre vaut l'infini de son côté, et
   * donne la fenêtre entière, au lieu d'une fenêtre faite de NaN.
   */
  constructor(start: number, end: number) {
    if (Number.isNaN(start)) start = -Infinity;
    if (Number.isNaN(end)) end = Infinity;
    if (end < start) [start, end] = [end, start];
    const span = end - start;
    // deux bornes infinies du même côté : ∞ - ∞ n'est pas un nombre
    this.span = Number.isNaN(span) ? 1 : clamp(span, DEFAULT_MIN_SPAN, 1);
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
    // pas de facteur ou pas d'ancre : rien ne bouge
    if (factor <= 0 || Number.isNaN(factor) || Number.isNaN(anchor)) return this;
    minSpan = Number.isNaN(minSpan) ? DEFAULT_MIN_SPAN : clamp(minSpan, DEFAULT_MIN_SPAN, 1);
    const span = clamp(this.span / factor, minSpan, 1);
    // part de la fenêtre à gauche de l'ancre, conservée après le zoom
    const left = clamp((anchor - this.start) / this.span, 0, 1);
    const start = clamp(anchor - left * span, 0, 1 - span);
    return new ViewWindow(start, start + span);
  }

  /** Fait glisser la fenêtre, sans changer son échelle. */
  panBy(delta: number): ViewWindow {
    if (Number.isNaN(delta)) return this;
    const start = clamp(this.start + delta, 0, 1 - this.span);
    return new ViewWindow(start, start + this.span);
  }

  /** Recentre la fenêtre sur un point, sans changer son échelle. */
  centeredOn(fraction: number): ViewWindow {
    if (Number.isNaN(fraction)) return this;
    const start = clamp(fraction - this.span / 2, 0, 1 - this.span);
    return new ViewWindow(start, start + this.span);
  }

  equals(other: ViewWindow): boolean {
    return other.start === this.start && other.span === this.span;
  }
}
