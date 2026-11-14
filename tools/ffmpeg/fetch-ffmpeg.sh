#!/bin/sh
# Compile les binaires ffmpeg/ffprobe embarqués par DataMosher, un jeu par
# RID .NET, dans tools/ffmpeg/<rid>/. Ces binaires ne sont PAS versionnés
# dans le dépôt (trop gros, git gère mal les gros binaires qui changent) —
# ce script est la source de vérité reproductible, à relancer après un clone
# ou avant un empaquetage (voir Task #8).
#
# Licence : LGPL 2.1 ou ultérieure, sans aucune bibliothèque externe, jamais
# de build GPL. Tous les RID partent de la même archive officielle
# ffmpeg.org, vérifiée par son empreinte, avec les mêmes options de base.
# DataMosher n'a besoin QUE du décodage natif (h264, hevc, vp8/vp9, mjpeg...
# tous intégrés à libavcodec) et de l'encodeur mpeg4 natif (XVID) — jamais
# de libx264/libx265, qui forceraient une build GPL.
#
# L'export MP4 encode en H.264 avec l'encodeur de l'OS, sans rien embarquer :
# VideoToolbox sur macOS, Media Foundation sous Windows (h264_mf). Les deux
# sont activés explicitement : --disable-autodetect les écarterait sinon.
# Un framework système ne change pas la licence.
#
#   osx-arm64, osx-x64 : compilés depuis n'importe quel Mac : la chaîne
#                        d'Apple cross-compile vers l'autre architecture
#                        (-arch).
#   win-x64, win-arm64 : compilés depuis macOS avec llvm-mingw. Ils
#                        remplacent les builds BtbN/FFmpeg-Builds, en
#                        LGPL v3 et liés à une soixantaine de bibliothèques
#                        externes, dont il aurait fallu livrer les licences
#                        et les sources.
#
# Seuls les outils en ligne de commande de Xcode sont requis. llvm-mingw et
# nasm (l'assembleur des optimisations x86, pour osx-x64 et win-x64), en
# versions épinglées, sont téléchargés, vérifiés et préparés par le script.
#
# Chaque dossier <rid>/ reçoit aussi ce que la LGPL demande de livrer avec
# les binaires : COPYING.LGPLv2.1 et LICENSE.md, tirés de l'archive, et
# SOURCES.txt (où trouver les sources, options de compilation). Le csproj
# copie tout <rid>/ dans ffmpeg-bin/. L'archive des sources reste dans
# tools/ffmpeg/sources/ : elle doit être publiée au même endroit que l'app
# (voir README.md).
set -eu

HERE="$(cd "$(dirname "$0")" && pwd)"

FFMPEG_VERSION="8.1"
# Archive vérifiée le 09/11/2026 avec la signature GPG de ffmpeg.org
# (clé FCF986EA15E6E293A5644F10B4322F04D67658D8).
FFMPEG_SHA256="b072aed6871998cce9b36e7774033105ca29e33632be5b6347f3206898e0756a"
FFMPEG_URL="https://ffmpeg.org/releases/ffmpeg-$FFMPEG_VERSION.tar.xz"

# Version de macOS minimale visée : celle du runtime .NET 9 que l'app embarque
# (ses dylib sont compilées pour macOS 12.0). Sans elle, clang vise la version
# du Mac qui compile, et ffmpeg ne tournerait sur aucun macOS plus ancien.
MACOS_MIN="12.0"

LLVM_MINGW_VERSION="20261104"
LLVM_MINGW_SHA256="66cbd5178c4a71b0d473e68ede172f8eb7d15d023e67f39201d0a69e21f6bf3c"
LLVM_MINGW_NAME="llvm-mingw-$LLVM_MINGW_VERSION-ucrt-macos-universal"
LLVM_MINGW_URL="https://github.com/mstorsjo/llvm-mingw/releases/download/$LLVM_MINGW_VERSION/$LLVM_MINGW_NAME.tar.xz"

# L'assembleur des optimisations x86 de ffmpeg : sans lui, il faudrait
# --disable-x86asm, et le décodage serait bien plus lent.
NASM_VERSION="3.02"
NASM_SHA256="87336eba53b4acfe917424ab5d500d2b0054d9f5148d35c2273ccf2cfb712f0d"
NASM_URL="https://www.nasm.us/pub/nasm/releasebuilds/$NASM_VERSION/nasm-$NASM_VERSION.tar.xz"

# Hors de ~/Documents : extraite, la chaîne de compilation pèse plus d'un
# Go, inutile de la synchroniser dans iCloud.
CACHE="${FFMPEG_CACHE_DIR:-${XDG_CACHE_HOME:-$HOME/.cache}/datamosher-ffmpeg}"
SOURCES="$HERE/sources"
TARBALL="$SOURCES/ffmpeg-$FFMPEG_VERSION.tar.xz"

# Communes à tous les RID. --disable-autodetect : rien n'entre par hasard
# (ni zlib, ni iconv, ni SDL...), le binaire reste portable et sa licence ne
# dépend que de cette liste.
COMMON_FLAGS="--disable-shared --enable-static --disable-doc --disable-ffplay --disable-debug --disable-autodetect"

