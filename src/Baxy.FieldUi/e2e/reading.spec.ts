import { expect, test } from '@playwright/test';
import { readingText, type ModelReading } from '../src/causes';
import { translator } from '../src/i18n';
import { heldReading, readingNow } from '../src/reading';
import { openView, stopHost, type Host } from './host';

/* VUL1: what the window says is left of the model's read («Preparando el modelo · N % · quedan unos X min») never goes
   up while the person waits. The first test is the read of an RX 7600 on Vulkan as its window showed it every 30 s
   (INFORME_AMD3.md §1): at 4 min of waiting it said «5 min», more than it had said at 2. */

const es = translator('es'), en = translator('en');
const TOTAL = 46822;
// [percent, the minutes the host's count gave; 0 = under a minute]
const SEEN: [number, number][] = [[8, 8], [24, 3], [37, 3], [48, 3], [52, 2], [56, 2], [61, 2], [65, 4], [69, 5], [72, 5], [76, 4],
  [78, 4], [83, 3], [85, 3], [87, 3], [91, 2], [98, 0]];
const reading = (percent: number, minutes: number): ModelReading => ({ done: Math.round((TOTAL * (percent + 0.5)) / 100), total: TOTAL, seconds_left: minutes ? minutes * 60 - 10 : 30 });

function said(readings: ModelReading[], t = es): string[] {
  let held: ModelReading | null = null;
  return readings.map((r) => { held = heldReading(r, held); return readingText(held!, t).split(' · ').slice(2).join(' · '); });
}

test('el plazo que se dice no sube mientras la persona espera: cuando la cuenta sube, se dice que tarda más, sin minutos', () => {
  const texts = said(SEEN.map(([p, m]) => reading(p, m)));
  expect(texts.slice(0, 7)).toEqual(['quedan unos 8 min', 'quedan unos 3 min', 'quedan unos 3 min', 'quedan unos 3 min', 'quedan unos 2 min', 'quedan unos 2 min', 'quedan unos 2 min']);
  // the count went up to 4 and 5 min and came down to 3: more than the 2 already said
  expect(texts.slice(7, 15)).toEqual(Array(8).fill('tarda más de lo previsto'));
  expect(texts.slice(15)).toEqual(['quedan unos 2 min', 'queda menos de 1 min']);
  // and the minutes said are never more than the ones said before
  const minutes = texts.map((x) => (x.startsWith('quedan unos ') ? +x.split(' ')[2] : x.startsWith('queda menos') ? 0 : null)).filter((m) => m !== null);
  expect(minutes).toEqual([...minutes].sort((a, b) => b! - a!));
});

test('el porcentaje se sigue diciendo siempre, y en inglés se dice lo mismo', () => {
  let held: ModelReading | null = null;
  const lines = SEEN.map(([p, m]) => { held = heldReading(reading(p, m), held); return readingText(held!, en); });
  expect(lines[6]).toBe('Getting the model ready · 61 % · about 2 min left');
  expect(lines[8]).toBe('Getting the model ready · 69 % · taking longer than expected');
  expect(lines[16]).toBe('Getting the model ready · 98 % · less than 1 min left');
});

test('una lectura nueva (otro prefijo, o el arranque que empieza otra vez) no hereda lo que se dijo de la anterior', () => {
  expect(said([reading(50, 2), { done: 2048, total: TOTAL, seconds_left: 400 }])).toEqual(['quedan unos 2 min', 'quedan unos 7 min']);
  expect(said([reading(50, 2), { done: 30000, total: 32065, seconds_left: 400 }])).toEqual(['quedan unos 2 min', 'quedan unos 7 min']);
});

test('sin cuenta del host no se dice plazo ni que tarda más; y la cuenta que vuelve sin subir se dice', () => {
  expect(said([reading(10, 3), { done: 9000, total: TOTAL }, reading(30, 3), reading(40, 2)]))
    .toEqual(['quedan unos 3 min', '', 'quedan unos 3 min', 'quedan unos 2 min']);
  expect(said([{ done: 1024, total: TOTAL }, { done: 2048, total: TOTAL, seconds_left: null }])).toEqual(['', '']);
  expect(heldReading(null, reading(10, 3))).toBeNull();
});

/* ARR2 (P6): the cold start of cand-166 on the GTX 1650 (VIVR1, arranque_frio.txt; 23,571 tokens, read until 609.4 s).
   What the host said was left at each batch, before ARR2 (as the window showed it) and with it (tests/
   test_cuenta_arranque_1650.py). The window said «queda menos de 1 min» at 535.3 s and kept it until the read ended,
   74 s later: by 595 s that minute had passed, and the window still promised it. A phrase never stays longer than the
   time it says: past it, the window says the read takes longer than expected. */
const COLD_TOTAL = 23571, COLD_END = 609.4;
const COLD_DONE = [2048, 4096, 6144, 8192, 10240, 12288, 14336, 16384, 18432, 20480, 22528, 23055, 23557];
const COLD_AT = [421.7, 433.9, 446.0, 458.2, 472.4, 486.6, 501.8, 518.1, 535.3, 553.6, 571.9, 581.0, 582.0];
const BEFORE: (number | null)[] = [null, null, 104, 92, 79, 73, 73, 61, 46, 28, 10, 5, 0];
const AFTER: (number | null)[] = [null, null, 123, 107, 95, 89, 76, 61, 46, 29, 10, 5, 0];

