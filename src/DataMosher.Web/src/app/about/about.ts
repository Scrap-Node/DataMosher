import { ChangeDetectionStrategy, Component, model } from '@angular/core';
import { ScrapModal } from '@scrapnode/scrap-ui';

/**
 * À propos : la licence de DataMosher et les composants tiers que l'app
 * embarque. Les textes complets sont livrés avec l'app, à côté de
 * l'exécutable (voir THIRD-PARTY-NOTICES.md à la racine du dépôt).
 */
@Component({
  selector: 'dm-about',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [ScrapModal],
  templateUrl: './about.html',
  styleUrl: './about.scss',
})
export class About {
  readonly open = model(false);
}
