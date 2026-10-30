import { Injectable, computed, effect, inject, signal, untracked } from '@angular/core';
import { ScrapToast } from '@scrapnode/scrap-ui';
import {
  ApiError,
  DataMosherApi,
  FRAME,
  type ActionResult,
  type Estimate,
  type ExportFormat,
  type ExportJob,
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
/** Une erreur reste plus longtemps qu'une confirmation : on a le temps de la lire. */
const ERROR_TOAST_MS = 8000;
/** Rythme auquel on demande où en est un export. */
const EXPORT_POLL_MS = 300;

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
  private readonly toast = inject(ScrapToast);
  /** Le toast de la dernière passe, le seul dont « Annuler » vise encore la bonne passe. */
  private passToast: number | null = null;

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

  // ---------- export ----------
  /** L'application native exporte par « Enregistrer sous » ; le web, par téléchargement. */
  readonly saveDialog = signal(false);
  /** L'export en cours, avec sa progression ; null quand il n'y en a pas. */
  readonly exportJob = signal<ExportJob | null>(null);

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
  /** Cadence de la vidéo, pour passer des frames aux secondes ; 25 si le conteneur n'en dit rien. */
  readonly fps = computed(() => {
    const fps = this.state()?.fps ?? 0;
    return fps > 0 ? fps : 25;
  });
  /** La vidéo diffère de l'original : une édition de montage ou une passe de destruction. */
  readonly modified = computed(() => {
    const s = this.state();
    return !!s && s.script.count + s.journal.count > 0;
  });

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
        ? `, lecture fenêtrée sur ${formatCount(MAX_PLAYBACK_FRAMES)} autour de la tête`
        : '';
    return `${formatCount(s.outputFrames)} frame(s) de sortie à ${formatFps(s.fps)}${windowed}`;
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
    // sans réponse, on reste sur le téléchargement, qui marche partout où il y a un navigateur
    void this.api.host().then(
      (host) => this.saveDialog.set(host.saveDialog),
      () => undefined,
    );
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
      this.closePassToast();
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

  async toggleDelete(): Promise<void> {
    await this.act((id) => this.api.toggleDelete(id, this.currentFrame()));
  }

  async duplicate(): Promise<void> {
    await this.act((id) => this.api.duplicate(id, this.currentFrame(), this.duplicateTimes()));
  }

  async clearEdit(): Promise<void> {
    await this.act((id) => this.api.clear(id, this.currentFrame()));
  }

  async scriptStep(step: 'undo' | 'redo' | 'reset'): Promise<void> {
    await this.act((id) => this.api.scriptStep(id, step));
  }

  // ---------- destruction ----------

  /** Une passe de destruction ; le toast qui l'annonce propose de l'annuler. */
  async destroy(): Promise<void> {
    const result = await this.act((id) =>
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
    );
    if (!result) return;
    if (!result.changed) {
      this.toast.show('Aucun bloc touché : augmente la densité ou élargis la portée.', 'warning');
      return;
    }
    const pass = result.state.journal.count;
    this.closePassToast();
    this.passToast = this.toast.show(`Passe ${formatCount(pass)} appliquée`, 'success', {
      action: {
        label: 'Annuler',
        // seulement si elle est encore la dernière : sinon on annulerait une autre passe
        run: () => {
          if (this.state()?.journal.count === pass) void this.journalStep('undo');
        },
      },
    });
  }

  async journalStep(step: 'undo' | 'redo' | 'reset'): Promise<void> {
    this.closePassToast();
    await this.act((id) => this.api.journalStep(id, step));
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
    this.preparing.set(true);
    try {
      const clip = await this.api.playback(s.id, this.currentFrame());
      if (this.state()?.hash !== s.hash) return;
      const from = clip.mapped.indexOf(this.currentFrame());
      this.player.start(clip, from < 0 ? 0 : from);
    } catch (e) {
      this.fail(`Lecture impossible : ${message(e)}`);
    } finally {
      this.preparing.set(false);
    }
  }

  /** ←/→ : image par image dans le clip en pause, sinon d'une frame à l'autre. */
  stepFrame(delta: number): void {
    if (this.player.playing()) return;
    if (!this.player.step(delta)) this.selectFrame(this.currentFrame() + delta);
  }

  /**
   * Exporte l'état courant. Dans l'application native, « Enregistrer sous » :
   * le serveur écrit le fichier là où l'utilisateur l'a choisi. Dans un
   * navigateur, l'export fini se télécharge depuis son adresse, sans Blob. Le
   * MP4 s'encode en arrière-plan : on suit sa progression jusqu'au bout.
   */
  async exportFile(format: ExportFormat = 'mp4'): Promise<void> {
    const s = this.state();
    if (!s || this.exportJob()) return;
    let jobId: string | null = null;
    try {
      const { job } = await this.api.startExport(s.id, format, this.saveDialog());
      if (!job) return;
      jobId = job.id;
      this.exportJob.set(job);
      let current = job;
      while (current.state === 'Running') {
        await delay(EXPORT_POLL_MS);
        if (this.exportJob()?.id !== jobId) return;
        current = await this.api.exportJob(s.id, jobId);
        if (this.exportJob()?.id !== jobId) return;
        this.exportJob.set(current);
      }
      this.finishExport(s.id, current);
    } catch (e) {
      // annulé entre-temps : cancelExport l'a déjà dit
      if (jobId === null || this.exportJob()?.id === jobId)
        this.fail(`Export impossible : ${message(e)}`);
    } finally {
      if (jobId !== null && this.exportJob()?.id === jobId) this.exportJob.set(null);
    }
  }

  /** Arrête l'export en cours ; le serveur arrête ffmpeg et ne laisse aucun fichier. */
  async cancelExport(): Promise<void> {
    const s = this.state();
    const job = this.exportJob();
    if (!s || !job) return;
    this.exportJob.set(null);
    await this.api.cancelExport(s.id, job.id).catch(() => undefined);
    this.toast.show('Export annulé.', 'neutral');
  }

  private finishExport(id: string, job: ExportJob): void {
    switch (job.state) {
      case 'Done': {
        if (!job.path) download(this.api.exportFileUrl(id, job.id));
        // le MP4 s'est rabattu sur le MPEG-4 : il se lit moins bien partout, autant le dire
        const fallback =
          job.format === 'Mp4' && job.encoder === 'mpeg4'
            ? " (en MPEG-4 : pas d'encodeur H.264 sur cette machine)"
            : '';
        this.toast.show(`Exporté : ${job.path ?? job.fileName}${fallback}`, 'success');
        break;
      }
      case 'Failed':
        this.fail(`Export impossible : ${job.error ?? 'erreur inconnue.'}`);
        break;
      case 'Cancelled':
        this.toast.show('Export annulé.', 'neutral');
        break;
    }
  }

  // ---------- interne ----------

  /**
   * Une action sur la vidéo : l'état revient à jour, et un clip préparé devient
   * périmé. Renvoie le résultat, ou null si l'action n'a pas eu lieu.
   */
  private async act(call: (id: string) => Promise<ActionResult>): Promise<ActionResult | null> {
    const s = this.state();
    if (!s || this.busy()) return null;
    this.busy.set(true);
    try {
      const result = await call(s.id);
      if (result.state.hash !== s.hash) this.player.reset();
      this.state.set(result.state);
      this.status.set('Prêt.');
      return result;
    } catch (e) {
      this.fail(message(e));
      return null;
    } finally {
      this.busy.set(false);
    }
  }

  /** Une action a échoué : un toast le dit, le temps de le lire. */
  private fail(text: string): void {
    this.toast.show(text, 'danger', ERROR_TOAST_MS);
  }

  private closePassToast(): void {
    if (this.passToast !== null) this.toast.close(this.passToast);
    this.passToast = null;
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

const delay = (ms: number) => new Promise<void>((resolve) => setTimeout(resolve, ms));

/** Fait télécharger une adresse au navigateur, sous le nom que donne le serveur. */
function download(url: string): void {
  const link = document.createElement('a');
  link.href = url;
  link.download = '';
  document.body.appendChild(link);
  link.click();
  link.remove();
}

function message(e: unknown): string {
  if (e instanceof ApiError) return e.message;
  return e instanceof Error ? e.message : String(e);
}
