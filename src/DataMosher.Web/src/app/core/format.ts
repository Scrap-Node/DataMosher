const ONE_DECIMAL = new Intl.NumberFormat('fr-FR', {
  minimumFractionDigits: 1,
  maximumFractionDigits: 1,
});
const INTEGER = new Intl.NumberFormat('fr-FR');

/** Espace insécable entre un nombre et son unité, comme le veut l'usage. */
const nb = (value: string, unit: string) => `${value}\u00a0${unit}`;

/** « 512 o », « 1,5 Ko », « 3,2 Mo ». */
export function formatBytes(bytes: number): string {
  if (bytes < 1024) return nb(String(bytes), 'o');
  if (bytes < 1024 * 1024) return nb(ONE_DECIMAL.format(bytes / 1024), 'Ko');
  return nb(ONE_DECIMAL.format(bytes / (1024 * 1024)), 'Mo');
}

/** Un nombre entier, avec l'espace des milliers. */
export function formatCount(value: number): string {
  return INTEGER.format(value).replace(/\u202f/g, '\u00a0');
}

/** Un octet en hexadécimal : « 0xFF ». */
export function formatHex(value: number): string {
  return `0x${Math.round(value).toString(16).toUpperCase().padStart(2, '0')}`;
}

/** Images par seconde : « 25 im/s », « 29,97 im/s ». */
export function formatFps(fps: number): string {
  return nb(new Intl.NumberFormat('fr-FR', { maximumFractionDigits: 2 }).format(fps), 'im/s');
}
