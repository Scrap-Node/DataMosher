import { Injectable, computed, effect, inject, signal, untracked } from '@angular/core';
import {
  ApiError,
  DataMosherApi,
  FRAME,
  type ActionResult,
  type Estimate,
  type Limits,
  type MoshState,
  type Operator,
  type Scope,
} from './api';
import { formatBytes, formatCount, formatFps } from './format';
import { Player } from './player';
import { ViewWindow } from './view-window';

/** Au-delà, la lecture se limite à une fenêtre autour de la tête de lecture (voir le serveur). */
const MAX_PLAYBACK_FRAMES = 1200;

/**
 * L'état de l'écran et ce qui le fait bouger : la vidéo importée, la frame
 * courante, le zoom de la timeline, le montage, la destruction d'octets et la
 * lecture. Le serveur garde les octets et passe par ffmpeg ; ici, on décide de
 * ce qu'on lui demande, et de quelles images montrer.
 */
@Injectable({ providedIn: 'root' })
export class Workspace {
  private readonly api = inject(DataMosherApi);
  private readonly player = inject(Player);

  // ---------- import ----------
  readonly limits = signal<Limits>({
    defaultMaxMb: 200,
    maxMbCeiling: 2000,
    maxUploadMb: 300,
    defaultGop: 12,
  });
  readonly gop = signal(12);
  readonly maxMb = signal(200);
  readonly state = signal<MoshState | null>(null);
  readonly error = signal<string | null>(null);
  readonly status = signal('Prêt.');
  readonly importing = signal(false);
  readonly busy = signal(false);

  // ---------- timeline ----------
  readonly currentFrame = signal(0);
  /** Fenêtre visible de la timeline, une frame valant 1 / frameCount. */
  readonly view = signal(ViewWindow.full);
  /** Le clic droit inverse l'ordre des deux écrans. */
  readonly swapped = signal(false);
  /** L'aperçu moshé est en cours de rendu côté serveur. */
  readonly previewBusy = signal(false);

  // ---------- montage ----------
  readonly duplicateTimes = signal(8);

  // ---------- destruction ----------
  readonly scope = signal<Scope>('All');
  readonly operator = signal<Operator>('Xor');
  readonly densityPct = signal(30);
  readonly blockSize = signal(64);
  readonly xorMask = signal(0xff);
  readonly fixedValue = signal(0xff);
  readonly bitRotate = signal(1);
  readonly maxShiftBlocks = signal(8);
  readonly seedFixed = signal(false);
  readonly seedValue = signal(1234);
  readonly estimate = signal<Estimate | null>(null);

  // ---------- lecture ----------
  readonly preparing = signal(false);
  readonly playbackError = signal<string | null>(null);

  // ---------- dérivés ----------
  readonly frameCount = computed(() => this.state()?.frameCount ?? 0);
  readonly flags = computed(() => this.state()?.frames[this.currentFrame()] ?? 0);
  readonly isKeyframe = computed(() => (this.flags() & FRAME.keyframe) !== 0);
  readonly isDeleted = computed(() => (this.flags() & FRAME.deleted) !== 0);
  readonly duplicatedTimes = computed(() =>
    (this.flags() & FRAME.duplicated) !== 0
      ? (this.state()?.duplicates[this.currentFrame()] ?? 0)
      : 0,
  );
  readonly hasEdit = computed(() => this.isDeleted() || this.duplicatedTimes() > 0);

  /** Fenêtre minimale : une frame. */
  readonly minSpan = computed(() =>
    this.frameCount() > 0 ? Math.max(1e-4, 1 / this.frameCount()) : 1e-4,
  );
  readonly spanLabel = computed(() => {
    const visible = Math.max(1, Math.round(this.view().span * this.frameCount()));
    return `${formatCount(visible)} frame(s)`;
  });

  /** L'image source à montrer : la frame courante, ou celle du clip pendant la lecture. */
  readonly originalUrl = computed(() => {
    const s = this.state();
    if (!s) return null;
    const clip = this.player.clip();
    if (clip && this.player.playing())
      return this.api.clipImage(s.id, clip.origClip, 'orig', clip.mapped[this.player.pos()]);
    return this.api.originalImage(s.id, this.currentFrame());
  });

