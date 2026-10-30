import { ChangeDetectionStrategy, Component, computed, inject } from '@angular/core';
import {
  ScrapButton,
  ScrapIcon,
  ScrapKbd,
  ScrapMenu,
  ScrapMenuItem,
  ScrapMenuSeparator,
  ScrapMenuTrigger,
  ScrapProgress,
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
  ScrapToasts,
} from '@scrapnode/scrap-ui';
import { Workspace } from './core/workspace';
import { Inspector } from './inspector/inspector';
import { Stage } from './stage/stage';

/**
 * La coquille de DataMosher, dans la direction « Studio » de la lib : la marque
 * et les menus en haut, avec Exporter en cuivre, la scène au centre,
 * l'inspecteur à droite, la barre d'état en bas, et les toasts par-dessus.
 */
@Component({
  selector: 'dm-root',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [
    Inspector,
    ScrapButton,
    ScrapIcon,
    ScrapKbd,
    ScrapMenu,
    ScrapMenuItem,
    ScrapMenuSeparator,
    ScrapMenuTrigger,
    ScrapProgress,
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
    ScrapToasts,
    Stage,
  ],
  templateUrl: './app.html',
  styleUrl: './app.scss',
  host: { '(document:keydown)': 'onKeydown($event)' },
})
export class App {
  protected readonly ws = inject(Workspace);

  protected readonly status = computed(() =>
    this.ws.importing()
      ? 'Import en cours…'
      : this.ws.preparing()
        ? 'Préparation de la lecture…'
        : this.ws.previewBusy()
          ? "Rendu de l'aperçu…"
          : this.ws.status(),
  );

  constructor() {
    void this.ws.init();
  }

  /** Fichier › Ouvrir une vidéo : le même import que la zone de dépôt. */
  protected onPick(event: Event): void {
    const input = event.target as HTMLInputElement;
    const file = input.files?.[0];
    // vidé, pour qu'un second choix du même fichier redéclenche l'import
    input.value = '';
    if (file) void this.ws.import(file);
  }

  /** Espace : lecture ou pause. ← et → : image par image. */
  protected onKeydown(event: KeyboardEvent): void {
    if (!this.ws.state()) return;
    const t = event.target as HTMLElement | null;
    // ni une saisie, ni une liste, ni un menu, ni l'entête d'un accordéon
    if (
      t?.isContentEditable ||
      t?.closest('textarea, select, summary, [role="listbox"], [role="option"], [role="menu"]')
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
