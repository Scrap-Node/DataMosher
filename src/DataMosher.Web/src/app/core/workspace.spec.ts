import { TestBed } from '@angular/core/testing';
import { ScrapToast } from '@scrapnode/scrap-ui';
import { DataMosherApi, type ActionResult, type Clip, type ExportJob, type MoshState } from './api';
import { Player } from './player';
import { Workspace } from './workspace';

/**
 * Un état minimal, avec `passes` passes de destruction annulables au journal,
 * et `merged` passes fusionnées dans sa base.
 */
function state(passes: number, edits = 0, merged = 0): MoshState {
  return {
    id: 'v1',
    fileName: 'clip.mp4',
    truncated: false,
    maxMb: 200,
    frameCount: 4,
    keyframeCount: 1,
    fps: 25,
    outputFrames: 4,
    frames: [1, 0, 0, 0],
    duplicates: {},
    insertions: [],
    hash: `h${passes}-${edits}-${merged}`,
    script: { count: edits, canUndo: edits > 0, canRedo: false, merged: 0 },
    journal: { count: passes, canUndo: passes > 0, canRedo: false, merged },
  };
}

const result = (changed: boolean, s: MoshState): ActionResult => ({ changed, state: s });

describe('Workspace, retours par toast', () => {
  let ws: Workspace;
  let toast: ScrapToast;
  let api: {
    estimate: ReturnType<typeof vi.fn>;
    destroy: ReturnType<typeof vi.fn>;
    journalStep: ReturnType<typeof vi.fn>;
    toggleDelete: ReturnType<typeof vi.fn>;
  };

  beforeEach(() => {
    api = {
      estimate: vi
        .fn()
        .mockResolvedValue({ regions: 1, bytes: 1, blocks: 1, effectiveBlockSize: 64 }),
      destroy: vi.fn(),
      journalStep: vi.fn(),
      toggleDelete: vi.fn(),
    };
    TestBed.configureTestingModule({ providers: [{ provide: DataMosherApi, useValue: api }] });
    ws = TestBed.inject(Workspace);
    toast = TestBed.inject(ScrapToast);
    ws.state.set(state(0));
  });

  afterEach(() => toast.clear());

  it("annonce une passe appliquée, et son « Annuler » l'annule", async () => {
    api.destroy.mockResolvedValue(result(true, state(1)));
    api.journalStep.mockResolvedValue(result(true, state(0)));
    await ws.destroy();

    const [item] = toast.items();
    expect(item.message).toBe('Passe 1 appliquée');
    expect(item.tone).toBe('success');
    expect(item.action?.label).toBe('Annuler');

    toast.act(item.id);
    await vi.waitFor(() => expect(api.journalStep).toHaveBeenCalledWith('v1', 'undo'));
    await vi.waitFor(() => expect(ws.state()?.journal.count).toBe(0));
  });

  it('ne garde que le toast de la dernière passe', async () => {
    api.destroy.mockResolvedValueOnce(result(true, state(1)));
    api.destroy.mockResolvedValueOnce(result(true, state(2)));
    await ws.destroy();
    await ws.destroy();
    expect(toast.items().map((t) => t.message)).toEqual(['Passe 2 appliquée']);
  });

  it("n'annule rien si la passe n'est plus la dernière", async () => {
    api.destroy.mockResolvedValue(result(true, state(1)));
    await ws.destroy();
    const [item] = toast.items();
    // une autre passe est arrivée sans passer par ce toast
    ws.state.set(state(2));
    toast.act(item.id);
    await Promise.resolve();
    expect(api.journalStep).not.toHaveBeenCalled();
  });

  it('prévient quand une passe ne touche aucun bloc', async () => {
    api.destroy.mockResolvedValue(result(false, state(0)));
    await ws.destroy();
    const [item] = toast.items();
    expect(item.tone).toBe('warning');
    expect(item.action).toBeUndefined();
  });

  it("dit par un toast qu'une action a échoué", async () => {
    api.toggleDelete.mockRejectedValue(new Error('Session expirée.'));
    await ws.toggleDelete();
    const [item] = toast.items();
    expect(item.tone).toBe('danger');
    expect(item.message).toBe('Session expirée.');
  });

  it('tient la vidéo pour modifiée dès une édition ou une passe', () => {
    expect(ws.modified()).toBe(false);
    ws.state.set(state(0, 1));
    expect(ws.modified()).toBe(true);
    ws.state.set(state(1, 0));
    expect(ws.modified()).toBe(true);
  });

  it('numérote la passe parmi les passes appliquées, fusionnées comprises', async () => {
    // la 25e passe : 20 annulables, 5 fusionnées dans la base
    api.destroy.mockResolvedValue(result(true, state(20, 0, 5)));
    api.journalStep.mockResolvedValue(result(true, state(19, 0, 5)));
    await ws.destroy();

    const [item] = toast.items();
    expect(item.message).toBe('Passe 25 appliquée');
    // la barre d'état compte comme le toast
    expect(ws.appliedPasses()).toBe(25);
    toast.act(item.id);
    await vi.waitFor(() => expect(api.journalStep).toHaveBeenCalledWith('v1', 'undo'));
  });

  it('garde la vidéo modifiée, et « Tout annuler » possible, tant que des passes fusionnées restent appliquées', () => {
    expect(ws.canResetJournal()).toBe(false);
    // toutes les passes annulables annulées : il ne reste que la base
    ws.state.set({
      ...state(0, 0, 5),
      journal: { count: 0, canUndo: false, canRedo: true, merged: 5 },
    });
    expect(ws.modified()).toBe(true);
    expect(ws.canResetJournal()).toBe(true);
    ws.state.set(state(2));
    expect(ws.canResetJournal()).toBe(true);
    ws.state.set(state(0));
    expect(ws.modified()).toBe(false);
    expect(ws.canResetJournal()).toBe(false);
  });
});