  /**
   * La même position dans le rendu moshé. Pour une frame supprimée, le serveur
   * rend la première frame survivante qui suit : c'est elle qui joue à cette
   * place, et elle qui porte la bavure.
   */
  readonly moshedUrl = computed(() => {
    const s = this.state();
    if (!s) return null;
    const clip = this.player.clip();
    if (clip && this.player.playing())
      return this.api.clipImage(s.id, clip.moshClip, 'mosh', clip.start + this.player.pos());
    return this.api.moshedImage(s.id, this.currentFrame(), s.hash);
  });

  readonly destructionReadout = computed(() => {
    const e = this.estimate();
    if (!e) return '';
    if (e.regions === 0) return 'Rien à détruire dans cette portée.';
    return `${formatCount(e.regions)} région(s), ${formatBytes(e.bytes)}, environ ${formatCount(e.blocks)} bloc(s) candidat(s)`;
  });

  readonly playbackReadout = computed(() => {
    const s = this.state();
    if (!s) return '';
    const windowed =
      s.outputFrames > MAX_PLAYBACK_FRAMES
        ? `, fenêtrée sur ${formatCount(MAX_PLAYBACK_FRAMES)} frames autour de la tête de lecture`
        : '';
    return `${formatCount(s.outputFrames)} frame(s) de sortie à ${formatFps(s.fps)}${windowed}.`;
  });

  constructor() {
    // À la pause, la frame atteinte devient la frame courante
    this.player.onPause = (frame) => this.currentFrame.set(frame);

    // L'estimation suit la portée, l'opérateur, la taille de bloc et la frame
    // courante, un appel à la fois
    let timer: ReturnType<typeof setTimeout> | undefined;
    effect(() => {
      const s = this.state();
      const request = [
        this.scope(),
        this.currentFrame(),
        this.operator(),
        this.blockSize(),
      ] as const;
      clearTimeout(timer);
      if (!s) return;
      timer = setTimeout(() => untracked(() => void this.refreshEstimate(s.id, ...request)), 120);
    });
  }

  async init(): Promise<void> {
    try {
      const limits = await this.api.limits();
      this.limits.set(limits);
      this.maxMb.set(limits.defaultMaxMb);
      this.gop.set(limits.defaultGop);
    } catch (e) {
      this.status.set(message(e));
    }
  }

  // ---------- import ----------

  async import(file: File): Promise<void> {
    const limit = this.limits().maxUploadMb;
    if (file.size > limit * 1024 * 1024) {
      this.error.set(
        `Import impossible : le fichier pèse ${Math.round(file.size / 1048576)}\u00a0Mo, au-delà de la limite d'import (${limit}\u00a0Mo).`,
      );
      return;
    }
    this.error.set(null);
    this.importing.set(true);
    this.status.set(`Import de ${file.name}…`);
    const previous = this.state();
    try {
      const state = await this.api.import(file, this.gop(), this.maxMb());
      if (previous) void this.api.remove(previous.id);
      this.player.reset();
      this.state.set(state);
      this.currentFrame.set(0);
      this.view.set(ViewWindow.full);
      this.swapped.set(false);
      this.status.set('Prêt.');
    } catch (e) {
      // la vidéo déjà chargée, et son montage, restent intacts
      this.error.set(message(e));
      this.status.set('Import impossible.');
    } finally {
      this.importing.set(false);
    }
  }

  // ---------- timeline ----------

  selectFrame(frame: number): void {
    const n = this.frameCount();
    if (n === 0) return;
    this.player.pause();
    this.currentFrame.set(Math.min(n - 1, Math.max(0, frame)));
  }

  /** Un clic sur la timeline : déplace la tête de lecture, et sur une I-frame bascule sa suppression. */
  async clickFrame(frame: number): Promise<void> {
    this.selectFrame(frame);
    if (this.isKeyframe()) await this.toggleDelete();
  }

  /** Molette : zoome autour du point sous le pointeur. */
  zoomAt(anchor: number, factor: number): void {
    this.view.update((v) => v.zoomAt(anchor, factor, this.minSpan()));
  }

  panBy(delta: number): void {
    this.view.update((v) => v.panBy(delta));
  }

  recentre(fraction: number): void {
    this.view.update((v) => v.centeredOn(fraction));
  }

  zoomIn(): void {
    const v = this.view();
    this.zoomAt(v.start + v.span / 2, 2);
  }

