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
import {
  clipIndex,
  describeRange,
  pastesAfter,
  sourcesAt,
  step,
  type FrameRange,
  type Place,
} from './sequence';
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
  /** Le numéro du dernier import lancé : un import plus ancien qui finit après lui ne compte plus. */
  private importSeq = 0;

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
  /**
   * Rang, parmi les frames qui jouent à la frame courante (copies d'une
   * duplication, frames collées après elle), de celle qu'on montre.
   */
  readonly currentSlot = signal(0);
  /** L'autre bout de la sélection : un clic le ramène sur la frame visée, Maj+clic le laisse en place. */
  readonly selectionAnchor = signal(0);
  /** Fenêtre visible de la timeline, une frame valant 1 / frameCount. */
  readonly view = signal(ViewWindow.full);
  /** Le clic droit inverse l'ordre des deux écrans. */
  readonly swapped = signal(false);
  /** L'aperçu moshé est en cours de rendu côté serveur. */
  readonly previewBusy = signal(false);

  // ---------- montage ----------
  readonly duplicateTimes = signal(8);

  // ---------- copier-coller ----------
  /** La plage copiée, dans la numérotation d'origine ; elle reste dans le front. */
  readonly clipboard = signal<FrameRange | null>(null);
  readonly pasteTimes = signal(1);
  /** Laisse de côté les I-frames de la copie : seul le mouvement voyage. */
  readonly pastePFramesOnly = signal(false);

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
  /** La sélection, bornes comprises : de l'ancre à la frame courante. */
  readonly selection = computed<FrameRange>(() => {
    const a = this.selectionAnchor();
    const c = this.currentFrame();
    return { first: Math.min(a, c), last: Math.max(a, c) };
  });
  readonly selectionInfo = computed(() => {
    const s = this.state();
    return s ? describeRange(s, this.selection()) : { count: 0, keyframes: 0 };
  });
  readonly clipboardInfo = computed(() => {
    const s = this.state();
    const c = this.clipboard();
    return s && c ? describeRange(s, c) : null;
  });
  /** Frames qu'un collage ajouterait à la sortie, avec les réglages courants. */
  readonly pasteTotal = computed(() => {
    const info = this.clipboardInfo();
    if (!info) return 0;
    const perCopy = this.pastePFramesOnly() ? info.count - info.keyframes : info.count;
    return perCopy * this.pasteTimes();
  });

  /** Les frames sources qui jouent à la frame courante, dans l'ordre. */
  readonly sourcesHere = computed(() => {
    const s = this.state();
    return s ? sourcesAt(s, this.currentFrame()) : [];
  });
  /** Le rang montré, ramené dans les bornes : une édition peut retirer la frame qu'il désignait. */
  readonly slot = computed(() =>
    Math.min(this.currentSlot(), Math.max(0, this.sourcesHere().length - 1)),
  );
  /** La frame source du rang montré : pour une frame collée, celle d'où elle a été copiée. */
  readonly shownSource = computed(() => this.sourcesHere()[this.slot()] ?? this.currentFrame());
  /** Les collages qui jouent après la frame courante. */
  readonly pastesHere = computed(() => {
    const s = this.state();
    return s ? pastesAfter(s, this.currentFrame()) : [];
  });
  readonly pastedHere = computed(() => this.pastesHere().reduce((n, p) => n + p.total, 0));

  /**
   * La vidéo diffère de l'original : une édition de montage ou une passe de
   * destruction, fusionnée ou non.
   */
  readonly modified = computed(() => {
    const s = this.state();
    return !!s && s.script.count + appliedPasses(s) > 0;
  });

  /**
   * Les passes de destruction appliquées, fusionnées comprises : le nombre
   * que donnent la barre d'état et le toast d'une passe.
   */
  readonly appliedPasses = computed(() => {
    const s = this.state();
    return s ? appliedPasses(s) : 0;
  });

  /**
   * « Tout annuler » a quelque chose à retirer : une passe annulable, ou des
   * passes fusionnées, qui restent appliquées une fois toutes les autres annulées.
   */
  readonly canResetJournal = computed(() => {
    const j = this.state()?.journal;
    return !!j && (j.canUndo || j.merged > 0);
  });

  /** Fenêtre minimale : une frame. */
  readonly minSpan = computed(() =>
    this.frameCount() > 0 ? Math.max(1e-4, 1 / this.frameCount()) : 1e-4,
  );
  readonly spanLabel = computed(() => {
    const visible = Math.max(1, Math.round(this.view().span * this.frameCount()));
    return `${formatCount(visible)} frame(s)`;
  });

  /**
   * L'image source à montrer : la frame du rang courant (pour une frame
   * collée, celle d'où elle a été copiée), ou celle du clip pendant la lecture.
   */
  readonly originalUrl = computed(() => {
    const s = this.state();
    if (!s) return null;
    const clip = this.player.clip();
    if (clip && this.player.playing())
      return this.api.clipImage(s.id, clip.origClip, 'orig', clip.mapped[this.player.pos()]);
    return this.api.originalImage(s.id, this.shownSource());
  });

  /**
   * La même place dans le rendu moshé. Pour une frame supprimée, le serveur
   * rend la première frame survivante qui suit : c'est elle qui joue à cette
   * place, et elle qui porte la bavure.
   */
  readonly moshedUrl = computed(() => {
    const s = this.state();
    if (!s) return null;
    const clip = this.player.clip();
    if (clip && this.player.playing())
      return this.api.clipImage(s.id, clip.moshClip, 'mosh', clip.start + this.player.pos());
    return this.api.moshedImage(s.id, this.currentFrame(), s.hash, this.slot());
  });

  /** Ce dont l'estimation dépend : rien d'autre ne la redemande. */
  private readonly estimateQuery = computed(
    (): EstimateQuery | null => {
      const s = this.state();
      if (!s) return null;
      const scope = this.scope();
      return {
        id: s.id,
        scope,
        frame: scope === 'CurrentFrame' ? this.currentFrame() : 0,
        operator: this.operator(),
        blockSize: this.blockSize(),
        // après un échec, la prochaine action ou le prochain pas la redemandent
        retry: this.estimateFailed() ? `${s.hash}|${this.currentFrame()}` : '',
      };
    },
    { equal: sameEstimateQuery },
  );

  /** La dernière estimation a échoué : elle ne reste pas figée. */
  private readonly estimateFailed = signal(false);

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
    // À la pause, la place atteinte devient la place courante
    this.player.onPause = (place) => this.moveTo(place);

    // L'estimation suit la vidéo, la portée, l'opérateur et la taille de bloc,
    // un appel à la fois. Pas les éditions : le masque ne dépend que des frames
    // de l'import. Ni la frame courante, sauf pour la portée qui la vise.
    let timer: ReturnType<typeof setTimeout> | undefined;
    effect(() => {
      const query = this.estimateQuery();
      clearTimeout(timer);
      if (!query) return;
      timer = setTimeout(() => untracked(() => void this.refreshEstimate(query)), 120);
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
    const seq = ++this.importSeq;
    try {
      const state = await this.api.import(file, this.gop(), this.maxMb());
      // un import lancé après celui-ci l'emporte : cette vidéo-ci ne s'affichera jamais
      if (seq !== this.importSeq) {
        void this.api.remove(state.id);
        return;
      }
      const previous = this.state();
      if (previous) void this.api.remove(previous.id);
      this.closePassToast();
      this.player.reset();
      // l'export de l'ancienne vidéo part avec elle
      this.exportJob.set(null);
      this.state.set(state);
      this.moveTo({ frame: 0, slot: 0 });
      // une plage d'une autre vidéo ne veut rien dire dans celle-ci
      this.clipboard.set(null);
      this.view.set(ViewWindow.full);
      this.swapped.set(false);
      this.status.set('Prêt.');
    } catch (e) {
      if (seq !== this.importSeq) return;
      // la vidéo déjà chargée, et son montage, restent intacts
      this.error.set(message(e));
      this.status.set('Import impossible.');
    } finally {
      if (seq === this.importSeq) this.importing.set(false);
    }
  }

  // ---------- timeline ----------

  /** Déplace la tête de lecture ; la sélection se réduit à cette frame. */
  selectFrame(frame: number): void {
    const n = this.frameCount();
    if (n === 0) return;
    this.player.pause();
    this.moveTo({ frame: Math.min(n - 1, Math.max(0, frame)), slot: 0 });
  }

  /** Maj+clic, Maj+← et Maj+→ : déplace la tête de lecture et étend la sélection jusqu'à elle. */
  extendSelection(frame: number): void {
    const n = this.frameCount();
    if (n === 0) return;
    this.player.pause();
    this.currentFrame.set(Math.min(n - 1, Math.max(0, frame)));
    this.currentSlot.set(0);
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

  // ---------- copier-coller ----------

  /** Copie la sélection. Rien ne part au serveur, et rien n'entre dans l'historique. */
  copy(): void {
    if (!this.state()) return;
    const range = this.selection();
    this.clipboard.set(range);
    const { count } = this.selectionInfo();
    this.status.set(
      count === 1
        ? `Frame ${formatCount(range.first)} copiée.`
        : `${formatCount(count)} frames copiées, de ${formatCount(range.first)} à ${formatCount(range.last)}.`,
    );
  }

  /** Colle la copie après la frame courante : la vidéo s'allonge d'autant. */
  async paste(): Promise<void> {
    const range = this.clipboard();
    if (!this.state()) return;
    if (!range) {
      this.toast.show("Rien à coller : copie d'abord une frame ou une plage.", 'warning');
      return;
    }
    if (this.pasteTotal() === 0) {
      this.toast.show(
        'Rien à coller : la copie ne contient que des I-frames, et « P-frames seulement » les écarte.',
        'warning',
      );
      return;
    }
    const after = this.currentFrame();
    const total = this.pasteTotal();
    const result = await this.act((id) =>
      this.api.paste(
        id,
        after,
        range.first,
        range.last - range.first + 1,
        this.pasteTimes(),
        this.pastePFramesOnly(),
      ),
    );
    if (result?.changed)
      this.status.set(
        `${formatCount(total)} frame(s) collée(s) après la frame ${formatCount(after)}.`,
      );
  }

  /** Retire tout ce qui est collé après la frame courante. */
  async clearPastes(): Promise<void> {
    await this.act((id) => this.api.clearPastes(id, this.currentFrame()));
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
    // son rang parmi les passes appliquées, fusionnées comprises : au-delà de
    // 20, le journal n'en compte que 20 d'annulables
    const pass = appliedPasses(result.state);
    this.closePassToast();
    this.passToast = this.toast.show(`Passe ${formatCount(pass)} appliquée`, 'success', {
      action: {
        label: 'Annuler',
        // seulement si elle est encore la dernière : sinon on annulerait une autre passe
        run: () => {
          const s = this.state();
          if (s && appliedPasses(s) === pass) void this.journalStep('undo');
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
      // deux vidéos fraîchement importées ont la même clé : la vidéo compte aussi
      const now = this.state();
      if (now?.id !== s.id || now.hash !== s.hash) return;
      this.player.start(clip, clipIndex(clip, { frame: this.currentFrame(), slot: this.slot() }));
    } catch (e) {
      this.fail(`Lecture impossible : ${message(e)}`);
    } finally {
      this.preparing.set(false);
    }
  }

  /**
   * ←/→ : image par image dans la sortie. Les frames qui jouent à une même
   * position (copies d'une duplication, frames collées) passent une à une
   * avant la frame suivante ; la tête de lecture reste sur leur position.
   */
  stepFrame(delta: number): void {
    const s = this.state();
    if (!s || this.player.playing()) return;
    this.moveTo(step(s, { frame: this.currentFrame(), slot: this.slot() }, delta));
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
      // une autre vidéo a été importée entre-temps : cet export est parti avec la sienne
      if (!job || this.state()?.id !== s.id) return;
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

  /** Une place sur la timeline devient la place courante ; la sélection s'y réduit. */
  private moveTo(place: Place): void {
    this.currentFrame.set(place.frame);
    this.currentSlot.set(place.slot);
    this.selectionAnchor.set(place.frame);
  }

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
      // une autre vidéo a été importée pendant l'action : son résultat ne la concerne pas
      if (this.state()?.id !== s.id) return null;
      if (result.state.hash !== s.hash) this.player.reset();
      this.state.set(result.state);
      this.status.set('Prêt.');
      return result;
    } catch (e) {
      // l'ancienne vidéo, fermée par l'import, répond qu'elle n'est plus là : rien à dire
      if (this.state()?.id === s.id) this.fail(message(e));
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

  /**
   * Une réponse qui arrive après que la question a changé (une autre portée,
   * une autre vidéo) ne s'affiche pas : une réponse lente ne remplace pas une
   * plus récente.
   */
  private async refreshEstimate(query: EstimateQuery) {
    try {
      const estimate = await this.api.estimate(
        query.id,
        query.scope,
        query.frame,
        query.operator,
        query.blockSize,
      );
      if (!sameEstimateQuery(this.estimateQuery(), query)) return;
      this.estimate.set(estimate);
      this.estimateFailed.set(false);
    } catch {
      if (!sameEstimateQuery(this.estimateQuery(), query)) return;
      this.estimate.set(null);
      this.estimateFailed.set(true);
    }
  }
}

const delay = (ms: number) => new Promise<void>((resolve) => setTimeout(resolve, ms));

/** Les passes de destruction appliquées : les annulables, et celles fusionnées dans la base. */
function appliedPasses(s: MoshState): number {
  return s.journal.count + s.journal.merged;
}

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

/** Ce dont dépend l'estimation d'une passe. */
interface EstimateQuery {
  id: string;
  scope: Scope;
  frame: number;
  operator: Operator;
  blockSize: number;
  /** Vide, sauf après un échec : l'état et la frame courante, pour la redemander quand ils changent. */
  retry: string;
}

function sameEstimateQuery(a: EstimateQuery | null, b: EstimateQuery | null): boolean {
  return (
    a === b ||
    (!!a &&
      !!b &&
      a.id === b.id &&
      a.scope === b.scope &&
      a.frame === b.frame &&
      a.operator === b.operator &&
      a.blockSize === b.blockSize &&
      a.retry === b.retry)
  );
}
