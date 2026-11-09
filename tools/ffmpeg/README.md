# ffmpeg embarqué

Binaires `ffmpeg`/`ffprobe`, un jeu par RID .NET, embarqués dans
`DataMosher.Desktop` pour l'autonomie à l'exécution (voir le plan). **Pas
versionnés dans le dépôt** — trop gros pour git, et reproductibles à la
demande via [`fetch-ffmpeg.sh`](fetch-ffmpeg.sh) :

```bash
tools/ffmpeg/fetch-ffmpeg.sh all
# ou un seul RID : tools/ffmpeg/fetch-ffmpeg.sh win-x64
```

Le script compile tout depuis l'archive officielle de ffmpeg.org, vérifiée par son
empreinte SHA-256. Il prépare aussi, en versions épinglées, la chaîne de
compilation Windows [llvm-mingw](https://github.com/mstorsjo/llvm-mingw) et
l'assembleur [nasm](https://www.nasm.us) (pour `osx-x64` et `win-x64`), dans
`~/.cache/datamosher-ffmpeg`, hors du dépôt et d'iCloud. Il suffit des outils en
ligne de commande de Xcode.

## Licence : LGPL 2.1 ou ultérieure

DataMosher n'a besoin que du décodage natif (h264, hevc, vp8/vp9, mjpeg...
tous intégrés à `libavcodec`, sans bibliothèque externe) et de l'encodeur
`mpeg4` natif (XVID) pour la sortie — jamais `libx264`/`libx265`, qui
forceraient une build GPL. `--disable-autodetect` garantit qu'aucune
bibliothèque externe n'entre par hasard : la licence ne dépend que des options
listées dans le script, et `configure` doit afficher `License: LGPL version 2.1
or later`. Le script s'arrête sinon.

L'export MP4 encode en H.264 avec l'encodeur de l'OS, sans rien embarquer de plus :
`h264_videotoolbox` sur macOS (`--enable-videotoolbox`) et `h264_mf` sous Windows
(`--enable-mediafoundation`, plus `--enable-d3d11va`, sans lequel ffmpeg 8.1 ne le
compile pas). Ces API système ne changent pas la licence. Un binaire osx-arm64
compilé avant cette option n'a pas VideoToolbox : l'export se rabat alors sur le
MPEG-4, et le test `EmbeddedFfmpeg_EncodesTheMp4` le signale. Relancer
`fetch-ffmpeg.sh osx-arm64`.

| RID | Source | Statut |
|---|---|---|
| `osx-arm64` | Compilé depuis les sources officielles ffmpeg.org | ✅ Couvert |
| `osx-x64` | idem, cross-compilé depuis un Mac arm64 (`-arch x86_64`, `--enable-cross-compile`) | ✅ Couvert |
| `win-x64` | idem, cross-compilé depuis macOS avec llvm-mingw | ✅ Couvert, à tester sous Windows |
| `win-arm64` | idem | ✅ Couvert, à tester sous Windows |

Les binaires macOS visent macOS 12.0 (`MACOS_MIN` dans le script), comme le
runtime .NET 9 embarqué. Sans cette option, clang vise la version du Mac qui
compile, et ffmpeg ne tournerait sur aucun macOS plus ancien : `otool -l ffmpeg
| grep minos` doit afficher `12.0`.

Les builds Windows venaient auparavant de
[BtbN/FFmpeg-Builds](https://github.com/BtbN/FFmpeg-Builds). Leur variante `-lgpl-`
est en LGPL v3 et liée à une soixantaine de bibliothèques externes (libxml2,
freetype, harfbuzz, dav1d, libvpx...), dont il aurait fallu livrer les licences et
les sources. Elle téléchargeait aussi `latest`, ce qui empêchait de savoir quelles
sources correspondaient à un binaire.

## Ce qui part avec l'app

`fetch-ffmpeg.sh` pose dans chaque `<rid>/`, à côté des binaires :

- `COPYING.LGPLv2.1` et `LICENSE.md`, tirés de l'archive ffmpeg ;
- `SOURCES.txt` : version, empreinte et adresse des sources, chaîne de
  compilation et options de `configure`.

`DataMosher.Desktop.csproj` copie tout le dossier du RID publié dans
`ffmpeg-bin/`. Le `THIRD-PARTY-NOTICES.md` de l'app y renvoie.

## Publier une version : les sources de ffmpeg

La LGPL demande que les sources de ffmpeg soient disponibles **au même endroit
que l'app**. `SOURCES.txt` annonce qu'elles sont jointes à chaque release GitHub
de DataMosher : à chaque release qui contient l'app, joindre aussi
`tools/ffmpeg/sources/ffmpeg-8.1.tar.xz`. Le script l'y dépose, et `.gitignore`
l'écarte du dépôt. Le script de compilation, public avec le dépôt, complète ces
sources.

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
