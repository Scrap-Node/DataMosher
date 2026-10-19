import { ChangeDetectionStrategy, Component, computed, inject } from '@angular/core';
import {
  ScrapButton,
  ScrapCallout,
  ScrapChoice,
  ScrapDisclosure,
  ScrapDropzone,
  ScrapIcon,
  ScrapKbd,
  ScrapNumberField,
  ScrapOption,
  ScrapProp,
  ScrapProps,
  ScrapSelect,
  ScrapSlider,
  ScrapSwitch,
} from '@scrap-node/scrap-ui';
import type { Operator, Scope } from '../core/api';
import { formatCount, formatFps, formatHex } from '../core/format';
import { Player } from '../core/player';
import { Workspace } from '../core/workspace';

/**
 * L'inspecteur : le fichier, la sélection, la destruction et la lecture, puis
 * les actions de montage. Tous les réglages vivent dans l'espace de travail ;
 * ce composant ne fait que les présenter.
 */
@Component({
  selector: 'dm-inspector',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [
    ScrapButton,
    ScrapCallout,
    ScrapChoice,
    ScrapDisclosure,
    ScrapDropzone,
    ScrapIcon,
    ScrapKbd,
    ScrapNumberField,
    ScrapOption,
    ScrapProp,
    ScrapProps,
    ScrapSelect,
    ScrapSlider,
    ScrapSwitch,
  ],
  templateUrl: './inspector.html',
  styleUrl: './inspector.scss',
})
export class Inspector {
  protected readonly ws = inject(Workspace);
  protected readonly player = inject(Player);

  protected readonly scopes: { value: Scope; label: string }[] = [
    { value: 'All', label: 'Toutes les frames' },
    { value: 'KeyframesOnly', label: 'I-frames seulement' },
    { value: 'InterFramesOnly', label: 'P-frames seulement' },
    { value: 'CurrentFrame', label: 'Frame courante' },
  ];

  protected readonly operators: { value: Operator; label: string }[] = [
    { value: 'Zero', label: 'Zéro (trous)' },
    { value: 'Fixed', label: 'Valeur fixe' },
    { value: 'Xor', label: 'XOR (bruit réversible)' },
    { value: 'BitShift', label: 'Rotation de bits' },
    { value: 'Reverse', label: 'Inversion du bloc' },
    { value: 'ShiftBlock', label: 'Écho / traînée' },
    { value: 'DuplicateBlock', label: 'Répétition de motif' },
  ];

  protected readonly hex = formatHex;
  protected readonly times = (v: number) => `×${v}`;

  protected readonly fps = computed(() => formatFps(this.ws.state()?.fps ?? 0));
  protected readonly frameLabel = computed(
    () =>
      `${formatCount(this.ws.currentFrame())} / ${formatCount(Math.max(0, this.ws.frameCount() - 1))}`,
  );
  protected readonly frameType = computed(() => {
    const kind = this.ws.isKeyframe() ? 'I-frame' : 'P-frame';
    if (this.ws.isDeleted()) return `${kind}, supprimée`;
    const times = this.ws.duplicatedTimes();
    return times > 0 ? `${kind}, dupliquée ×${times}` : kind;
  });
  /** Le moteur relève la taille de bloc au minimum utile de l'opérateur : on le dit. */
  protected readonly effectiveBlock = computed(() => {
    const e = this.ws.estimate();
    return e && e.effectiveBlockSize !== this.ws.blockSize() ? e.effectiveBlockSize : null;
  });
  protected readonly canDestroy = computed(() => (this.ws.estimate()?.regions ?? 0) > 0);
  protected readonly playLabel = computed(() =>
    this.ws.preparing() ? 'Préparation…' : this.player.playing() ? 'Pause' : 'Lire',
  );

  protected onFiles(files: File[]): void {
    if (files[0]) void this.ws.import(files[0]);
  }

  protected onRejected(): void {
    this.ws.error.set('Seules les vidéos sont acceptées : AVI, MP4, MOV ou MKV.');
  }

  protected checked(event: Event): boolean {
    return (event.target as HTMLInputElement).checked;
  }
}