/** what the window says each second of the read, from the host's counts: [second, minutes said (0 = under one) or null]. */
function window1650(counts: (number | null)[]): [number, number | 'slower' | null][] {
  let held: ModelReading | null = null;
  const seen: [number, number | 'slower' | null][] = [];
  for (let second = 422; second < COLD_END; second++) {
    const i = COLD_AT.findLastIndex((at) => at <= second);
    if (COLD_AT[i] > second - 1) held = heldReading({ done: COLD_DONE[i], total: COLD_TOTAL, seconds_left: counts[i] }, held, COLD_AT[i] * 1000);
    const text = readingText(readingNow(held!, second * 1000), es);
    seen.push([second, text.includes('quedan unos ') ? +text.split('quedan unos ')[1].split(' ')[0] : text.includes('menos de 1 min') ? 0 : text.includes('tarda más') ? 'slower' : null]);
  }
  return seen;
}

/** how long, at the longest, a phrase with minutes stayed on the window past the time it says (s). */
function pastItsTime(seen: [number, number | 'slower' | null][]): number {
  let worst = 0, since = 0, last: number | 'slower' | null = null;
  for (const [second, said] of seen) {
    if (said !== last) { since = second; last = said; }
    if (typeof said === 'number') worst = Math.max(worst, second - since - (said === 0 ? 60 : said * 60));
  }
  return worst;
}

test('ARR2: en el arranque en frío de la 1650 ninguna frase se queda más tiempo del que dice', () => {
  for (const counts of [BEFORE, AFTER]) expect(pastItsTime(window1650(counts))).toBeLessThanOrEqual(0);
  // what it says once «menos de 1 min» has passed: that it takes longer, with its percentage
  const after = window1650(AFTER);
  expect(after.find(([second]) => second === 600)![1]).toBe('slower');
});

test('ARR2: con la cuenta arreglada dice «3 min» a los 446 s (quedaban 163) y «2 min» deja de estar clavado', () => {
  const before = window1650(BEFORE), after = window1650(AFTER);
  const at = (seen: typeof after, second: number) => seen.find(([s]) => s === second)![1];
  expect(at(before, 446)).toBe(2);
  expect(at(after, 446)).toBe(3);
  const two = (seen: typeof after) => seen.filter(([, said]) => said === 2).length;
  // «2 min» was on the window 89 s; it now never stays past its own 2 min, and is said from 458 s, with 151 s left
  expect(two(before)).toBeGreaterThanOrEqual(88);
  expect(two(after)).toBeLessThanOrEqual(120);
  // and the window never says less time than was left by more than 31 s (43 s before ARR2): 27 of them are the end the
  // server spends once (99 % → 100 %), which no count sees before it happens
  for (const [second, said] of after) if (typeof said === 'number') expect(COLD_END - second - (said === 0 ? 60 : said * 60)).toBeLessThanOrEqual(31);
});

let h: Host;
test.afterEach(async () => { await h?.close(); });
test.afterAll(async () => { await stopHost(); });

test('en la ventana: el plazo que sube se cambia por «tarda más de lo previsto» y vuelve cuando baja de lo dicho', async () => {
  h = await openView();
  const boot = { type: 'boot', stt: true, wake: true, tts: true, model: false, startedAt: Date.now(), readyAt: null };
  h.emit({ type: 'agent', built: true, ready: false, powered: true });
  const panel = h.page.locator('.bx-boot');
  h.emit({ ...boot, reading: reading(61, 2) });
  await expect(panel).toContainText('Preparando el modelo · 61 % · quedan unos 2 min');
  h.emit({ ...boot, reading: reading(69, 5) });
  await expect(panel).toContainText('Preparando el modelo · 69 % · tarda más de lo previsto');
  await expect(panel).not.toContainText('quedan unos');
  h.emit({ ...boot, reading: reading(91, 2) });
  await expect(panel).toContainText('Preparando el modelo · 91 % · quedan unos 2 min');
  h.emit({ ...boot, reading: reading(98, 0) });
  await expect(panel).toContainText('Preparando el modelo · 98 % · queda menos de 1 min');
});

test('ARR2, en la ventana: «queda menos de 1 min» que ya pasó se cambia por «tarda más de lo previsto»', async () => {
  h = await openView();
  await h.page.clock.install();
  const boot = { type: 'boot', stt: true, wake: true, tts: true, model: false, startedAt: Date.now(), readyAt: null };
  h.emit({ type: 'agent', built: true, ready: false, powered: true });
  const panel = h.page.locator('.bx-boot');
  h.emit({ ...boot, reading: { done: 18432, total: COLD_TOTAL, seconds_left: 46 } });
  await expect(panel).toContainText('Preparando el modelo · 78 % · queda menos de 1 min');
  await h.page.clock.runFor(61_000);
  await expect(panel).toContainText('Preparando el modelo · 78 % · tarda más de lo previsto');
  await expect(panel).not.toContainText('queda menos de 1 min');
});
