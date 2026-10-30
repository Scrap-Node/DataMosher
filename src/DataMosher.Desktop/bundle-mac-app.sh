#!/bin/sh
# Assemble le .app depuis la sortie de "dotnet publish", appelé automatiquement
# par une cible MSBuild après publication (voir DataMosher.Desktop.csproj).
# "dotnet publish" seul ne produit qu'un exécutable nu : sans ce script, macOS
# ne reconnaît pas l'app comme une application (pas de LaunchServices, pas
# d'icône, la fenêtre native n'apparaît même pas dans le sélecteur d'apps).
#
# Généralisé par rapport à l'original DataBender.Desktop/bundle-mac-app.sh
# (qui avait "DataBender.app" figé en dur) : le nom du bundle est un 3e
# argument, fourni par $(AssemblyName) côté csproj — ce script n'a donc plus
# rien de spécifique à un soft en particulier.
set -eu

PUBLISH_DIR=$1   # ex: bin/Release/net9.0/osx-arm64/publish/
PLIST_SRC=$2     # ex: src/DataMosher.Desktop/Info.plist
APP_NAME=${3:-DataMosher}   # nom du bundle, sans ".app"
ICON_SRC=$4      # ex: src/DataMosher.Desktop/AppIcon.icns

PUBLISH_DIR=${PUBLISH_DIR%/}
APP_BUNDLE="$APP_NAME.app"

# Le bundle est construit dans un dossier de travail, puis déplacé en bloc à
# la fin. Ce dossier vit DANS PUBLISH_DIR, donc sur le même volume, et "find"
# l'ignore. Il ne vit plus dans $TMPDIR : depuis un dossier synchronisé par
# iCloud (~/Documents), macOS refuse de déplacer un dossier vers /var/folders
# (« Resource deadlock avoided »). Les fichiers passaient, pas wwwroot/ ni
# ffmpeg-bin/ : l'app s'ouvrait sur une fenêtre vide, sans ffmpeg.
WORK_DIR=$(mktemp -d "$PUBLISH_DIR/.bundle.XXXXXX")
WORK_NAME=$(basename "$WORK_DIR")
trap 'rm -rf "$WORK_DIR"' EXIT
TMP_APP="$WORK_DIR/$APP_BUNDLE"
mkdir -p "$TMP_APP/Contents/MacOS" "$TMP_APP/Contents/Resources"

# Le bundle d'une publication précédente est jeté AVANT le "find" : sinon
# celui-ci le déplaçait dans Contents/MacOS/ du nouveau, et l'app s'emboîtait
# dans elle-même à chaque republication (taille qui gonfle, codesign --deep
# qui casse).
rm -rf "${PUBLISH_DIR:?}/$APP_BUNDLE"

# Déplacé par lots ("{} +") : si un "mv" échoue, "find" échoue aussi, et
# "set -e" arrête la publication. Avec "\;", l'échec passait inaperçu et la
# publication annonçait une app incomplète.
find "$PUBLISH_DIR" -mindepth 1 -maxdepth 1 ! -name "$WORK_NAME" \
  -exec sh -c 'mv "$@" "$0"' "$TMP_APP/Contents/MacOS/" {} +

cp "$PLIST_SRC" "$TMP_APP/Contents/Info.plist"
# L'icône du Dock et du Finder : Info.plist la désigne (CFBundleIconFile),
# macOS la cherche dans Contents/Resources.
cp "$ICON_SRC" "$TMP_APP/Contents/Resources/AppIcon.icns"

mv "$TMP_APP" "$PUBLISH_DIR/$APP_BUNDLE"

# lève le quarantine flag laissé par des builds précédents ; sans intérêt
# (et donc sans gravité) si aucun n'était présent
xattr -cr "$PUBLISH_DIR/$APP_BUNDLE" 2>/dev/null || true

# Signature ad-hoc du bundle entier. Sans elle, seul l'exécutable porte une
# signature (celle du SDK), le bundle n'en a pas : une fois téléchargée, donc
# en quarantaine, macOS déclare l'app « endommagée » et ne propose aucun moyen
# de l'ouvrir. Signée, elle est seulement « non vérifiée » : Réglages Système
# propose alors « Ouvrir quand même ». C'est aussi le bundle que Gatekeeper
# évalue quand l'app lance ffmpeg-bin/ffmpeg : un ffmpeg en quarantaine hors
# de tout bundle est tué (SIGKILL), le même dans un bundle accepté tourne.
#
# L'ordre d'Apple, sans --deep : le contenu d'abord, le bundle ensuite.
# Contents/MacOS ne contient pas que du code (les .dll, wwwroot/...) : codesign
# le traite pourtant entièrement comme du code imbriqué, et range la signature
# des fichiers non Mach-O dans leurs attributs étendus. Les zips de release
# les conservent (ditto -c -k --sequesterRsrc).
if command -v codesign >/dev/null 2>&1; then
    APP_PATH="$PUBLISH_DIR/$APP_BUNDLE"
    MAIN_EXE="$APP_PATH/Contents/MacOS/$APP_NAME"
    find "$APP_PATH/Contents/MacOS" -type f ! -path "$MAIN_EXE" \
        -exec codesign --force --sign - --timestamp=none {} + 2>&1 \
        | grep -v ': replacing existing signature$' || true
    codesign --force --sign - --timestamp=none "$APP_PATH"
    codesign --verify --deep --strict "$APP_PATH"
    echo "Signature ad-hoc vérifiée : $APP_PATH"
else
    echo "codesign introuvable : $APP_BUNDLE n'est pas signé, macOS le dira endommagé une fois téléchargé." >&2
fi

echo "App assemblée : $PUBLISH_DIR/$APP_BUNDLE"
