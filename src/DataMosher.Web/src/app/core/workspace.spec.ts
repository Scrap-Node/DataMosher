import { TestBed } from '@angular/core/testing';
import { ScrapToast } from '@scrapnode/scrap-ui';
import { DataMosherApi, type ActionResult, type MoshState } from './api';
import { Workspace } from './workspace';

/** Un état minimal, avec `passes` passes de destruction au journal. */
function state(passes: number, edits = 0): MoshState {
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
    hash: `h${passes}-${edits}`,
    script: { count: edits, canUndo: edits > 0, canRedo: false },
    journal: { count: passes, canUndo: passes > 0, canRedo: false },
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
