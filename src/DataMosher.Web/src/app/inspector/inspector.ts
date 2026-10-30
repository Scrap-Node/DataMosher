import { ChangeDetectionStrategy, Component, computed, inject } from '@angular/core';
import {
  ScrapButton,
  ScrapCallout,
  ScrapChoice,
  ScrapDisclosure,
  ScrapDropzone,
  ScrapIcon,
  ScrapIconButton,
  ScrapKbd,
  ScrapNumberField,
  ScrapOption,
  ScrapPanel,
  ScrapProp,
  ScrapProps,
  ScrapSelect,
  ScrapSlider,
  ScrapSwitch,
} from '@scrapnode/scrap-ui';
import type { Operator, Scope } from '../core/api';
import { formatCount, formatFps, formatHex } from '../core/format';
import { ownCount, type FrameRange } from '../core/sequence';
import { Workspace } from '../core/workspace';

/** « 61 frames, de 120 à 180, dont 5 I-frames », ou « la frame 120 (P-frame) ». */
function describe(range: FrameRange, info: { count: number; keyframes: number }): string {
  if (info.count === 1)
    return `La frame ${formatCount(range.first)} (${info.keyframes ? 'I-frame' : 'P-frame'}).`;
  const keys = info.keyframes
    ? `, dont ${formatCount(info.keyframes)} I-frame(s)`
    : ', que des P-frames';
  return `${formatCount(info.count)} frames, de ${formatCount(range.first)} à ${formatCount(range.last)}${keys}.`;
}

/**
 * L'inspecteur, dans un panneau « Réglages » : le fichier, la sélection, le
 * copier-coller et la destruction, puis les actions de montage dans le pied,
 * toujours à portée. La lecture vit dans le transport, sous la scène. Tous
 * les réglages vivent dans l'espace de travail ; ce composant ne fait que les
 * présenter.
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
    ScrapIconButton,
    ScrapKbd,
    ScrapNumberField,
    ScrapOption,
    ScrapPanel,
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
  /**
   * Quand plusieurs frames jouent à la frame courante, laquelle est montrée :
   * une copie de sa duplication, ou une frame collée après elle.
   */
  protected readonly slotLabel = computed(() => {
    const state = this.ws.state();
    const sources = this.ws.sourcesHere();
    if (!state || sources.length <= 1) return null;
    const own = ownCount(state, this.ws.currentFrame());
    const pasted = sources.length - own;
    const slot = this.ws.slot();
    if (slot < own) {
      const then = pasted > 0 ? `, puis ${formatCount(pasted)} frame(s) collée(s)` : '';
      return own > 1
        ? `Copie ${slot + 1} sur ${own}${then}. ←/→ pour les parcourir.`
        : `Suivie de ${formatCount(pasted)} frame(s) collée(s). ←/→ pour les parcourir.`;
    }
    return (
      `Frame collée ${formatCount(slot - own + 1)} sur ${formatCount(pasted)}, ` +
      `copiée de la frame ${formatCount(sources[slot])}. ←/→ pour les parcourir.`
    );
  });
  protected readonly selectionLabel = computed(() => {
    const info = this.ws.selectionInfo();
    return info.count > 1 ? `Sélection : ${describe(this.ws.selection(), info)}` : null;
  });
  protected readonly clipboardLabel = computed(() => {
    const range = this.ws.clipboard();
    const info = this.ws.clipboardInfo();
    return range && info
      ? describe(range, info)
      : 'Vide : sélectionne une frame ou une plage, puis copie-la.';
  });
  protected readonly pasteReadout = computed(() => {
    if (!this.ws.clipboard()) return null;
    const total = this.ws.pasteTotal();
    if (total === 0) return 'Rien à coller : la copie ne contient que des I-frames.';
    return `Ajoutera ${formatCount(total)} frame(s) après la frame ${formatCount(this.ws.currentFrame())}.`;
  });
  protected readonly pastesHereLabel = computed(() => {
    const n = this.ws.pastesHere().length;
    return `${n} collage(s) après cette frame : ${formatCount(this.ws.pastedHere())} frame(s) en plus.`;
  });

  /** Le moteur relève la taille de bloc au minimum utile de l'opérateur : on le dit. */
  protected readonly effectiveBlock = computed(() => {
    const e = this.ws.estimate();
    return e && e.effectiveBlockSize !== this.ws.blockSize() ? e.effectiveBlockSize : null;
  });
  protected readonly canDestroy = computed(() => (this.ws.estimate()?.regions ?? 0) > 0);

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
