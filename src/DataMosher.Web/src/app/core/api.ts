import { Injectable } from '@angular/core';

export type Operator =
  'Zero' | 'Fixed' | 'Xor' | 'BitShift' | 'Reverse' | 'ShiftBlock' | 'DuplicateBlock';

/** Portée d'une passe de destruction d'octets. */
export type Scope = 'All' | 'KeyframesOnly' | 'InterFramesOnly' | 'CurrentFrame';

export interface Limits {
  defaultMaxMb: number;
  maxMbCeiling: number;
  maxUploadMb: number;
  defaultGop: number;
}

export interface HistoryState {
  count: number;
  canUndo: boolean;
  canRedo: boolean;
  /**
   * Destruction seulement : les passes fusionnées dans la base, au-delà des
   * annulables. Elles ne s'annulent plus une à une, mais restent appliquées
   * jusqu'au retour à l'original. Toujours 0 pour le montage.
   */
  merged: number;
}

/** Drapeaux d'une frame dans `MoshState.frames`. */
export const FRAME = { keyframe: 1, deleted: 2, duplicated: 4, bent: 8 } as const;

/**
 * Un collage : les frames `first` à `first + count - 1`, collées `times` fois
 * après la frame `after`, sans leurs I-frames si `pFramesOnly`. `total` est le
 * nombre de frames qu'il ajoute à la sortie.
 */
export interface Insertion {
  after: number;
  first: number;
  count: number;
  times: number;
  pFramesOnly: boolean;
  total: number;
}

/** L'état d'une vidéo importée, renvoyé après chaque action. */
export interface MoshState {
  id: string;
  fileName: string;
  truncated: boolean;
  maxMb: number;
  frameCount: number;
  keyframeCount: number;
  fps: number;
  outputFrames: number;
  /** Une valeur par frame, en drapeaux (voir `FRAME`). */
  frames: number[];
  /** Nombre de copies des frames dupliquées. */
  duplicates: Record<string, number>;
  /** Les collages, dans l'ordre où ils jouent. */
  insertions: Insertion[];
  /** Identifie l'état du rendu moshé : clé des images. */
  hash: string;
  script: HistoryState;
  journal: HistoryState;
}

export interface ActionResult {
  changed: boolean;
  state: MoshState;
}

export interface Estimate {
  regions: number;
  bytes: number;
  blocks: number;
  effectiveBlockSize: number;
}

export interface DestructionRequest {
  scope: Scope;
  frame: number;
  operator: Operator;
  density: number;
  blockSize: number;
  xorMask: number;
  fixedValue: number;
  bitRotate: number;
  maxShiftBlocks: number;
  seed: number | null;
}

/**
 * Un clip prêt à jouer : les images [start, end) du rendu moshé. Pour chacune,
 * `mapped` donne la frame source (l'original montré en regard), `positions` la
 * frame de la timeline où elle joue (une frame collée joue après son point de
 * collage), et `slots` son rang parmi celles qui jouent à cette position.
 */
export interface Clip {
  origClip: string;
  moshClip: string;
  start: number;
  end: number;
  mapped: number[];
  positions: number[];
  slots: number[];
  fps: number;
}

/**
 * Ce que produit l'export : `mp4`, partageable, l'effet figé tel que l'app le
 * montre ; ou `avi`, l'AVI moshé tel quel, pour le travailler ailleurs.
 */
export type ExportFormat = 'mp4' | 'avi';

/** Ce que sait faire l'hôte : l'application native a un « Enregistrer sous ». */
export interface HostInfo {
  saveDialog: boolean;
}

/** Un export et où il en est. */
export interface ExportJob {
  id: string;
  format: 'Mp4' | 'Avi';
  state: 'Running' | 'Done' | 'Failed' | 'Cancelled';
  /** De 0 à 1. */
  progress: number;
  fileName: string;
  /** Où il a été enregistré, dans l'application native ; null s'il est à télécharger. */
  path: string | null;
  /** L'encodeur du MP4 : `mpeg4` quand celui de l'OS a manqué. */
  encoder: string | null;
  error: string | null;
}

export class ApiError extends Error {}

/**
 * Le client de l'API de DataMosher. Le montage, la destruction et ffmpeg
 * restent côté serveur ; le front ne reçoit que l'état de la timeline et
 * l'adresse des images à montrer.
 */
@Injectable({ providedIn: 'root' })
export class DataMosherApi {
  limits(): Promise<Limits> {
    return this.json('/api/limits');
  }

  /** Envoie la vidéo ; le serveur la convertit en AVI MPEG-4, avec le GOP demandé. */
  import(file: File, gop: number, maxMb: number): Promise<MoshState> {
    return this.json(`/api/videos?gop=${gop}&maxMb=${maxMb}`, {
      method: 'POST',
      headers: {
        'Content-Type': 'application/octet-stream',
        'X-File-Name': encodeURIComponent(file.name),
      },
      body: file,
    });
  }

