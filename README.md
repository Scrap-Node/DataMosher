# DataMosher

Datamoshing vidéo : parcourir un film, sélectionner des I-frames, les
supprimer, dupliquer des P-frames, voir le résultat — même philosophie que
[DataBender](https://github.com/comeChaslerie/DataBender) (databending audio),
appliquée à la vidéo.

**État actuel : squelette.** Les 4 projets tournent et affichent la coquille
partagée, mais aucune logique vidéo n'est encore branchée (pas de parseur
AVI, pas de MoshScript, pas de timeline). Voir le plan d'implémentation pour
la suite : `~/.claude/plans/ok-consid-rons-le-soft-warm-axolotl.md`.

## Format cible

**AVI + MPEG-4 Part 2** (Xvid/DivX), validé empiriquement (I-frame deletion,
P-frame duplication, databending d'octets sur les payloads — zéro erreur de
décodage, effets attendus obtenus). Les sources non-AVI seront transcodées à
l'import via ffmpeg embarqué.

## Structure

| Projet | Rôle |
|---|---|
| `DataMosher.Core` | Parseur AVI, index de frames, `MoshScript` (suppression/duplication), export. Encore vide. |
| `DataMosher.Ui` | RCL : `Home.razor` (timeline, sélection, aperçu A/B). Pour l'instant un simple squelette de coquille. |
| `DataMosher.App` | Hôte web (Blazor Server, `Microsoft.NET.Sdk.Web`). |
| `DataMosher.Desktop` | Hôte natif Mac/Windows (Photino.NET + Kestrel in-process, sans navigateur). |

Le cœur de destruction d'octets (`FileBuffer`, `OperationJournal`,
`DestructionEngine`, `DiffMap`, `ViewWindow`…) et la coquille UI partagée
(`app.css`, `chrome.css`, police Montserrat, `window.dataGlitch`) viennent du
dépôt **[DataGlitchCore](https://github.com/comeChaslerie/DataGlitchCore)**,
partagé avec DataBender.

### Sous-module DataGlitchCore

Consommé en **sous-module git** (`/DataGlitchCore`) + `ProjectReference`,
pas en paquet NuGet : encore en co-développement actif avec ce dépôt-ci, donc
aucun cycle publier/consommer à chaque correction.

```bash
git clone --recurse-submodules <url-de-ce-dépôt>
# ou, après un clone classique :
git submodule update --init
```

> Note de mise en place : `.gitmodules` pointe pour l'instant vers le chemin
> local `/Users/comechaslerie/Documents/DELIVERY/DataGlitchCore` (aucun
> remote GitHub n'existe encore pour DataGlitchCore). Le développement actif
> du cœur partagé se fait directement dans le clone du sous-module
> (`DataMosher/DataGlitchCore/`) ; à repointer vers l'URL GitHub dès que ce
> dépôt sera poussé en ligne (`git config -f .gitmodules submodule.DataGlitchCore.url <url>`
> puis `git submodule sync`).

## Lancer

```bash
# web
dotnet run --project src/DataMosher.App --launch-profile http

# natif (macOS/Windows)
dotnet run --project src/DataMosher.Desktop
```

## Tester

```bash
dotnet test
```
