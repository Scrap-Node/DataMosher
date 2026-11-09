# DataMosher

Datamoshing vidéo : parcourir un film, sélectionner des I-frames, les
supprimer, dupliquer des P-frames, voir le résultat — même philosophie que
[DataBender](https://github.com/Scrap-Node/DataBender) (databending audio),
appliquée à la vidéo.

**État actuel : fonctionnel de bout en bout.** Import (avec transcodage
ffmpeg embarqué pour les sources non-AVI), timeline avec vignettes,
suppression d'I-frames et duplication de P-frames, aperçu avant/après —
avec une vraie **lecture** (séquence de JPEG servie en HTTP local et jouée
côté client, les deux écrans Original/Moshé synchronisés image par image),
export — plus un second module de **destruction d'octets multi-régions**
(même moteur que DataBender, appliqué aux payloads vidéo sans jamais
corrompre le conteneur), avec son propre historique annuler/refaire
indépendant de celui du montage. Reste l'empaquetage/release (Mac +
Windows). Voir le plan : `~/.claude/plans/ok-consid-rons-le-soft-warm-axolotl.md`.

## Format cible

**AVI + MPEG-4 Part 2** (Xvid/DivX), validé empiriquement (I-frame deletion,
P-frame duplication, databending d'octets sur les payloads — zéro erreur de
décodage, effets attendus obtenus). Les sources non-AVI seront transcodées à
l'import via ffmpeg embarqué.

## Structure

| Projet | Rôle |
|---|---|
| `DataMosher.Core` | `Riff.Walk` récursif, `AviIndex.Parse` (index de frames typées I/P), `AviRegions` (masque de destruction multi-régions), `MoshSequence` (le montage du core appliqué aux frames : I-frames comme unités clés) + `AviWriter`, `FfmpegRunner`/import/vignettes/cache, `FfmpegFrames` (extraction JPEG par lot pour la lecture). |
| `DataMosher.Server` | L'API (`/api`) et le service du front, partagés par les deux hôtes ; compile `DataMosher.Web` dans son `wwwroot`. Chaque vidéo importée a sa session : AVI source, montage, journal de destruction, aperçus et clips de lecture dans un dossier temporaire. |
| `DataMosher.Web` | Le front, en Angular, sur [`@scrapnode/scrap-ui`](https://github.com/Scrap-Node/ScrapUI) : timeline de frames, sélection, aperçu avant/après, transport de lecture, module Destruction. |
| `DataMosher.WebHost` | Hôte web, ouvert dans un navigateur. |
| `DataMosher.Desktop` | Hôte natif Mac/Windows (Photino.NET + Kestrel in-process, sans navigateur) : le même serveur. |
| `DataMosher.Core.Tests`, `DataMosher.Server.Tests` | Tests du moteur et de l'API (ffmpeg requis sur le PATH). |

Le cœur de destruction d'octets (`FileBuffer`, `OperationJournal`,
`DestructionEngine`, `DiffMap`, `ViewWindow`…) et le montage d'une suite d'unités
(`SequenceScript` : supprimer, répéter, coller, avec son historique) viennent du dépôt
**[DataGlitchCore](https://github.com/Scrap-Node/DataGlitchCore)**, partagé avec
DataBender. L'interface n'en vient plus : elle vit dans `DataMosher.Web`, construite
avec la lib commune.

### Le serveur et le front

Le montage, la destruction et tout ce qui passe par ffmpeg restent côté serveur. Le
front reçoit l'état de la timeline (un jeu de drapeaux par frame : I-frame,
supprimée, dupliquée, touchée par une destruction) et l'adresse des images à
montrer ; il dessine la timeline et gère son zoom seul.

| Requête | Rôle |
|---|---|
| `POST /api/videos?gop=&maxMb=` | importe une vidéo : conversion en AVI MPEG-4, index des frames |
| `GET /api/videos/{id}/frames/{n}/original.jpg`, `moshed.jpg?h=` | les deux aperçus ; `h` est le hash de l'état moshé, qui rend l'adresse stable |
| `POST /api/videos/{id}/frames/{n}/delete`, `duplicate`, `clear` | le montage |
| `POST /api/videos/{id}/script/undo`, `redo`, `reset` | l'historique du montage |
| `GET /api/videos/{id}/destruction/estimate` | ce qu'une passe toucherait, annoncé avant de détruire |
| `POST /api/videos/{id}/destruction` (+ `/undo`, `/redo`, `/reset`) | la destruction d'octets et son journal |
| `POST /api/videos/{id}/playback?frame=` | prépare la lecture autour d'une frame : deux séquences de JPEG |
| `POST /api/videos/{id}/exports?format=mp4\|avi&save=` | lance un export ; `save=true` : app native, « Enregistrer sous » |
| `GET /api/videos/{id}/exports/{job}` | où en est l'export : état, progression, encodeur |
| `GET /api/videos/{id}/exports/{job}/file` | l'export fini, à télécharger (`…-moshed.mp4`, `…-moshed.avi`) |
| `DELETE /api/videos/{id}/exports/{job}` | annule l'export : ffmpeg s'arrête, aucun fichier ne reste |
| `GET /api/host` | `saveDialog` : l'hôte a-t-il un « Enregistrer sous » |