die() {
    echo "fetch-ffmpeg.sh : $*" >&2
    exit 1
}

# fetch <url> <fichier> <sha256> : télécharge si le fichier manque ou ne
# correspond pas à l'empreinte. Une archive tronquée (connexion coupée) est
# ainsi refusée au lieu de casser la compilation plus loin.
fetch() {
    if [ -f "$2" ] && echo "$3  $2" | shasum -a 256 -c - >/dev/null 2>&1; then
        return
    fi
    echo "== téléchargement de $1 ==" >&2
    curl -fsSL --retry 5 --retry-all-errors -o "$2.part" "$1"
    echo "$3  $2.part" | shasum -a 256 -c - >/dev/null 2>&1 \
        || die "empreinte inattendue pour $1"
    mv "$2.part" "$2"
}

# Chemin de llvm-mingw, téléchargé et extrait au premier appel.
llvm_mingw() {
    if [ ! -x "$CACHE/$LLVM_MINGW_NAME/bin/clang" ]; then
        mkdir -p "$CACHE"
        fetch "$LLVM_MINGW_URL" "$CACHE/$LLVM_MINGW_NAME.tar.xz" "$LLVM_MINGW_SHA256"
        tar xf "$CACHE/$LLVM_MINGW_NAME.tar.xz" -C "$CACHE"
    fi
    echo "$CACHE/$LLVM_MINGW_NAME"
}

# Dossier contenant nasm, compilé au premier appel. Seul le binaire nasm
# est construit : "make install" voudrait aussi générer la documentation.
nasm_dir() {
    dir="$CACHE/nasm-$NASM_VERSION"
    if [ ! -x "$dir/bin/nasm" ]; then
        mkdir -p "$CACHE"
        fetch "$NASM_URL" "$CACHE/nasm-$NASM_VERSION.tar.xz" "$NASM_SHA256"
        nasm_work=$(mktemp -d)
        tar xf "$CACHE/nasm-$NASM_VERSION.tar.xz" -C "$nasm_work"
        (cd "$nasm_work/nasm-$NASM_VERSION" && ./configure && make nasm) >"$nasm_work/build.log" 2>&1 \
            || { tail -n 20 "$nasm_work/build.log" >&2; die "nasm : la compilation a échoué"; }
        mkdir -p "$dir/bin"
        cp "$nasm_work/nasm-$NASM_VERSION/nasm" "$dir/bin/"
        rm -rf "$nasm_work"
    fi
    echo "$dir/bin"
}

# Les options telles qu'on les retaperait : entre apostrophes si elles
# contiennent une espace.
quote_args() {
    for arg in "$@"; do
        case "$arg" in
            *" "*) printf " '%s'" "$arg" ;;
            *) printf ' %s' "$arg" ;;
        esac
    done
}

# build <rid> <extension des exécutables> <chaîne de compilation> <options propres au RID...>
build() {
    rid=$1
    exe=$2
    toolchain_info=$3
    shift 3

    mkdir -p "$SOURCES"
    fetch "$FFMPEG_URL" "$TARBALL" "$FFMPEG_SHA256"
    workdir=$(mktemp -d)
    tar xf "$TARBALL" -C "$workdir"
    src="$workdir/ffmpeg-$FFMPEG_VERSION"

    echo "== $rid : configure =="
    # shellcheck disable=SC2086 # COMMON_FLAGS est une liste d'options
    if ! (cd "$src" && ./configure $COMMON_FLAGS "$@" >"$workdir/configure.log" 2>&1); then
        tail -n 20 "$src/ffbuild/config.log" >&2
        die "$rid : configure a échoué"
    fi
    # Garde-fou : une option qui ferait passer la build en GPL, ou en
    # LGPL v3 comme les builds BtbN, change cette ligne du résumé.
    grep -E -A1 "^(License:|threading support|External libraries:)" "$workdir/configure.log"
    grep -q "^License: LGPL version 2.1 or later" "$workdir/configure.log" \
        || die "$rid : la build ne serait plus en LGPL 2.1 ou ultérieure"

    echo "== $rid : compilation =="
    (cd "$src" && make -j"$(sysctl -n hw.ncpu 2>/dev/null || echo 4)" >"$workdir/make.log" 2>&1) \
        || { tail -n 30 "$workdir/make.log" >&2; die "$rid : la compilation a échoué"; }

    rm -rf "${HERE:?}/$rid"
    mkdir -p "$HERE/$rid"
    cp "$src/ffmpeg$exe" "$src/ffprobe$exe" "$HERE/$rid/"
    chmod +x "$HERE/$rid/ffmpeg$exe" "$HERE/$rid/ffprobe$exe"
    cp "$src/COPYING.LGPLv2.1" "$src/LICENSE.md" "$HERE/$rid/"
    # L'archive livre COPYING.LGPLv2.1 en 640 : lisible par tous dans l'app.
    chmod 644 "$HERE/$rid/COPYING.LGPLv2.1" "$HERE/$rid/LICENSE.md"
    sources_txt "$rid" "$toolchain_info" "$COMMON_FLAGS$(quote_args "$@")" >"$HERE/$rid/SOURCES.txt"
    rm -rf "$workdir"
    echo "== $rid : OK -> $HERE/$rid/ =="
}

