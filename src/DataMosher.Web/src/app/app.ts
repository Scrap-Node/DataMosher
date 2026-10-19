import { ChangeDetectionStrategy, Component, computed, inject } from '@angular/core';
import {
  ScrapButton,
  ScrapIcon,
  ScrapShell,
  ScrapShellAside,
  ScrapShellBrand,
  ScrapShellHead,
  ScrapShellMain,
  ScrapShellStatus,
  ScrapStatusItem,
  ScrapStatusSpacer,
  ScrapStatusbar,
  ScrapThemeToggle,
} from '@scrap-node/scrap-ui';
import { formatCount } from './core/format';
import { Workspace } from './core/workspace';
import { Inspector } from './inspector/inspector';
import { Stage } from './stage/stage';

/**
 * La coquille de DataMosher : la marque et la vidéo en haut, la scène au
 * centre, l'inspecteur à droite, la barre d'état en bas.
 */
@Component({
  selector: 'dm-root',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [
    Inspector,
    ScrapButton,
    ScrapIcon,
    ScrapShell,
    ScrapShellAside,
    ScrapShellBrand,
    ScrapShellHead,
    ScrapShellMain,
    ScrapShellStatus,
    ScrapStatusItem,
    ScrapStatusSpacer,
    ScrapStatusbar,
    ScrapThemeToggle,
    Stage,
  ],
  templateUrl: './app.html',
  styleUrl: './app.scss',
  host: { '(document:keydown)': 'onKeydown($event)' },
})
export class App {
  protected readonly ws = inject(Workspace);

  protected readonly summary = computed(() => {
    const s = this.ws.state();
    return s ? `${formatCount(s.frameCount)} frames, ${formatCount(s.keyframeCount)} I-frames` : '';
  });
  protected readonly status = computed(() =>
    this.ws.importing()
      ? 'Import en cours…'
      : this.ws.previewBusy()
        ? "Rendu de l'aperçu…"
        : this.ws.status(),
  );

  constructor() {
    void this.ws.init();
  }

  /** Espace : lecture ou pause. ← et → : image par image. */
  protected onKeydown(event: KeyboardEvent): void {
    if (!this.ws.state()) return;
    const t = event.target as HTMLElement | null;
    // ni une saisie, ni une liste, ni l'entête d'un accordéon, ni un bouton qui a le focus
    if (
      t?.isContentEditable ||
      t?.closest('textarea, select, summary, [role="listbox"], [role="option"]')
    )
      return;
    const typing = t instanceof HTMLInputElement && t.type !== 'checkbox';

    if (event.code === 'Space' || event.key === ' ') {
      if (typing && t.type !== 'range') return;
      event.preventDefault();
      void this.ws.playPause();
      return;
    }
    if (event.key === 'ArrowLeft' || event.key === 'ArrowRight') {
      // un curseur ou un bouton garde ses flèches : régler la densité au
      // clavier ne doit pas faire avancer la timeline
      if (typing || t instanceof HTMLButtonElement) return;
      event.preventDefault();
      this.ws.stepFrame(event.key === 'ArrowLeft' ? -1 : 1);
    }
  }
}
