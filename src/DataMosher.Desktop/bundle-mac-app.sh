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

PUBLISH_DIR=${PUBLISH_DIR%/}
APP_BUNDLE="$APP_NAME.app"

# Le bundle est construit à part, puis déplacé en bloc à la fin : le
# construire directement dans PUBLISH_DIR ferait que "find" y verrait le
# .app fraîchement créé et tenterait de le déplacer dans lui-même.
TMP_APP=$(mktemp -d)/"$APP_BUNDLE"
mkdir -p "$TMP_APP/Contents/MacOS" "$TMP_APP/Contents/Resources"

# Le bundle d'une publication précédente est jeté AVANT le "find" : sinon
# celui-ci le déplaçait dans Contents/MacOS/ du nouveau, et l'app s'emboîtait
# dans elle-même à chaque republication (taille qui gonfle, codesign --deep
# qui casse).
rm -rf "${PUBLISH_DIR:?}/$APP_BUNDLE"

find "$PUBLISH_DIR" -mindepth 1 -maxdepth 1 -exec mv {} "$TMP_APP/Contents/MacOS/" \;

cp "$PLIST_SRC" "$TMP_APP/Contents/Info.plist"

mv "$TMP_APP" "$PUBLISH_DIR/$APP_BUNDLE"

# lève le quarantine flag laissé par des builds précédents ; sans intérêt
# (et donc sans gravité) si aucun n'était présent
xattr -cr "$PUBLISH_DIR/$APP_BUNDLE" 2>/dev/null || true

echo "App assemblée : $PUBLISH_DIR/$APP_BUNDLE"