describe("Workspace, estimation d'une passe", () => {
  let ws: Workspace;
  let api: { estimate: ReturnType<typeof vi.fn> };

  /** Les effets passent, puis le délai avant l'appel. */
  const settle = async () => {
    TestBed.tick();
    await vi.advanceTimersByTimeAsync(200);
  };

  beforeEach(() => {
    vi.useFakeTimers();
    api = {
      estimate: vi
        .fn()
        .mockResolvedValue({ regions: 1, bytes: 1, blocks: 1, effectiveBlockSize: 64 }),
    };
    TestBed.configureTestingModule({ providers: [{ provide: DataMosherApi, useValue: api }] });
    ws = TestBed.inject(Workspace);
  });

  afterEach(() => vi.useRealTimers());

  it('ne la redemande ni à chaque frame, ni à chaque édition, hors de la portée « frame courante »', async () => {
    ws.state.set(state(0));
    await settle();
    expect(api.estimate).toHaveBeenCalledTimes(1);

    // le masque ne dépend que des frames de l'import
    ws.currentFrame.set(2);
    await settle();
    ws.state.set(state(1));
    await settle();
    expect(api.estimate).toHaveBeenCalledTimes(1);

    // la portée « frame courante » suit la frame
    ws.scope.set('CurrentFrame');
    await settle();
    expect(api.estimate).toHaveBeenLastCalledWith('v1', 'CurrentFrame', 2, 'Xor', 64);
    ws.currentFrame.set(3);
    await settle();
    expect(api.estimate).toHaveBeenLastCalledWith('v1', 'CurrentFrame', 3, 'Xor', 64);

    ws.blockSize.set(32);
    await settle();
    expect(api.estimate).toHaveBeenLastCalledWith('v1', 'CurrentFrame', 3, 'Xor', 32);
    expect(api.estimate).toHaveBeenCalledTimes(4);
  });
});

describe("Workspace, réponses de l'estimation", () => {
  let ws: Workspace;
  let api: { estimate: ReturnType<typeof vi.fn> };
  const answer = (regions: number) => ({ regions, bytes: 1, blocks: 1, effectiveBlockSize: 64 });

  const settle = async () => {
    TestBed.tick();
    await vi.advanceTimersByTimeAsync(200);
  };

  beforeEach(() => {
    vi.useFakeTimers();
    api = { estimate: vi.fn() };
    TestBed.configureTestingModule({ providers: [{ provide: DataMosherApi, useValue: api }] });
    ws = TestBed.inject(Workspace);
  });

  afterEach(() => vi.useRealTimers());

  it('ignore une réponse arrivée après que la question a changé', async () => {
    let slow!: (value: unknown) => void;
    api.estimate
      .mockReturnValueOnce(new Promise((resolve) => (slow = resolve)))
      .mockResolvedValueOnce(answer(2));
    ws.state.set(state(0));
    await settle();
    ws.scope.set('KeyframesOnly');
    await settle();
    expect(ws.estimate()?.regions).toBe(2);

    // la réponse à la première question arrive en dernier : elle ne compte plus
    slow(answer(1));
    await settle();
    expect(ws.estimate()?.regions).toBe(2);
  });

  it('ne fige pas un échec : la redemande tout de suite, puis à la prochaine action', async () => {
    api.estimate
      .mockRejectedValueOnce(new Error('Le serveur ne répond pas.'))
      .mockRejectedValueOnce(new Error('Le serveur ne répond pas.'))
      .mockResolvedValueOnce(answer(3));
    ws.state.set(state(0));
    await settle();
    await settle();
    expect(api.estimate).toHaveBeenCalledTimes(2);
    expect(ws.estimate()).toBeNull();

    // rien ne change : pas de nouvelle demande en boucle
    await settle();
    expect(api.estimate).toHaveBeenCalledTimes(2);

    // une passe appliquée entre-temps : l'estimation repart, et revient
    ws.state.set(state(1));
    await settle();
    expect(api.estimate).toHaveBeenCalledTimes(3);
    expect(ws.estimate()?.regions).toBe(3);
  });
});

