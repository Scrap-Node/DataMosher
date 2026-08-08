// Encore vide : le parseur AVI (Riff walker + AviIndex), MoshScript
// (suppression/duplication de frames) et AviWriter arrivent aux étapes
// suivantes du plan. Une simple déclaration "namespace DataMosher.Core;" sans
// aucun type ne suffit pas à rendre le namespace importable ailleurs (il n'a
// pas d'existence propre dans les métadonnées de l'assembly tant qu'aucun
// type n'y est déclaré) — ce marqueur existe uniquement pour que
// DataMosher.Ui (_Imports.razor) puisse déjà faire "@using DataMosher.Core".
// À supprimer dès qu'un vrai type du moteur AVI le rend redondant.

namespace DataMosher.Core;

internal static class AssemblyMarker
{
}