  zoomOut(): void {
    const v = this.view();
    this.zoomAt(v.start + v.span / 2, 0.5);
  }

  zoomAll(): void {
    this.view.set(ViewWindow.full);
  }

  // ---------- montage ----------

  toggleDelete(): Promise<void> {
    return this.act((id) => this.api.toggleDelete(id, this.currentFrame()));
  }

  duplicate(): Promise<void> {
    return this.act((id) => this.api.duplicate(id, this.currentFrame(), this.duplicateTimes()));
  }

  clearEdit(): Promise<void> {
    return this.act((id) => this.api.clear(id, this.currentFrame()));
  }

  scriptStep(step: 'undo' | 'redo' | 'reset'): Promise<void> {
    return this.act((id) => this.api.scriptStep(id, step));
  }

  // ---------- destruction ----------

  destroy(): Promise<void> {
    return this.act(
      (id) =>
        this.api.destroy(id, {
          scope: this.scope(),
          frame: this.currentFrame(),
          operator: this.operator(),
          density: this.densityPct() / 100,
          blockSize: this.blockSize(),
          xorMask: this.xorMask(),
          fixedValue: this.fixedValue(),
          bitRotate: this.bitRotate(),
          maxShiftBlocks: this.maxShiftBlocks(),
          seed: this.seedFixed() ? this.seedValue() : null,
        }),
      'Aucun bloc touché : augmente la densité ou élargis la portée.',
    );
  }

  journalStep(step: 'undo' | 'redo' | 'reset'): Promise<void> {
    return this.act((id) => this.api.journalStep(id, step));
  }

  // ---------- lecture ----------

  /** Lit le clip à partir de la frame courante, ou le met en pause. */
  async playPause(): Promise<void> {
    const s = this.state();
    if (!s || this.preparing()) return;
    if (this.player.playing()) {
      this.player.pause();
      return;
    }
    this.playbackError.set(null);
    this.preparing.set(true);
    try {
      const clip = await this.api.playback(s.id, this.currentFrame());
      if (this.state()?.hash !== s.hash) return;
      const from = clip.mapped.indexOf(this.currentFrame());
      this.player.start(clip, from < 0 ? 0 : from);
    } catch (e) {
      this.playbackError.set(message(e));
    } finally {
      this.preparing.set(false);
    }
  }

  /** ←/→ : image par image dans le clip en pause, sinon d'une frame à l'autre. */
  stepFrame(delta: number): void {
    if (this.player.playing()) return;
    if (!this.player.step(delta)) this.selectFrame(this.currentFrame() + delta);
  }

  async exportFile(): Promise<void> {
    const s = this.state();
    if (!s) return;
    try {
      const { blob, name } = await this.api.exportFile(s.id);
      const url = URL.createObjectURL(blob);
      const link = document.createElement('a');
      link.href = url;
      link.download = name;
      document.body.appendChild(link);
      link.click();
      link.remove();
      URL.revokeObjectURL(url);
      this.status.set(`Exporté : ${name}`);
    } catch (e) {
      this.error.set(message(e));
    }
  }

  // ---------- interne ----------

  /** Une action sur la vidéo : l'état revient à jour, et un clip préparé devient périmé. */
  private async act(
    call: (id: string) => Promise<ActionResult>,
    unchanged?: string,
  ): Promise<void> {
    const s = this.state();
    if (!s || this.busy()) return;
    this.busy.set(true);
    try {
      const result = await call(s.id);
      if (result.state.hash !== s.hash) this.player.reset();
      this.state.set(result.state);
      this.status.set(result.changed || !unchanged ? 'Prêt.' : unchanged);
    } catch (e) {
      this.error.set(message(e));
    } finally {
      this.busy.set(false);
    }
  }

  private async refreshEstimate(
    id: string,
    scope: Scope,
    frame: number,
    op: Operator,
    blockSize: number,
  ) {
    try {
      const estimate = await this.api.estimate(id, scope, frame, op, blockSize);
      if (this.state()?.id === id) this.estimate.set(estimate);
    } catch {
      this.estimate.set(null);
    }
  }
}

function message(e: unknown): string {
  if (e instanceof ApiError) return e.message;
  return e instanceof Error ? e.message : String(e);
}