describe('Workspace, copier-coller', () => {
  let ws: Workspace;
  let toast: ScrapToast;
  let api: { estimate: ReturnType<typeof vi.fn>; paste: ReturnType<typeof vi.fn> };

  beforeEach(() => {
    api = {
      estimate: vi
        .fn()
        .mockResolvedValue({ regions: 1, bytes: 1, blocks: 1, effectiveBlockSize: 64 }),
      paste: vi.fn(),
    };
    TestBed.configureTestingModule({ providers: [{ provide: DataMosherApi, useValue: api }] });
    ws = TestBed.inject(Workspace);
    toast = TestBed.inject(ScrapToast);
    ws.state.set(state(0));
  });

  afterEach(() => toast.clear());

  it("étend la sélection depuis l'ancre, et un clic simple la ramène à une frame", () => {
    ws.selectFrame(3);
    ws.extendSelection(1);
    expect(ws.selection()).toEqual({ first: 1, last: 3 });
    expect(ws.currentFrame()).toBe(1);

    ws.selectFrame(2);
    expect(ws.selection()).toEqual({ first: 2, last: 2 });
  });

  it('copie la sélection, puis la colle après la frame courante', async () => {
    ws.selectFrame(1);
    ws.extendSelection(3);
    ws.copy();
    expect(ws.clipboard()).toEqual({ first: 1, last: 3 });

    ws.selectFrame(0);
    ws.pasteTimes.set(2);
    api.paste.mockResolvedValue(result(true, state(0, 1)));
    await ws.paste();

    expect(api.paste).toHaveBeenCalledWith('v1', 0, 1, 3, 2, false);
    expect(ws.state()?.script.count).toBe(1);
  });

  it("prévient au lieu d'appeler le serveur quand il n'y a rien à coller", async () => {
    await ws.paste();
    expect(toast.items()[0].tone).toBe('warning');

    // la copie ne contient que l'I-frame 0, que « P-frames seulement » écarte
    ws.selectFrame(0);
    ws.copy();
    ws.pastePFramesOnly.set(true);
    expect(ws.pasteTotal()).toBe(0);
    await ws.paste();
    expect(api.paste).not.toHaveBeenCalled();
  });

  it('parcourt les frames collées image par image, la tête restant sur leur point de collage', () => {
    ws.state.set({
      ...state(0, 1),
      insertions: [{ after: 1, first: 2, count: 2, times: 1, pFramesOnly: false, total: 2 }],
    });
    ws.selectFrame(1);

    ws.stepFrame(1);
    expect([ws.currentFrame(), ws.slot(), ws.shownSource()]).toEqual([1, 1, 2]);
    ws.stepFrame(1);
    expect([ws.currentFrame(), ws.slot(), ws.shownSource()]).toEqual([1, 2, 3]);
    ws.stepFrame(1);
    expect([ws.currentFrame(), ws.slot()]).toEqual([2, 0]);
  });
});

/** Un export MP4 à télécharger, à compléter. */
const job = (over: Partial<ExportJob> = {}): ExportJob => ({
  id: 'j1',
  format: 'Mp4',
  state: 'Running',
  progress: 0,
  fileName: 'clip-moshed.mp4',
  path: null,
  encoder: null,
  error: null,
  ...over,
});