**L'export** part de l'AVI moshé déjà rendu pour l'aperçu. Le **MP4**, sur le bouton
Exporter, fige l'effet tel que l'app le montre : l'AVI est décodé par ffmpeg comme
pour les aperçus, puis réencodé en H.264 par l'encodeur de l'OS
(`h264_videotoolbox`, `h264_mf`), ou en MPEG-4 à défaut, sans son. Il s'encode en
arrière-plan, avec progression et annulation. L'**AVI moshé** tel quel est dans le
menu Fichier. Dans un navigateur, l'export fini se télécharge depuis son adresse ;
dans l'app native, la WebView ne téléchargeant pas, le serveur ouvre le dialogue
« Enregistrer sous » de Photino et écrit lui-même le fichier, tout ou rien
(`ExportFile` de DataGlitchCore).

Pour une I-frame supprimée, l'aperçu moshé montre la première frame survivante qui
suit : c'est elle qui joue à cette place, et elle qui porte la bavure.

### L'interface

L'écran suit la direction « Studio » de la lib (inspirée d'Adobe Spectrum 2), comme
celui de DataBender :

- en haut, les menus Fichier, Édition et Affichage, et Exporter, le bouton cuivre ;
- l'onglet de la vidéo ouverte, avec une pastille cuivre dès qu'elle diffère de
  l'original ;
- dessous, **un seul cadre** : mini-carte, règle en secondes, timeline d'une frame
  par tic, puis l'original et le moshé côte à côte (clic droit pour les inverser),
  avec leurs étiquettes dans une colonne à gauche ;
- le transport, collé sous le cadre : retour au début, lecture, boucle, minutage,
  numéro de frame, vitesse et zoom ;
- à droite, l'inspecteur dans un panneau « Réglages » : Fichier, Sélection et
  Destruction, avec les actions du montage dans le pied, toujours à portée.

Une passe de destruction s'annonce par un toast qui propose de l'annuler ; l'export
terminé et les erreurs passent aussi par des toasts. Le clic sur la timeline déplace
la tête de lecture, et sur une I-frame bascule sa suppression ; Maj+clic étend la
sélection. ⌘C copie la sélection (Ctrl+C sous Windows), ⌘V la colle après la frame
courante, N fois, avec ou sans ses I-frames : la vidéo s'allonge, et un trait vert
marque le point de collage sur la timeline. Les frames qui jouent à une même position
(copies d'une duplication, frames collées) se parcourent une à une avec ← et →.

### Sous-module DataGlitchCore

Consommé en **sous-module git** (`/DataGlitchCore`) + `ProjectReference`, en
attendant sa publication en paquet NuGet (`DataGlitchCore`), qui le remplacera.

```bash
git clone --recurse-submodules <url-de-ce-dépôt>
# ou, après un clone classique :
git submodule update --init
```

## Lancer

Il faut le SDK .NET 9, **Node.js** (version LTS, la compilation construit aussi le
front) et ffmpeg/ffprobe, embarqués dans `ffmpeg-bin/` à côté de l'application ou
présents sur le PATH.

```bash
# web, sur http://localhost:5065
dotnet run --project src/DataMosher.WebHost --launch-profile http

# natif (macOS/Windows)
dotnet run --project src/DataMosher.Desktop

# le front avec rechargement à chaud : l'API tourne à côté, ng serve lui renvoie /api
dotnet run --project src/DataMosher.WebHost --launch-profile http -p:SkipWebBuild=true
cd src/DataMosher.Web && npm start   # http://localhost:4200
```

## Tester

```bash
dotnet test                          # moteur et API (ffmpeg requis)
cd src/DataMosher.Web && npm test    # logique du front
```

## Licence

Apache 2.0, voir `LICENSE` et `NOTICE`. La licence porte sur le code : elle ne
cède ni le nom « Scrap », ni les logos, ni les autres signes distinctifs des
projets Scrap Node.

L'app native embarque des composants tiers, chacun sous sa licence : ffmpeg
(LGPL 2.1 ou ultérieure), le runtime .NET, Photino, le chargeur WebView2 sous
Windows et les paquets du front. [`THIRD-PARTY-NOTICES.md`](THIRD-PARTY-NOTICES.md)
les recense. La publication le copie à côté de l'exécutable, avec `LICENSE`,
`NOTICE` et les licences du runtime ; celles de ffmpeg vont dans `ffmpeg-bin/`.
La LGPL demande aussi de publier les sources de ffmpeg au même endroit que l'app :
voir [`tools/ffmpeg/README.md`](tools/ffmpeg/README.md).
