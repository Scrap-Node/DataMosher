# Banc de mesure

Le banc de la refonte du buffer de DataGlitchCore
([spec](https://github.com/Scrap-Node/documentation/blob/docs/dataglitchcore-buffer/specs/dataglitchcore-buffer.md),
§13.3), côté DataMosher. Il tourne hors CI, sur la machine de référence (D15) : il
demande des AVI de plusieurs centaines de Mo et plusieurs Go de mémoire. La CI ne
fait que le compiler, pour qu'il suive l'API.

```bash
dotnet run -c Release -p:SkipWebBuild=true --project bench/DataMosher.Bench -- --label base --ceiling
```

À lancer depuis la racine du dépôt : le compte rendu note les commits de DataMosher
et du sous-module. Il s'écrit dans `bench/mesures/<date>-<label>.md`, avec sa version
JSON, et sur la sortie standard.

## Ce qu'il mesure

Pour chaque AVI (256 Mio, et le plus gros AVI sans OpenDML, juste sous 1 Gio), dans
un processus neuf :

- le chargement, comme à l'import : buffer, index des frames, cadence ;
- des passes par défaut (Xor, densité 15 %, blocs de 64 o, toutes les frames) ;
- après 1, 10 et 20 passes :
  - la mémoire : le tas managé après une collecte complète, et l'empreinte du
    processus (`phys_footprint`, ce qu'affiche le Moniteur d'activité) ;
  - l'export AVI : le rendu de `mosh.avi`, puis sa copie. Son pic d'empreinte et ce
    qu'il alloue sur le tas ;
  - annuler et rétablir, avec le recalcul des frames touchées que fait l'API ;
- le retour à l'original, en fin de série.

Les AVI sont fabriqués par ffmpeg avec les réglages de l'import (mpeg4/XVID, GOP 12,
q5), sur une mire 1080p bruitée, et gardés dans `--data` (par défaut
`$TMPDIR/dgc-bench`). `--ceiling` vérifie aussi qu'un AVI de plus d'1 Gio, que ffmpeg
écrit en OpenDML, est refusé par `AviIndex` (§2.3).

## Garde-fou

Avant la refonte, chaque passe coûte environ la moitié de la taille du fichier en
mémoire. Le banc s'arrête avant de dépasser `--max-gb` d'empreinte (9 Go par défaut),
et saute un export dont le pic attendu dépasserait cette limite. Il le dit dans le
compte rendu.

Les vues zoomées et dézoomées de la spec sont celles de DataBender : DataMosher n'a pas
de vue sur les octets. La fusion n'existe qu'à partir du lot 3.
