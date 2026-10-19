import { formatBytes, formatCount, formatFps, formatHex } from './format';

describe('mise en forme', () => {
  it('écrit les tailles en octets, Ko et Mo', () => {
    expect(formatBytes(512)).toBe('512 o');
    expect(formatBytes(1536)).toBe('1,5 Ko');
    expect(formatBytes(880.2 * 1024)).toBe('880,2 Ko');
  });

  it('sépare les milliers sans couper le nombre', () => {
    expect(formatCount(14158)).toBe('14 158');
    expect(formatCount(12)).toBe('12');
  });

  it('écrit la cadence et les octets en hexadécimal', () => {
    expect(formatFps(25)).toBe('25 im/s');
    expect(formatFps(29.97)).toBe('29,97 im/s');
    expect(formatHex(255)).toBe('0xFF');
  });
});