describe('Workspace, export', () => {
  let ws: Workspace;
  let toast: ScrapToast;
  let click: ReturnType<typeof vi.spyOn>;
  let api: {
    estimate: ReturnType<typeof vi.fn>;
    startExport: ReturnType<typeof vi.fn>;
    exportJob: ReturnType<typeof vi.fn>;
    cancelExport: ReturnType<typeof vi.fn>;
    exportFileUrl: ReturnType<typeof vi.fn>;
  };
  const messages = () => toast.items().map((t) => [t.tone, t.message]);

  beforeEach(() => {
    api = {
      estimate: vi
        .fn()
        .mockResolvedValue({ regions: 1, bytes: 1, blocks: 1, effectiveBlockSize: 64 }),
      startExport: vi.fn(),
      exportJob: vi.fn(),
      cancelExport: vi.fn().mockResolvedValue(undefined),
      exportFileUrl: vi.fn((id: string, j: string) => `/api/videos/${id}/exports/${j}/file`),
    };
    TestBed.configureTestingModule({ providers: [{ provide: DataMosherApi, useValue: api }] });
    ws = TestBed.inject(Workspace);
    toast = TestBed.inject(ScrapToast);
    ws.state.set(state(0));
    // le téléchargement passe par le clic d'un lien : on le retient sans naviguer
    click = vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(() => {});
  });

  afterEach(() => {
    toast.clear();
    vi.restoreAllMocks();
  });

  it("suit un MP4 jusqu'au bout, puis le fait télécharger", async () => {
    api.startExport.mockResolvedValue({ job: job() });
    api.exportJob
      .mockResolvedValueOnce(job({ progress: 0.5 }))
      .mockResolvedValueOnce(job({ state: 'Done', progress: 1, encoder: 'h264_videotoolbox' }));

    const running = ws.exportFile('mp4');
    await vi.waitFor(() => expect(ws.exportJob()?.progress).toBe(0.5));
    await running;

    expect(api.startExport).toHaveBeenCalledWith('v1', 'mp4', false);
    expect(click).toHaveBeenCalledOnce();
    expect((click.mock.contexts[0] as HTMLAnchorElement).href).toContain(
      '/api/videos/v1/exports/j1/file',
    );
    expect(messages()).toEqual([['success', 'Exporté : clip-moshed.mp4']]);
    expect(ws.exportJob()).toBeNull();
  });

  it('dit quand le MP4 a dû se rabattre sur le MPEG-4', async () => {
    api.startExport.mockResolvedValue({ job: job({ state: 'Done', encoder: 'mpeg4' }) });
    await ws.exportFile('mp4');
    expect(messages()[0][1]).toContain('en MPEG-4');
  });

  it("annuler arrête le suivi, sans toast d'erreur", async () => {
    api.startExport.mockResolvedValue({ job: job() });
    api.exportJob.mockResolvedValue(job({ progress: 0.2 }));

    const running = ws.exportFile('mp4');
    await vi.waitFor(() => expect(ws.exportJob()).not.toBeNull());
    await ws.cancelExport();
    await running;

    expect(api.cancelExport).toHaveBeenCalledWith('v1', 'j1');
    expect(messages()).toEqual([['neutral', 'Export annulé.']]);
    expect(ws.exportJob()).toBeNull();
    expect(click).not.toHaveBeenCalled();
  });

  it('dit pourquoi un export a échoué', async () => {
    api.startExport.mockResolvedValue({
      job: job({ state: 'Failed', error: "Aucun encodeur n'a pu produire le MP4." }),
    });
    await ws.exportFile('mp4');
    expect(messages()).toEqual([
      ['danger', "Export impossible : Aucun encodeur n'a pu produire le MP4."],
    ]);
  });

  it("dans l'application native, dit où l'export est enregistré", async () => {
    ws.saveDialog.set(true);
    api.startExport.mockResolvedValue({
      job: job({ format: 'Avi', state: 'Done', path: '/Users/moi/clip-moshed.avi' }),
    });

    await ws.exportFile('avi');

    expect(api.startExport).toHaveBeenCalledWith('v1', 'avi', true);
    expect(click).not.toHaveBeenCalled();
    expect(messages()).toEqual([['success', 'Exporté : /Users/moi/clip-moshed.avi']]);
  });

  it('ne dit rien quand « Enregistrer sous » est refermé', async () => {
    ws.saveDialog.set(true);
    api.startExport.mockResolvedValue({ job: null });
    await ws.exportFile('avi');
    expect(messages()).toEqual([]);
    expect(ws.exportJob()).toBeNull();
  });
});

