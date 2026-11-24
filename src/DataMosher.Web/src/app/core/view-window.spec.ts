import { DEFAULT_MIN_SPAN, ViewWindow } from './view-window';

describe('ViewWindow', () => {
  it('remet les bornes dans l’ordre et dans [0, 1]', () => {
    const v = new ViewWindow(0.8, 0.2);
    expect(v.start).toBeCloseTo(0.2);
    expect(v.end).toBeCloseTo(0.8);

    const out = new ViewWindow(0.9, 1.4);
    expect(out.end).toBe(1);
    expect(out.span).toBeCloseTo(0.5);
    expect(out.start).toBeCloseTo(0.5);
  });

  it('ne descend pas sous la fenêtre minimale', () => {
    expect(new ViewWindow(0.5, 0.5).span).toBe(DEFAULT_MIN_SPAN);
  });

  it('garde le point d’ancrage sous le pointeur en zoomant', () => {
    const v = new ViewWindow(0.2, 0.6);
    const anchor = 0.3;
    const before = v.toView(anchor);
    const zoomed = v.zoomAt(anchor, 2);
    expect(zoomed.span).toBeCloseTo(0.2);
    expect(zoomed.toView(anchor)).toBeCloseTo(before);
  });

  it('borne le zoom à la fenêtre minimale demandée, et le recul au fichier entier', () => {
    expect(ViewWindow.full.zoomAt(0.5, 1e9, 0.01).span).toBeCloseTo(0.01);
    expect(new ViewWindow(0.4, 0.6).zoomAt(0.5, 0.01).isFull).toBe(true);
  });

  it('ignore un facteur absurde', () => {
    const v = new ViewWindow(0.1, 0.3);
    expect(v.zoomAt(0.2, 0)).toBe(v);
    expect(v.zoomAt(0.2, Number.NaN)).toBe(v);
  });

  it('défile sans sortir du fichier ni changer d’échelle', () => {
    const v = new ViewWindow(0.7, 0.9).panBy(0.5);
    expect(v.end).toBe(1);
    expect(v.span).toBeCloseTo(0.2);
  });

  it('se recentre sans changer d’échelle', () => {
    const v = new ViewWindow(0, 0.2).centeredOn(0.5);
    expect(v.start).toBeCloseTo(0.4);
    expect(v.span).toBeCloseTo(0.2);
    expect(v.magnification).toBeCloseTo(5);
  });

  it('donne la fenêtre entière pour une borne qui n’est pas un nombre, comme le cœur', () => {
    for (const v of [
      new ViewWindow(Number.NaN, 0.5),
      new ViewWindow(0.5, Number.NaN),
      new ViewWindow(Number.NaN, Number.NaN),
      new ViewWindow(Infinity, Infinity),
    ]) {
      expect(v.isFull).toBe(true);
      expect(v.start).toBe(0);
    }
    const v = new ViewWindow(0.2, 0.4);
    expect(v.zoomAt(Number.NaN, 2)).toBe(v);
    expect(v.zoomAt(0.3, 2, Number.NaN).span).toBeCloseTo(0.1);
    expect(v.panBy(Number.NaN)).toBe(v);
    expect(v.centeredOn(Number.NaN)).toBe(v);
  });

  it('convertit entre fraction du signal et position dans la vue', () => {
    const v = new ViewWindow(0.25, 0.75);
    expect(v.toView(0.5)).toBeCloseTo(0.5);
    expect(v.toFile(1)).toBeCloseTo(0.75);
    expect(v.equals(new ViewWindow(0.25, 0.75))).toBe(true);
  });
});
