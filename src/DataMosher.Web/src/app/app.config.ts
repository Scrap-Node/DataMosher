import {
  ApplicationConfig,
  inject,
  provideAppInitializer,
  provideBrowserGlobalErrorListeners,
} from '@angular/core';
import { ScrapTheme } from '@scrapnode/scrap-ui';

export const appConfig: ApplicationConfig = {
  providers: [
    provideBrowserGlobalErrorListeners(),
    // Le thème clair est celui de l'app. Sans choix mémorisé, ScrapTheme
    // suivrait le système : on le fixe au clair. La bascule de l'en-tête passe
    // en sombre, et ce choix-là est mémorisé.
    provideAppInitializer(() => {
      const theme = inject(ScrapTheme);
      if (theme.preference() === 'system') theme.set('light');
    }),
  ],
};
