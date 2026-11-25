import {
  ChangeDetectionStrategy,
  Component,
  DestroyRef,
  ElementRef,
  afterRenderEffect,
  computed,
  effect,
  inject,
  signal,
  untracked,
  viewChild,
} from '@angular/core';
import {
  ScrapButton,
  ScrapDocTab,
  ScrapEmptyState,
  ScrapIcon,
  ScrapIconButton,
  ScrapOption,
  ScrapRuler,
  ScrapSelect,
  ScrapTheme,
  ScrapTooltip,
  ScrapTransport,
} from '@scrapnode/scrap-ui';
import { FRAME } from '../core/api';
import { formatCount } from '../core/format';
import { Player } from '../core/player';
import { pasteMarks } from '../core/sequence';
import { Workspace } from '../core/workspace';
import { drawOverview, drawTimeline, type TimelineColors } from './draw';

const MAGNIFICATION = new Intl.NumberFormat('fr-FR', { maximumFractionDigits: 1 });
const clamp01 = (v: number) => Math.min(1, Math.max(0, v));

/**
 * La scène : l'onglet de la vidéo, puis un cadre d'un seul tenant — mini-carte,
 * règle, timeline des frames, et les deux écrans, l'original et le moshé, côte
 * à côte — et le transport dessous. La timeline se dessine ici, en entier, à
 * partir de l'état des frames : le zoom ne demande rien au serveur.
 */
@Component({
  selector: 'dm-stage',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [
    ScrapButton,
    ScrapDocTab,
    ScrapEmptyState,
    ScrapIcon,
    ScrapIconButton,
    ScrapOption,
    ScrapRuler,
    ScrapSelect,
    ScrapTooltip,
    ScrapTransport,
  ],
  templateUrl: './stage.html',
  styleUrl: './stage.scss',
})
export class Stage {
  protected readonly ws = inject(Workspace);
  protected readonly player = inject(Player);
  private readonly theme = inject(ScrapTheme);

  private readonly overviewCanvas = viewChild<ElementRef<HTMLCanvasElement>>('overviewCanvas');
  private readonly timelineCanvas = viewChild<ElementRef<HTMLCanvasElement>>('timelineCanvas');

  /** Vitesses de lecture proposées, en pour cent de la cadence de la vidéo. */
  protected readonly speeds = [25, 50, 75, 100, 150, 200];

  /** Avance à chaque redimensionnement : les canvas se redessinent à la nouvelle taille. */
  private readonly size = signal(0);
  /** L'aperçu moshé n'a pas pu être rendu (état périmé, sortie vide). */
  protected readonly moshedFailed = signal(false);
  private panning = false;

  protected readonly magnification = computed(() =>
    MAGNIFICATION.format(this.ws.view().magnification),
  );

  /**
   * Frame de la timeline où se tient la tête : pendant la lecture, la position
   * de l'image du clip (une frame collée reste sur son point de collage),
   * sinon la frame courante.
   */
  private readonly shownFrame = computed(() =>
    this.player.playing()
      ? (this.player.place()?.frame ?? this.ws.currentFrame())
      : this.ws.currentFrame(),
  );

  // ---------- transport et règle : des frames aux secondes ----------

  protected readonly duration = computed(() => this.ws.frameCount() / this.ws.fps());
  protected readonly time = computed(() => this.shownFrame() / this.ws.fps());
  protected readonly frameNumber = computed(() => formatCount(this.shownFrame()));
  protected readonly lastFrame = computed(() => formatCount(Math.max(0, this.ws.frameCount() - 1)));
  /** La fenêtre visible de la timeline, en secondes : la règle la gradue. */
  protected readonly ruler = computed(() => {
    const v = this.ws.view();
    const d = this.duration();
    return { start: v.start * d, end: v.end * d };
  });

  /** Tête de lecture sur la timeline, masquée quand elle sort de la vue zoomée. */
  protected readonly head = computed(() => {
    const n = this.ws.frameCount();
    if (n === 0) return { left: 0, visible: false };
    const v = this.ws.view().toView((this.shownFrame() + 0.5) / n);
    return { left: v * 100, visible: v >= 0 && v <= 1 };
  });

