# ffmpeg embarqué

Binaires `ffmpeg`/`ffprobe`, un jeu par RID .NET, embarqués dans
`DataMosher.Desktop` pour l'autonomie à l'exécution (voir le plan). **Pas
versionnés dans le dépôt** — trop gros pour git, et reproductibles à la
demande via [`fetch-ffmpeg.sh`](fetch-ffmpeg.sh) :

```bash
tools/ffmpeg/fetch-ffmpeg.sh all
# ou un seul RID : tools/ffmpeg/fetch-ffmpeg.sh osx-arm64
```

## Licence : LGPL uniquement

DataMosher n'a besoin que du décodage natif (h264, hevc, vp8/vp9, mjpeg...
tous intégrés à `libavcodec`, sans bibliothèque externe) et de l'encodeur
`mpeg4` natif (XVID) pour la sortie — jamais `libx264`/`libx265`, qui
forceraient une build GPL. Voir [`LICENSE-LGPLv3.txt`](LICENSE-LGPLv3.txt)
(présent après le premier `fetch-ffmpeg.sh`).

L'export MP4 encode en H.264 avec l'encodeur de l'OS, sans rien embarquer de plus :
`h264_videotoolbox` sur macOS (`--enable-videotoolbox`, que `--disable-autodetect`
écarterait sinon) et `h264_mf` sous Windows, déjà dans les builds BtbN. Les
frameworks système ne changent pas la licence. Un binaire osx-arm64 compilé avant
cette option n'a pas VideoToolbox : l'export se rabat alors sur le MPEG-4, et le
test `EmbeddedFfmpeg_EncodesTheMp4` le signale. Relancer `fetch-ffmpeg.sh osx-arm64`.

| RID | Source | Statut |
|---|---|---|
| `osx-arm64` | Compilé depuis les sources officielles ffmpeg.org | ✅ Couvert |
| `win-x64` | [BtbN/FFmpeg-Builds](https://github.com/BtbN/FFmpeg-Builds), variante `-lgpl-` | ✅ Couvert |
| `win-arm64` | idem | ✅ Couvert |
| `osx-x64` | — | ❌ Pas encore : nécessite une machine Intel, une cross-compilation (osxcross), ou un runner CI macOS x64. À faire avant une release visant les Mac Intel. |

`fetch-ffmpeg.sh` documente et reproduit exactement les options de
compilation utilisées (`./configure` affiche lui-même `License: LGPL version
2.1 or later` en résumé — le garde-fou empirique à surveiller si ce script
évolue).

## ⚠️ À régler avant la release (Task #8) : signature du .app macOS

Constaté empiriquement en testant l'embarquement réel (pas supposé) : une
fois publié dans `DataMosher.app/Contents/MacOS/ffmpeg-bin/ffmpeg` (le vrai
bundle produit par `dotnet publish` + `bundle-mac-app.sh`, avec son
`Info.plist`), le binaire ffmpeg — pourtant identique octet pour octet, avec
une signature ad-hoc valide (`codesign --verify` la trouve saine) — se fait
tuer (`SIGKILL`, code 137) à chaque tentative d'exécution.

Ce qui a été vérifié :
- Le même binaire, copié tel quel n'importe où EN DEHORS d'un bundle `.app`
  (même dans un dossier nommé `Fake.app/Contents/MacOS/...` sans vrai
  `Info.plist`), s'exécute normalement, de façon répétée. Le problème est
  donc spécifique au fait de finir dans un VRAI bundle applicatif reconnu
  (LaunchServices/Gatekeeper), pas à la copie en tant que telle ni au nom du
  dossier.
- `codesign --deep --force --sign - DataMosher.app` échoue sur ce bundle
  assemblé à la main : d'abord bloqué par un xattr `com.apple.FinderInfo`
  résiduel sur le dossier `.app` lui-même (`xattr -cr` le règle), puis par
  "bundle format unrecognized" — l'heuristique de détection de bundles
  imbriqués de `--deep` se perd dans l'arborescence `wwwroot/_content/...`
  (des noms de dossiers avec un point, ex. `DataGlitchCore.Ui`, qu'elle
  prend pour des bundles). Signer d'abord les binaires imbriqués puis le
  bundle englobant SANS `--deep` (l'ordre recommandé par Apple) s'est heurté
  à des erreurs différentes ("is already signed", "code has no resources
  but signature indicates they must be present") pas résolues dans le temps
  disponible.

Piste la plus prometteuse, pas encore essayée : ne PAS placer `ffmpeg-bin/`
À L'INTÉRIEUR du bundle (`Contents/MacOS/` est précisément la zone que
Gatekeeper scrute le plus). Le poser comme simple voisin de
`DataMosher.app` dans le dossier de publication (`publish/ffmpeg-bin/` à
côté de `publish/DataMosher.app`, tous deux distribués ensemble dans la même
archive/DMG) contourne entièrement la validation "cohérence de bundle"
puisqu'il n'est alors plus techniquement DANS le bundle. Demanderait
d'ajuster la convention de résolution de `FfmpegRunner.Resolve` (chercher
`../ffmpeg-bin/` en plus de `ffmpeg-bin/` quand l'exécutable tourne depuis
`Contents/MacOS/`) et le câblage `DataMosher.Desktop.csproj` /
`bundle-mac-app.sh` en conséquence.

Sans rapport avec Windows : `win-x64`/`win-arm64` n'ont pas cette notion de
bundle applicatif signé de la même façon — ce risque est spécifique à macOS.
