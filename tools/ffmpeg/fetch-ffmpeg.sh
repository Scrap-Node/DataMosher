#!/bin/sh
# Récupère (compile ou télécharge) les binaires ffmpeg/ffprobe embarqués par
# DataMosher, un jeu par RID .NET, dans tools/ffmpeg/<rid>/. Ces binaires ne
# sont PAS versionnés dans le dépôt (trop gros, git gère mal les gros
# binaires qui changent) — ce script est la source de vérité reproductible,
# à relancer après un clone ou avant un empaquetage (voir Task #8).
#
# Licence : LGPL uniquement, jamais de build GPL — voir LICENSE-LGPLv3.txt
# dans ce dossier. DataMosher n'a besoin QUE du décodage natif (h264, hevc,
# vp8/vp9, mjpeg... tous intégrés à libavcodec, aucune bibliothèque externe
# requise) et de l'encodeur mpeg4 natif (XVID) — jamais de libx264/libx265,
# qui forceraient une build GPL.
#
# L'export MP4 encode en H.264 avec l'encodeur de l'OS, sans rien embarquer :
# VideoToolbox sur macOS (activé ci-dessous : --disable-autodetect l'écarte
# sinon), Media Foundation sous Windows (h264_mf, déjà dans les builds
# BtbN). Un framework système ne change pas la licence : toujours LGPL.
#
#   osx-arm64   : compilé depuis les sources officielles ffmpeg.org, avec
#                 les mêmes options que ci-dessous — reproductible, aucune
#                 dépendance à un tiers pour la licence.
#   win-x64, win-arm64 : téléchargés depuis BtbN/FFmpeg-Builds (GitHub), qui
#                 publie explicitement des variantes "-lgpl-" avec les
#                 options de configure dans leurs workflows CI publics
#                 (auditable, largement utilisé pour cet usage précis).
#   osx-x64     : PAS ENCORE COUVERT — nécessite soit une machine Intel, soit
#                 une cross-compilation (osxcross) ou un runner CI macOS x64
#                 dédié, aucun des deux disponible dans cet environnement.
#                 À faire avant la release (Task #8) si le support Intel Mac
#                 est requis.
set -eu

HERE="$(cd "$(dirname "$0")" && pwd)"
FFMPEG_VERSION="8.1"

# ---------------------------------------------------------------------------
# macOS arm64 : compilation depuis les sources
# ---------------------------------------------------------------------------
fetch_osx_arm64() {
    workdir=$(mktemp -d)
    echo "== osx-arm64 : téléchargement des sources ffmpeg $FFMPEG_VERSION =="
    curl -sL -o "$workdir/ffmpeg.tar.xz" "https://ffmpeg.org/releases/ffmpeg-$FFMPEG_VERSION.tar.xz"
    tar xf "$workdir/ffmpeg.tar.xz" -C "$workdir"
    src="$workdir/ffmpeg-$FFMPEG_VERSION"
    dist="$workdir/dist"

    echo "== osx-arm64 : configure (LGPL only, --disable-autodetect pour rester portable) =="
    # --enable-videotoolbox : h264_videotoolbox pour l'export MP4. Il ne lie
    # que des frameworks présents sur tout macOS, donc reste portable.
    (cd "$src" && ./configure \
        --prefix="$dist" \
        --disable-shared --enable-static \
        --disable-doc --disable-ffplay --disable-debug \
        --disable-autodetect \
        --enable-videotoolbox \
        --arch=arm64 --enable-neon)
    # "License: LGPL version 2.1 or later" doit apparaître dans le résumé de
    # configure ci-dessus — c'est le garde-fou : si un jour ce script gagne
    # un --enable-xxx qui bascule en GPL, ce message change et doit alerter.

    echo "== osx-arm64 : compilation =="
    (cd "$src" && make -j"$(sysctl -n hw.ncpu 2>/dev/null || echo 4)")

    mkdir -p "$HERE/osx-arm64"
    cp "$src/ffmpeg" "$src/ffprobe" "$HERE/osx-arm64/"
    chmod +x "$HERE/osx-arm64/ffmpeg" "$HERE/osx-arm64/ffprobe"
    rm -rf "$workdir"
    echo "== osx-arm64 : OK -> $HERE/osx-arm64/ =="
}

# ---------------------------------------------------------------------------
# Windows x64 / arm64 : binaires LGPL pré-compilés BtbN/FFmpeg-Builds
# ---------------------------------------------------------------------------
fetch_windows() {
    rid=$1        # win-x64 | win-arm64
    asset=$2       # win64 | winarm64 (nommage BtbN)
    workdir=$(mktemp -d)
    url="https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/ffmpeg-n$FFMPEG_VERSION-latest-$asset-lgpl-$FFMPEG_VERSION.zip"

    echo "== $rid : téléchargement depuis $url =="
    curl -sL -o "$workdir/ffmpeg.zip" "$url"

    mkdir -p "$HERE/$rid"
    unzip -p "$workdir/ffmpeg.zip" "*/bin/ffmpeg.exe" > "$HERE/$rid/ffmpeg.exe"
    unzip -p "$workdir/ffmpeg.zip" "*/bin/ffprobe.exe" > "$HERE/$rid/ffprobe.exe"
    if [ ! -s "$HERE/LICENSE-LGPLv3.txt" ]; then
        unzip -p "$workdir/ffmpeg.zip" "*/LICENSE.txt" > "$HERE/LICENSE-LGPLv3.txt"
    fi
    rm -rf "$workdir"
    echo "== $rid : OK -> $HERE/$rid/ =="
}

target="${1:-all}"
case "$target" in
    osx-arm64) fetch_osx_arm64 ;;
    win-x64) fetch_windows win-x64 win64 ;;
    win-arm64) fetch_windows win-arm64 winarm64 ;;
    all)
        fetch_osx_arm64
        fetch_windows win-x64 win64
        fetch_windows win-arm64 winarm64
        echo "osx-x64 non couvert par ce script (voir l'en-tête) — à faire avant la release Windows/Mac Intel."
        ;;
    *)
        echo "Usage: $0 [osx-arm64|win-x64|win-arm64|all]" >&2
        exit 1
        ;;
esac