  protected readonly overview = computed(() => {
    const n = this.ws.frameCount();
    const v = this.ws.view();
    return {
      windowLeft: v.start * 100,
      windowWidth: v.span * 100,
      head: n > 0 ? ((this.shownFrame() + 0.5) / n) * 100 : 0,
    };
  });

  constructor() {
    const host = inject<ElementRef<HTMLElement>>(ElementRef).nativeElement;
    let frame = 0;
    const observer = new ResizeObserver(() => {
      cancelAnimationFrame(frame);
      frame = requestAnimationFrame(() => this.size.update((n) => n + 1));
    });
    observer.observe(host);
    inject(DestroyRef).onDestroy(() => observer.disconnect());

    // L'aperçu moshé se rend côté serveur à la demande : la barre d'état le dit
    effect(() => {
      const url = this.ws.moshedUrl();
      untracked(() => {
        this.moshedFailed.set(false);
        this.ws.previewBusy.set(!!url && !this.player.playing());
      });
    });

    // La timeline suit l'état, la frame courante, la sélection, le zoom, le
    // thème et la taille
    afterRenderEffect(() => {
      const state = this.ws.state();
      const current = this.ws.currentFrame();
      const selection = this.ws.selection();
      const view = this.ws.view();
      this.theme.theme();
      this.size();
      const timeline = this.timelineCanvas()?.nativeElement;
      if (!state || !timeline) return;
      untracked(() =>
        drawTimeline(timeline, state.frames, current, view, this.colors(), {
          selection,
          pastes: pasteMarks(state),
        }),
      );
    });

    // La mini-carte montre toute la vidéo : ni la frame courante, ni la
    // sélection, ni le zoom n'y changent rien. Sa fenêtre et sa tête de
    // lecture sont des éléments posés dessus.
    afterRenderEffect(() => {
      const state = this.ws.state();
      this.theme.theme();
      this.size();
      const overview = this.overviewCanvas()?.nativeElement;
      if (!state || !overview) return;
      untracked(() => drawOverview(overview, state.frames, this.colors(), pasteMarks(state)));
    });
  }

  private colors(): TimelineColors {
    const t = this.theme;
    return {
      inter: t.rgba('--scrap-data-original', 0.55),
      key: t.color('--scrap-data-altered'),
      duplicated: t.color('--scrap-data-added'),
      deleted: t.rgba('--scrap-data-removed', 0.9),
      deletedStroke: t.rgba('--scrap-danger-text', 0.95),
      bent: t.rgba('--scrap-info-text', 0.9),
      current: t.color('--scrap-data-playhead'),
      pasted: t.color('--scrap-data-added'),
      selection: t.rgba('--scrap-data-playhead', 0.12),
    };
  }

  // ---------- timeline ----------

  /**
   * Un clic sur la timeline : la frame visée devient courante, et une I-frame
   * bascule sa suppression. Maj+clic étend la sélection jusqu'à elle, sans
   * rien supprimer.
   */
  protected onTimelineClick(event: MouseEvent): void {
    const el = event.currentTarget as HTMLElement;
    const v = fractionIn(event, el);
    const n = this.ws.frameCount();
    if (v === null || n === 0) return;
    const fraction = this.ws.view().toFile(v);
    const index = Math.min(n - 1, Math.max(0, Math.round(fraction * n - 0.5)));
    if (event.shiftKey) {
      this.ws.extendSelection(index);
      return;
    }
    void this.ws.clickFrame(this.snapToKeyframe(fraction, index, el.clientWidth));
  }

