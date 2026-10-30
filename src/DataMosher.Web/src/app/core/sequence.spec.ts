import { FRAME, type Insertion } from './api';
import { clipIndex, describeRange, pasteMarks, sourcesAt, step, type Montage } from './sequence';

const K = FRAME.keyframe;

/** Six frames, I-frames en 0 et 3. */
function montage(edits: Partial<Montage> = {}): Montage {
  return { frames: [K, 0, 0, K, 0, 0], duplicates: {}, insertions: [], ...edits };
}

function paste(
  after: number,
  first: number,
  count: number,
  times = 1,
  pFramesOnly = false,
): Insertion {
  return { after, first, count, times, pFramesOnly, total: 0 };
}

describe('sourcesAt', () => {
  it("donne la frame elle-même quand rien n'y touche", () => {
    expect(sourcesAt(montage(), 2)).toEqual([2]);
  });

  it('répète une frame dupliquée, et ne donne rien pour une frame supprimée', () => {
    const m = montage({
      frames: [K, FRAME.duplicated, 0, K | FRAME.deleted, 0, 0],
      duplicates: { 1: 3 },
    });
    expect(sourcesAt(m, 1)).toEqual([1, 1, 1]);
    expect(sourcesAt(m, 3)).toEqual([]);
  });

  it('met les frames collées après les occurrences propres, copie après copie et collage après collage', () => {
    const m = montage({ insertions: [paste(1, 4, 2, 2), paste(1, 0, 1)] });
    expect(sourcesAt(m, 1)).toEqual([1, 4, 5, 4, 5, 0]);
  });

  it('laisse les I-frames de côté pour un collage « P-frames seulement »', () => {
    const m = montage({ insertions: [paste(5, 2, 3, 1, true)] });
    expect(sourcesAt(m, 5)).toEqual([5, 2, 4]);
  });
});

describe('step', () => {
  const m = montage({ insertions: [paste(1, 4, 2)] }); // 1 joue, puis 4 et 5 collées

  it('parcourt les frames collées avant de passer à la frame suivante', () => {
    expect(step(m, { frame: 1, slot: 0 }, 1)).toEqual({ frame: 1, slot: 1 });
    expect(step(m, { frame: 1, slot: 2 }, 1)).toEqual({ frame: 2, slot: 0 });
  });

  it('en reculant, arrive sur la dernière frame collée', () => {
    expect(step(m, { frame: 2, slot: 0 }, -1)).toEqual({ frame: 1, slot: 2 });
    expect(step(m, { frame: 1, slot: 1 }, -1)).toEqual({ frame: 1, slot: 0 });
  });

  it('ne sort pas de la timeline', () => {
    expect(step(m, { frame: 0, slot: 0 }, -1)).toEqual({ frame: 0, slot: 0 });
    expect(step(m, { frame: 5, slot: 0 }, 1)).toEqual({ frame: 5, slot: 0 });
  });
});

describe('clipIndex', () => {
  // la frame 2 supprimée, deux frames collées après la frame 3
  const clip = { positions: [0, 1, 3, 3, 3, 4], slots: [0, 0, 0, 1, 2, 0] };

  it('retrouve la frame et son rang', () => {
    expect(clipIndex(clip, { frame: 3, slot: 2 })).toBe(4);
  });

  it("part de ce qui joue à la place d'une frame supprimée", () => {
    expect(clipIndex(clip, { frame: 2, slot: 0 })).toBe(2);
  });

  it('part du début si la place est hors du clip', () => {
    expect(clipIndex(clip, { frame: 9, slot: 0 })).toBe(0);
  });
});

describe('pasteMarks', () => {
  it('additionne les collages qui suivent la même frame', () => {
    const m = montage({
      insertions: [
        { ...paste(1, 4, 2), total: 2 },
        { ...paste(1, 0, 1), total: 1 },
        { ...paste(4, 0, 3), total: 3 },
      ],
    });
    expect(pasteMarks(m)).toEqual([
      { after: 1, total: 3 },
      { after: 4, total: 3 },
    ]);
  });
});

describe('describeRange', () => {
  it('compte les frames et les I-frames, bornes comprises', () => {
    expect(describeRange(montage(), { first: 2, last: 5 })).toEqual({ count: 4, keyframes: 1 });
  });
});
