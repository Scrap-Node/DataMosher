import { Injectable, signal } from '@angular/core';
import type { Clip } from './api';

/** Un clip en cours : sa position dans la fenêtre jouée, et l'horloge qui l'avance. */
interface Run {
  clip: Clip;
  pos: number;
  accum: number;
  lastT: number | null;
  raf: number;
}

/**
 * Lecture : une séquence de JPEG extraits par le serveur, original et moshé
 * côte à côte. Toute la lecture se tient ici, image par image à la cadence de
 * la vidéo ; le reste de l'application ne reprend la main qu'à la pause.
 */
@Injectable({ providedIn: 'root' })
export class Player {
  /** Clip préparé, en lecture ou en pause. */
  readonly clip = signal<Clip | null>(null);
  readonly playing = signal(false);
  /** Position dans la fenêtre du clip (0 à mapped.length - 1). */
  readonly pos = signal(0);
  /** Vitesse, en pour cent de la cadence de la vidéo. */
  readonly speedPct = signal(100);
  readonly loop = signal(true);

  /** Appelé à chaque arrêt avec la frame source atteinte, pour reprendre la main. */
  onPause?: (sourceFrame: number) => void;

  private run: Run | null = null;

  /** La frame source affichée en ce moment, ou null hors lecture. */
  sourceFrame(): number | null {
    const clip = this.clip();
    return clip ? clip.mapped[this.pos()] : null;
  }

  /** L'indice de sortie absolu, celui des images du clip moshé. */
  outputIndex(): number | null {
    const clip = this.clip();
    return clip ? clip.start + this.pos() : null;
  }

  /** Lance un clip, à partir d'une position de sa fenêtre. */
  start(clip: Clip, from = 0): void {
    this.stopClock();
    const pos = Math.min(Math.max(0, from), clip.mapped.length - 1);
    this.clip.set(clip);
    this.pos.set(pos);
    this.run = { clip, pos, accum: 0, lastT: null, raf: 0 };
    this.resume();
  }

  resume(): void {
    const run = this.run;
    if (!run) return;
    run.lastT = null; // repart d'un delta propre, sans compter la pause écoulée
    this.playing.set(true);
    run.raf = requestAnimationFrame((t) => this.tick(t));
  }

  pause(): void {
    if (!this.run || !this.playing()) return;
    this.stopClock();
    this.playing.set(false);
    const frame = this.sourceFrame();
    if (frame !== null) this.onPause?.(frame);
  }

  /** Pas à pas, en pause seulement : pendant la lecture ce serait une saccade de plus. */
  step(delta: number): boolean {
    const run = this.run;
    if (!run || this.playing()) return false;
    const next = Math.min(run.clip.mapped.length - 1, Math.max(0, run.pos + delta));
    if (next === run.pos) return false;
    run.pos = next;
    this.pos.set(next);
    this.onPause?.(run.clip.mapped[next]);
    return true;
  }

  /** L'état a changé : le clip ne correspond plus, on l'oublie. */
  reset(): void {
    this.stopClock();
    this.run = null;
    this.clip.set(null);
    this.playing.set(false);
    this.pos.set(0);
  }

  private tick(t: number): void {
    const run = this.run;
    if (!run || !this.playing()) return;
    if (run.lastT === null) run.lastT = t;
    // plafonné : un onglet revenu au premier plan ne doit pas rattraper son
    // retard en sautant des dizaines de frames d'un coup
    const dt = Math.min(0.25, (t - run.lastT) / 1000);
    run.lastT = t;
    const fps = run.clip.fps > 0 ? run.clip.fps : 25;
    run.accum += dt * fps * (this.speedPct() / 100);

    while (run.accum >= 1) {
      run.accum -= 1;
      run.pos += 1;
      if (run.pos >= run.clip.mapped.length) {
        if (this.loop()) {
          run.pos = 0;
        } else {
          run.pos = run.clip.mapped.length - 1;
          this.pos.set(run.pos);
          this.pause();
          return;
        }
      }
    }
    this.pos.set(run.pos);
    run.raf = requestAnimationFrame((t2) => this.tick(t2));
  }

  private stopClock(): void {
    if (this.run?.raf) cancelAnimationFrame(this.run.raf);
  }
}