# Livré dans ffmpeg-bin/ : en anglais, comme les textes de licence qu'il
# accompagne.
sources_txt() {
    cat <<EOF
FFmpeg $FFMPEG_VERSION: ffmpeg and ffprobe, built for $1

ffmpeg and ffprobe are part of FFmpeg (https://ffmpeg.org), licensed under
the GNU Lesser General Public License, version 2.1 or later: see
COPYING.LGPLv2.1 and LICENSE.md in this folder. They are built from the
unmodified FFmpeg sources, without any external library. DataMosher runs
them as separate programs and does not link to them: you may replace them
with your own build of FFmpeg.

Corresponding source
  ffmpeg-$FFMPEG_VERSION.tar.xz, official FFmpeg release, unmodified
  sha256 $FFMPEG_SHA256
  Published with each DataMosher release:
    https://github.com/Scrap-Node/DataMosher/releases
  Also available from FFmpeg:
    $FFMPEG_URL

Build
  Script: tools/ffmpeg/fetch-ffmpeg.sh in
    https://github.com/Scrap-Node/DataMosher
  Toolchain: $2
  configure options:
    $3
EOF
}

# build_macos <rid> <architecture Apple : arm64 | x86_64>
build_macos() {
    flags="-arch $2 -mmacosx-version-min=$MACOS_MIN"
    toolchain_info="$(cc --version | head -n 1), macOS SDK $(xcrun --show-sdk-version)"
    case "$2" in
        arm64) arch_opts="--arch=arm64 --enable-neon" ;;
        x86_64)
            arch_opts="--arch=x86_64"
            nasm=$(nasm_dir)
            toolchain_info="$toolchain_info, NASM $NASM_VERSION"
            ;;
    esac
    # Depuis un Mac de l'autre architecture, configure ne peut pas exécuter
    # ses programmes de test : il faut le lui dire.
    if [ "$(uname -m)" != "$2" ]; then
        arch_opts="$arch_opts --enable-cross-compile --target-os=darwin"
    fi
    (
        PATH="${nasm:+$nasm:}$PATH"
        export PATH
        # shellcheck disable=SC2086 # arch_opts : plusieurs options, à découper
        build "$1" "" "$toolchain_info" \
            --enable-videotoolbox \
            --extra-cflags="$flags" --extra-ldflags="$flags" \
            $arch_opts
    )
}

# build_windows <rid> <architecture llvm-mingw : x86_64 | aarch64>
build_windows() {
    toolchain=$(llvm_mingw)
    triple="$2-w64-mingw32"
    toolchain_info="llvm-mingw $LLVM_MINGW_VERSION ($("$toolchain/bin/$triple-clang" --version | head -n 1))"
    if [ "$2" = x86_64 ]; then
        nasm=$(nasm_dir)
        toolchain_info="$toolchain_info, NASM $NASM_VERSION"
    fi
    # Sous-shell : ce PATH ne sert qu'à cette compilation.
    (
        PATH="$toolchain/bin:${nasm:+$nasm:}$PATH"
        export PATH
        # -static : aucune DLL de la chaîne de compilation à livrer, le .exe
        # ne dépend que de DLL présentes sur tout Windows 10 ou 11.
        # --enable-d3d11va : dans ffmpeg 8.1, l'encodeur Media Foundation
        # (mfenc.c) utilise Direct3D 11 sans que configure le déclare, et ne
        # compile pas sans. API de Windows, sans effet sur la licence.
        # --disable-filter=gfxcapture : la capture d'écran, que d3d11va
        # active. Inutile ici, en C++, et elle ne compile pas avec llvm-mingw.
        build "$1" .exe "$toolchain_info" \
            --enable-cross-compile --target-os=mingw32 --arch="$2" \
            --cross-prefix="$triple-" --cc="$triple-clang" \
            --enable-w32threads --enable-mediafoundation --enable-d3d11va \
            --disable-filter=gfxcapture \
            --extra-ldflags=-static
    )
}

nasm=""
target="${1:-all}"
case "$target" in
    osx-arm64) build_macos osx-arm64 arm64 ;;
    osx-x64) build_macos osx-x64 x86_64 ;;
    win-x64) build_windows win-x64 x86_64 ;;
    win-arm64) build_windows win-arm64 aarch64 ;;
    all)
        build_macos osx-arm64 arm64
        build_macos osx-x64 x86_64
        build_windows win-x64 x86_64
        build_windows win-arm64 aarch64
        ;;
    *)
        echo "Usage: $0 [osx-arm64|osx-x64|win-x64|win-arm64|all]" >&2
        exit 1
        ;;
esac