describe('Workspace, une autre vidéo importée pendant une requête', () => {
  let ws: Workspace;
  let toast: ScrapToast;
  let api: Record<string, ReturnType<typeof vi.fn>>;

  /** Une promesse que le test résout quand il veut : la réponse d'une requête en vol. */
  function deferred<T>() {
    let resolve!: (value: T) => void;
    let reject!: (error: unknown) => void;
    const promise = new Promise<T>((res, rej) => ((resolve = res), (reject = rej)));
    return { promise, resolve, reject };
  }

  const video = (id: string, passes = 0): MoshState => ({
    ...state(passes),
    id,
    hash: `${id}-${passes}`,
  });
  const file = (name: string) => new File([new Uint8Array(4)], name);

  beforeEach(() => {
    api = {
      estimate: vi
        .fn()
        .mockResolvedValue({ regions: 1, bytes: 1, blocks: 1, effectiveBlockSize: 64 }),
      destroy: vi.fn(),
      import: vi.fn(),
      remove: vi.fn().mockResolvedValue(undefined),
      startExport: vi.fn(),
      exportJob: vi.fn(),
    };
    TestBed.configureTestingModule({ providers: [{ provide: DataMosherApi, useValue: api }] });
    ws = TestBed.inject(Workspace);
    toast = TestBed.inject(ScrapToast);
    ws.state.set(video('A'));
  });

  afterEach(() => toast.clear());

  it("n'applique pas une passe de la vidéo A à la vidéo B importée entre-temps", async () => {
    const pass = deferred<ActionResult>();
    api['destroy'].mockReturnValue(pass.promise);
    api['import'].mockResolvedValue(video('B'));

    const destroying = ws.destroy();
    await ws.import(file('b.mp4'));
    expect(ws.state()?.id).toBe('B');

    pass.resolve(result(true, video('A', 1)));
    await destroying;
    expect(ws.state()?.id).toBe('B');
    expect(ws.state()?.journal.count).toBe(0);
    expect(toast.items()).toEqual([]);
    expect(api['remove']).toHaveBeenCalledWith('A');
  });

  it("ne dit pas d'erreur quand la vidéo A, fermée par l'import de B, ne répond plus", async () => {
    const pass = deferred<ActionResult>();
    api['destroy'].mockReturnValue(pass.promise);
    api['import'].mockResolvedValue(video('B'));

    const destroying = ws.destroy();
    await ws.import(file('b.mp4'));
    pass.reject(new Error("Cette vidéo n'est plus chargée : réimporte-la."));
    await destroying;
    expect(ws.state()?.id).toBe('B');
    expect(toast.items()).toEqual([]);
  });

  it('garde le dernier import lancé, même si le précédent finit après lui', async () => {
    const first = deferred<MoshState>();
    api['import'].mockReturnValueOnce(first.promise).mockResolvedValueOnce(video('C'));

    const slow = ws.import(file('b.mp4'));
    await ws.import(file('c.mp4'));
    expect(ws.state()?.id).toBe('C');

    first.resolve(video('B'));
    await slow;
    expect(ws.state()?.id).toBe('C');
    // la vidéo B, jamais affichée, ne reste pas ouverte sur le serveur
    expect(api['remove']).toHaveBeenCalledWith('B');
    expect(ws.importing()).toBe(false);
  });

  it('ne lit pas le clip de la vidéo A sur la vidéo B, même à la même clé', async () => {
    const clip = deferred<Clip>();
    api['playback'] = vi.fn().mockReturnValue(clip.promise);
    api['import'].mockResolvedValue(video('B'));
    // deux vidéos fraîchement importées ont la même clé d'état
    ws.state.set({ ...video('A'), hash: 'neuve' });
    api['import'].mockResolvedValue({ ...video('B'), hash: 'neuve' });

    const playing = ws.playPause();
    await ws.import(file('b.mp4'));
    clip.resolve({
      origClip: 'o0-3',
      moshClip: 'neuve',
      start: 0,
      end: 4,
      mapped: [0, 1, 2, 3],
      positions: [0, 1, 2, 3],
      slots: [0, 0, 0, 0],
      fps: 25,
    });
    await playing;
    expect(TestBed.inject(Player).clip()).toBeNull();
  });

  it("abandonne sans bruit l'export de la vidéo A quand B est importée", async () => {
    const started = deferred<{ job: ExportJob | null }>();
    api['startExport'].mockReturnValue(started.promise);
    api['import'].mockResolvedValue(video('B'));

    const exporting = ws.exportFile('mp4');
    await ws.import(file('b.mp4'));
    started.resolve({
      job: {
        id: 'j1',
        format: 'Mp4',
        state: 'Running',
        progress: 0,
        fileName: 'clip-moshed.mp4',
        path: null,
        encoder: null,
        error: null,
      },
    });
    await exporting;
    expect(ws.exportJob()).toBeNull();
    expect(api['exportJob']).not.toHaveBeenCalled();
    expect(toast.items()).toEqual([]);
  });
});
