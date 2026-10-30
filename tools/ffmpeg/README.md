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
| `osx-x64` | idem, cross-compilé depuis un Mac arm64 (`-arch x86_64`, `--enable-cross-compile`) ; demande `nasm` | ✅ Couvert |
| `win-x64` | [BtbN/FFmpeg-Builds](https://github.com/BtbN/FFmpeg-Builds), variante `-lgpl-` | ✅ Couvert |
| `win-arm64` | idem | ✅ Couvert |

Les binaires macOS visent macOS 12.0 (`MACOS_MIN` dans le script), comme le
runtime .NET 9 embarqué. Sans cette option, clang vise la version du Mac qui
compile, et ffmpeg ne tournerait sur aucun macOS plus ancien : `otool -l ffmpeg
| grep minos` doit afficher `12.0`.

`fetch-ffmpeg.sh` documente et reproduit exactement les options de
compilation utilisées (`./configure` affiche lui-même `License: LGPL version
2.1 or later` en résumé — le garde-fou empirique à surveiller si ce script
évolue).

## ffmpeg dans le .app macOS et Gatekeeper

ffmpeg tué (`SIGKILL`, code 137) une fois dans le `.app` : c'était la
quarantaine. Un fichier téléchargé, puis dézippé par Utilitaire d'archive,
porte l'attribut `com.apple.quarantine`, et chaque fichier du `.app` aussi.
Gatekeeper ne juge pas un exécutable imbriqué seul, il juge le bundle qui le
contient :

| Bundle | ffmpeg en quarantaine |
|---|---|
| hors de tout bundle | tué |
| dans un bundle en quarantaine, non signé | l'app entière est « endommagée », aucun moyen de l'ouvrir sauf `xattr` |
| dans un bundle en quarantaine, signé ad-hoc | l'app est « non ouverte », Réglages Système propose « Ouvrir quand même » |
| dans un bundle sorti de quarantaine (`xattr -dr com.apple.quarantine`) | tourne |

`bundle-mac-app.sh` signe donc le bundle entier, ad-hoc : chaque fichier de
`Contents/MacOS` d'abord, puis le bundle, sans `--deep`. Les `.dll` et
`wwwroot/` y sont traités comme du code imbriqué : leur signature est rangée
dans leurs attributs étendus, que `ditto -c -k --sequesterRsrc` conserve dans
le zip et qu'Utilitaire d'archive restaure.

Sans rapport avec Windows : `win-x64`/`win-arm64` n'ont pas cette notion de
bundle applicatif signé de la même façon — ce risque est spécifique à macOS.
