using DataGlitchCore.Core;
using DataMosher.Core;

namespace DataMosher.Server;

/// <summary>Bornes de l'import : taille maximale du rendu (Mo), taille maximale du fichier envoyé, GOP par défaut.</summary>
public sealed record LimitsDto(int DefaultMaxMb, int MaxMbCeiling, int MaxUploadMb, int DefaultGop);

/// <summary>
/// Un historique : nombre d'entrées, et ce qu'on peut annuler ou rétablir.
/// <see cref="Merged"/> : pour la destruction, les passes fusionnées dans la
/// base du journal, au-delà des 20 annulables. Elles ne s'annulent plus une à
/// une, mais restent appliquées jusqu'au retour à l'original. Toujours 0 pour
/// le montage.
/// </summary>
public sealed record HistoryDto(int Count, bool CanUndo, bool CanRedo, long Merged = 0);

/// <summary>
/// L'état d'une vidéo, renvoyé après chaque action. <see cref="Frames"/> porte
/// une valeur par frame, en drapeaux : 1 I-frame, 2 supprimée, 4 dupliquée,
/// 8 touchée par une destruction d'octets. <see cref="Duplicates"/> donne le
/// nombre de copies des frames dupliquées. <see cref="Insertions"/> liste les
/// collages, dans l'ordre où ils jouent. <see cref="Hash"/> identifie l'état
/// du rendu moshé : il sert de clé aux images.
/// </summary>
public sealed record MoshStateDto(
    string Id,
    string FileName,
    bool Truncated,
    int MaxMb,
    int FrameCount,
    int KeyframeCount,
    double Fps,
    int OutputFrames,
    int[] Frames,
    Dictionary<int, int> Duplicates,
    InsertionDto[] Insertions,
    string Hash,
    HistoryDto Script,
    HistoryDto Journal);

/// <summary>
/// Un collage : les frames <c>[First, First + Count)</c>, collées
/// <see cref="Times"/> fois après la frame <see cref="After"/>, sans leurs
/// I-frames si <see cref="PFramesOnly"/>. <see cref="Total"/> est le nombre de
/// frames qu'il ajoute à la sortie.
/// </summary>
public sealed record InsertionDto(int After, int First, int Count, int Times, bool PFramesOnly, int Total);

/// <summary>Ce qu'une passe toucherait, pour l'annoncer avant de détruire.</summary>
public sealed record EstimateDto(int Regions, long Bytes, long Blocks, int EffectiveBlockSize);

/// <summary>Une passe de destruction d'octets, telle que l'inspecteur la règle.</summary>
public sealed record DestructionRequest(
    FrameScope Scope,
    int Frame,
    DestructionOperator Operator,
    double Density,
    int BlockSize,
    int XorMask,
    int FixedValue,
    int BitRotate,
    int MaxShiftBlocks,
    int? Seed);

/// <summary>Résultat d'une action : l'état à jour, et si elle a changé quelque chose.</summary>
public sealed record ActionResult(bool Changed, MoshStateDto State);

/// <summary>
/// Un clip prêt à jouer : les images de la fenêtre [<see cref="Start"/>,
/// <see cref="End"/>) du rendu moshé, et pour chacune la frame source
/// correspondante (<see cref="Mapped"/>), dont on montre l'original en regard.
/// <see cref="Positions"/> donne la frame d'origine à la place de laquelle,
/// ou après laquelle, elle joue : là où se tient la tête de lecture, une frame
/// collée jouant après son point de collage, pas là d'où elle a été copiée.
/// <see cref="Slots"/> donne son rang parmi les frames qui jouent à cette position.
/// </summary>
public sealed record PlaybackDto(
    string OrigClip, string MoshClip, int Start, int End, int[] Mapped, int[] Positions, int[] Slots, double Fps);

/// <summary>Ce que sait faire l'hôte : l'application native a un « Enregistrer sous ».</summary>
public sealed record HostDto(bool SaveDialog);

/// <summary>
/// Un export et où il en est. <see cref="Path"/> : là où il a été enregistré,
/// dans l'application native ; null quand le navigateur doit le télécharger.
/// <see cref="Encoder"/> : l'encodeur du MP4 (<c>mpeg4</c> quand celui de
/// l'OS a manqué).
/// </summary>
public sealed record ExportJobDto(
    string Id,
    ExportFormat Format,
    ExportState State,
    double Progress,
    string FileName,
    string? Path,
    string? Encoder,
    string? Error);

/// <summary>Un export lancé ; <see cref="Job"/> null si l'utilisateur a annulé « Enregistrer sous ».</summary>
public sealed record ExportStartDto(ExportJobDto? Job);