  /**
   * Sur une timeline dense (moins d'un pixel par frame), chaque tic est élargi à
   * un pixel : le trait d'une I-frame déborde sur la P-frame qui la suit, et la
   * seule fraction retombait sur cette P-frame une fois sur deux. Le clic se
   * teste donc contre le trait tel qu'il est dessiné, à un demi-pixel près.
   */
  private snapToKeyframe(fraction: number, index: number, width: number): number {
    const frames = this.ws.state()?.frames;
    if (!frames || width <= 0 || frames[index] & FRAME.keyframe) return index;
    const view = this.ws.view();
    const n = frames.length;
    const frameW = width / (view.span * n);
    const clickX = view.toView(fraction) * width;
    const slack = 0.5;
    const reach = Math.ceil((1 + slack) / frameW) + 1;
    let best = index;
    let bestDist = Infinity;
    for (let i = Math.max(0, index - reach); i <= Math.min(n - 1, index + reach); i++) {
      if (!(frames[i] & FRAME.keyframe)) continue;
      const x0 = view.toView(i / n) * width;
      const x1 = x0 + Math.max(1, frameW);
      const d = clickX < x0 ? x0 - clickX : clickX > x1 ? clickX - x1 : 0;
      if (d <= slack && d < bestDist) {
        best = i;
        bestDist = d;
      }
    }
    return best;
  }

  /** Molette : zoom autour du pointeur ; Maj ou geste horizontal : défilement. */
  protected onWheel(event: WheelEvent): void {
    const screen = event.currentTarget as HTMLElement;
    const v = fractionIn(event, screen);
    if (v === null) return;
    event.preventDefault();
    if (event.shiftKey || Math.abs(event.deltaX) > Math.abs(event.deltaY)) {
      const amount = (event.shiftKey ? event.deltaY : event.deltaX) || event.deltaY;
      this.ws.panBy((amount / screen.clientWidth) * this.ws.view().span);
      return;
    }
    this.ws.zoomAt(this.ws.view().toFile(v), Math.pow(1.0016, -event.deltaY));
  }

  /** Clic droit sur la scène : inverse les deux écrans. */
  protected onContextMenu(event: MouseEvent): void {
    event.preventDefault();
    this.ws.swapped.update((s) => !s);
  }

  // ---------- transport ----------

  /**
   * Le transport demande un état ; on ne bascule que s'il diffère du réel. Il
   * n'affiche « Pause » que quand la lecture a vraiment démarré : une
   * préparation qui échoue le laisse sur « Lire ».
   */
  protected onPlayingChange(want: boolean): void {
    if (want !== this.player.playing()) void this.ws.playPause();
  }

  /** « Retour au début », en secondes : la frame correspondante devient courante, et visible. */
  protected onSeek(seconds: number): void {
    const n = this.ws.frameCount();
    if (n === 0) return;
    const frame = Math.min(n - 1, Math.max(0, Math.round(seconds * this.ws.fps())));
    this.ws.selectFrame(frame);
    const v = this.ws.view();
    const at = (frame + 0.5) / n;
    if (at < v.start || at > v.end) this.ws.recentre(at);
  }

  // ---------- mini-carte ----------

  protected onOverviewDown(event: PointerEvent): void {
    event.preventDefault();
    this.panning = true;
    (event.currentTarget as HTMLElement).setPointerCapture(event.pointerId);
    this.recentreFrom(event);
  }

  protected onOverviewMove(event: PointerEvent): void {
    if (this.panning) this.recentreFrom(event);
  }

  protected onOverviewUp(): void {
    this.panning = false;
  }

  private recentreFrom(event: PointerEvent): void {
    const f = fractionIn(event, event.currentTarget as HTMLElement);
    if (f !== null) this.ws.recentre(f);
  }

  // ---------- aperçus ----------

  protected onMoshedSettled(failed: boolean): void {
    this.ws.previewBusy.set(false);
    this.moshedFailed.set(failed);
  }
}

/**
 * Position horizontale du pointeur, en fraction [0, 1] de la zone dessinée
 * d'un élément : sa padding-box, pas sa border-box. Cet écart de deux pixels
 * décalait chaque clic de plusieurs frames sur une timeline dense.
 */
function fractionIn(event: MouseEvent, el: HTMLElement): number | null {
  const w = el.clientWidth;
  if (w <= 0) return null;
  const left = el.getBoundingClientRect().left + el.clientLeft;
  return clamp01((event.clientX - left) / w);
}
