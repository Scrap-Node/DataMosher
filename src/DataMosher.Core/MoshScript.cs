namespace DataMosher.Core;

/// <summary>
/// Une opération de moshing, appliquée à une frame repérée par son numéro
/// dans la numérotation ORIGINALE (celle du fichier source non modifié,
/// telle que produite par <see cref="AviIndex.Parse"/>) — stable quel que
/// soit l'ordre des opérations déjà appliquées, contrairement à une
/// numérotation "après édition" qui se décale à chaque suppression.
/// </summary>
public abstract record MoshOperation(int OriginalFrameNumber);

/// <summary>Supprime la frame : elle n'apparaît plus du tout dans le rendu.</summary>
public sealed record DeleteFrame(int OriginalFrameNumber) : MoshOperation(OriginalFrameNumber);

/// <summary>Répète la frame <paramref name="Times"/> fois de suite dans le
/// rendu — "×20" veut dire 20 occurrences au total dans la sortie, pas 20
/// copies EN PLUS de l'originale (cf. la validation empirique du plan :
/// "Duplication d'une P-frame ×20").</summary>
public sealed record DuplicateFrame(int OriginalFrameNumber, int Times) : MoshOperation(OriginalFrameNumber);

/// <summary>Remet la frame dans son état d'origine (ni supprimée, ni
/// dupliquée). C'est l'opération que produit un "clic bascule" sur une
/// frame déjà éditée côté UI (cf. le plan : "clic sur une I-frame = bascule
/// suppression") — pas un no-op silencieux : une vraie entrée du journal,
/// undo/redo-compatible comme les deux autres.</summary>
public sealed record ClearFrame(int OriginalFrameNumber) : MoshOperation(OriginalFrameNumber);

/// <summary>
/// Couche 2 du modèle d'édition (voir le plan) : contrairement au
/// databending par octets (<see cref="DataGlitchCore.Core.DestructionEngine"/> +
/// <see cref="DataGlitchCore.Core.OperationJournal"/>, qui remplacent des
/// octets à longueur constante), supprimer ou dupliquer une frame change la
/// longueur du fichier — impossible à exprimer en
/// <see cref="DataGlitchCore.Core.ByteEdit"/>. Le script EST le document :
/// la liste ordonnée des opérations appliquées, jamais les octets du
/// fichier source, qui reste toujours intact — <see cref="AviWriter"/> le
/// reconstruit à la demande à partir de ce script.
///
/// Undo/redo agit sur cette liste, exactement comme
/// <see cref="DataGlitchCore.Core.OperationJournal"/> agit sur ses lots
/// d'octets — les deux couches restent architecturalement séparées mais
/// suivent le même principe d'historique.
/// </summary>
public sealed class MoshScript
{
    private readonly List<MoshOperation> _applied = [];
    private readonly List<MoshOperation> _redo = [];

    /// <summary>Les opérations effectivement appliquées, dans l'ordre — pas
    /// encore réduites par frame (voir <see cref="EffectivePlan"/>).</summary>
    public IReadOnlyList<MoshOperation> Applied => _applied;

    public bool CanUndo => _applied.Count > 0;
    public bool CanRedo => _redo.Count > 0;

    public void Apply(MoshOperation operation)
    {
        if (operation is DuplicateFrame { Times: < 2 })
        {
            throw new ArgumentOutOfRangeException(nameof(operation),
                "Times doit être >= 2 : au moins l'originale et une copie (1 ne duplique rien).");
        }
        _applied.Add(operation);
        _redo.Clear(); // toute branche "refaire" devient invalide dès qu'on repart de l'avant
    }

    public void Undo()
    {
        if (_applied.Count == 0) return;
        var last = _applied[^1];
        _applied.RemoveAt(_applied.Count - 1);
        _redo.Add(last);
    }

    public void Redo()
    {
        if (_redo.Count == 0) return;
        var op = _redo[^1];
        _redo.RemoveAt(_redo.Count - 1);
        _applied.Add(op);
    }

    public void ResetAll()
    {
        _applied.Clear();
        _redo.Clear();
    }

    /// <summary>
    /// Hex court et stable, dérivé du contenu de <see cref="Applied"/> — sert
    /// de clé de cache pour l'aperçu moshé (voir <see cref="FrameCache"/>) :
    /// deux scripts avec la même suite d'opérations doivent réutiliser le
    /// même aperçu déjà rendu, sans dépendre de l'identité de l'objet ni de
    /// <see cref="object.GetHashCode"/> (non stable, non conçu pour ça).
    /// </summary>
    public string ComputeHash()
    {
        string text = string.Join(';', _applied);
        byte[] hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text));
        return Convert.ToHexStringLower(hash)[..16];
    }

    /// <summary>
    /// Réduit la liste ordonnée en un plan effectif par frame d'origine : la
    /// dernière opération sur une frame donnée l'emporte, et un
    /// <see cref="ClearFrame"/> retire l'entrée plutôt que d'en ajouter une
    /// (une frame "clear" rend exactement comme une frame jamais touchée).
    /// C'est ce plan, pas <see cref="Applied"/> directement, que
    /// <see cref="AviWriter.Render"/> consomme.
    /// </summary>
    public IReadOnlyDictionary<int, MoshOperation> EffectivePlan()
    {
        var plan = new Dictionary<int, MoshOperation>();
        foreach (var op in _applied)
        {
            if (op is ClearFrame) plan.Remove(op.OriginalFrameNumber);
            else plan[op.OriginalFrameNumber] = op;
        }
        return plan;
    }
}