  toggleDelete(id: string, frame: number): Promise<ActionResult> {
    return this.post(`/api/videos/${id}/frames/${frame}/delete`);
  }

  duplicate(id: string, frame: number, times: number): Promise<ActionResult> {
    return this.post(`/api/videos/${id}/frames/${frame}/duplicate?times=${times}`);
  }

  clear(id: string, frame: number): Promise<ActionResult> {
    return this.post(`/api/videos/${id}/frames/${frame}/clear`);
  }

  /** Colle les frames [first, first + count) après la frame `after`, `times` fois. */
  paste(
    id: string,
    after: number,
    first: number,
    count: number,
    times: number,
    pFramesOnly: boolean,
  ): Promise<ActionResult> {
    return this.post(
      `/api/videos/${id}/frames/${after}/paste?first=${first}&count=${count}&times=${times}&pFramesOnly=${pFramesOnly}`,
    );
  }

  clearPastes(id: string, after: number): Promise<ActionResult> {
    return this.post(`/api/videos/${id}/frames/${after}/clear-pastes`);
  }

  scriptStep(id: string, step: 'undo' | 'redo' | 'reset'): Promise<ActionResult> {
    return this.post(`/api/videos/${id}/script/${step}`);
  }

  estimate(
    id: string,
    scope: Scope,
    frame: number,
    op: Operator,
    blockSize: number,
  ): Promise<Estimate> {
    return this.json(
      `/api/videos/${id}/destruction/estimate?scope=${scope}&frame=${frame}&op=${op}&blockSize=${blockSize}`,
    );
  }

  destroy(id: string, request: DestructionRequest): Promise<ActionResult> {
    return this.json(`/api/videos/${id}/destruction`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(request),
    });
  }

  journalStep(id: string, step: 'undo' | 'redo' | 'reset'): Promise<ActionResult> {
    return this.post(`/api/videos/${id}/destruction/${step}`);
  }

  playback(id: string, frame: number): Promise<Clip> {
    return this.post(`/api/videos/${id}/playback?frame=${frame}`);
  }

  /** La frame source, telle qu'importée. */
  originalImage(id: string, frame: number): string {
    return `/api/videos/${id}/frames/${frame}/original.jpg`;
  }

  /**
   * La frame dans le rendu moshé ; le hash d'état en fait une adresse stable.
   * `slot` choisit, parmi les frames qui jouent à cette position (copies d'une
   * duplication, frames collées), celle à montrer.
   */
  moshedImage(id: string, frame: number, hash: string, slot = 0): string {
    const url = `/api/videos/${id}/frames/${frame}/moshed.jpg?h=${encodeURIComponent(hash)}`;
    return slot > 0 ? `${url}&slot=${slot}` : url;
  }

  clipImage(id: string, clip: string, kind: 'orig' | 'mosh', index: number): string {
    return `/api/videos/${id}/playback/${clip}/${kind}/${index}.jpg`;
  }

  host(): Promise<HostInfo> {
    return this.json('/api/host');
  }

  /**
   * Lance un export. Avec `save`, dans l'application native, le serveur ouvre
   * « Enregistrer sous » et écrit lui-même le fichier ; `job` est null si
   * l'utilisateur a annulé le dialogue.
   */
  startExport(id: string, format: ExportFormat, save: boolean): Promise<{ job: ExportJob | null }> {
    return this.post(`/api/videos/${id}/exports?format=${format}&save=${save}`);
  }

  exportJob(id: string, job: string): Promise<ExportJob> {
    return this.json(`/api/videos/${id}/exports/${job}`);
  }

  async cancelExport(id: string, job: string): Promise<void> {
    await this.request(`/api/videos/${id}/exports/${job}`, { method: 'DELETE' });
  }

  /** L'export fini, à télécharger par le navigateur lui-même, sans Blob. */
  exportFileUrl(id: string, job: string): string {
    return `/api/videos/${id}/exports/${job}/file`;
  }

  async remove(id: string): Promise<void> {
    await fetch(`/api/videos/${id}`, { method: 'DELETE' }).catch(() => undefined);
  }

  private post<T>(url: string): Promise<T> {
    return this.json(url, { method: 'POST' });
  }

  private async json<T>(url: string, init?: RequestInit): Promise<T> {
    return (await this.request(url, init)).json() as Promise<T>;
  }

  private async request(url: string, init?: RequestInit): Promise<Response> {
    let response: Response;
    try {
      response = await fetch(url, init);
    } catch {
      throw new ApiError('Le serveur ne répond pas.');
    }
    if (response.ok) return response;
    if (response.status === 413) throw new ApiError("Fichier trop lourd pour l'import.");
    // Les erreurs de l'API sont des ProblemDetails : leur « detail » se lit tel quel
    const problem = (await response.json().catch(() => null)) as { detail?: string } | null;
    throw new ApiError(problem?.detail ?? `Erreur ${response.status}.`);
  }
}
