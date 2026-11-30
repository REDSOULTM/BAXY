import { expect, test } from '@playwright/test';
import { openView, stopHost, type Host } from './host';

/* APPB13 (MICDEF1): a profile that never chose a microphone mode (no `baxy.mic`) does not open the microphone until the
   person has seen a card and chosen. The default stays «Siempre activo» (00_IDENTIDAD): it is the one marked in the card.
   Against the stand-in host (host.ts): headless, no BAXY, no microphone. */

// a card that is not there fails in seconds, not in the two minutes of a test's own timeout
test.use({ actionTimeout: 10_000 });

let h: Host;
test.afterEach(async () => { await h?.close(); });
test.afterAll(async () => { await stopHost(); });

const starts = () => h.calls.filter((c) => c.path === '/voice/start').length;
const stored = () => h.page.evaluate(() => localStorage.getItem('baxy.mic'));
const card = () => h.page.getByRole('dialog', { name: 'Antes de abrir el micrófono' });
const option = (name: RegExp) => card().getByRole('button', { name });
/** the view had time to apply a mode if it were going to */
const settle = () => h.page.waitForTimeout(900);

test('perfil sin elección: la tarjeta sale con «Siempre activo» marcado y el micrófono no se abre', async () => {
  h = await openView({ fresh: true });
  await expect(card()).toBeVisible();
  await settle();
  expect(starts()).toBe(0);
  expect(h.calls.filter((c) => c.path === '/voice/stop' || c.path === '/voice/trigger')).toEqual([]);
  expect(await stored()).toBeNull();
  // the three modes, and the default is the one marked
  await expect(option(/Apagado/)).toBeVisible();
  await expect(option(/Mantener para hablar/)).toBeVisible();
  await expect(option(/Siempre activo/)).toHaveAttribute('aria-current', 'true');
  await expect(option(/Apagado/)).not.toHaveAttribute('aria-current', 'true');
  await expect(option(/Mantener para hablar/)).not.toHaveAttribute('aria-current', 'true');
});

test('perfil sin elección: con la App construida y la mente arriba no sale ningún POST /voice/start (ni se llama a nada del micrófono)', async () => {
  h = await openView({ fresh: true });
  await settle();
  await h.page.waitForTimeout(1500);
  expect(h.calls.filter((c) => c.path.startsWith('/voice')).map((c) => c.method + ' ' + c.path)).toEqual([]);
});

test('el valor por defecto es «Siempre activo» (la opción marcada y lo que dice la identidad)', async () => {
  h = await openView({ fresh: true });
  await expect(card().locator('[aria-current="true"]')).toHaveCount(1);
  await expect(card().locator('[aria-current="true"]')).toContainText('Siempre activo');
  // and the icon of the input bar does not say it listens while nothing has been chosen
  await expect(h.page.locator('.bx-line > input')).not.toHaveAttribute('placeholder', /BAXY»/);
});

test('elegir «Siempre activo»: un solo /voice/start, se guarda, y al recargar no hay tarjeta y el modo se aplica solo', async () => {
  h = await openView({ fresh: true });
  await option(/Siempre activo/).click();
  await expect.poll(starts).toBe(1);
  await expect(card()).toHaveCount(0);
  await expect.poll(stored).toBe('always');
  await settle();
  expect(starts()).toBe(1);
  await h.page.reload();
  await h.page.waitForSelector('.bx-statel');
  await expect.poll(starts).toBe(2);
  await expect(card()).toHaveCount(0);
  await expect.poll(stored).toBe('always');
});

test('elegir «Apagado»: ningún /voice/start, se guarda, y al recargar no hay tarjeta', async () => {
  h = await openView({ fresh: true });
  await option(/Apagado/).click();
  await expect(card()).toHaveCount(0);
  await expect.poll(stored).toBe('off');
  await settle();
  expect(starts()).toBe(0);
  await h.page.reload();
  await h.page.waitForSelector('.bx-statel');
  await settle();
  await expect(card()).toHaveCount(0);
  expect(starts()).toBe(0);
});

test('elegir «Mantener para hablar»: ningún /voice/start y se guarda', async () => {
  h = await openView({ fresh: true });
  await option(/Mantener para hablar/).click();
  await expect(card()).toHaveCount(0);
  await expect.poll(stored).toBe('ptt');
  await settle();
  expect(starts()).toBe(0);
});

test('cerrar la tarjeta sin elegir (X o Esc): no se abre el micrófono, no se guarda nada y la tarjeta vuelve al recargar', async () => {
  h = await openView({ fresh: true });
  await card().getByRole('button', { name: 'Cerrar' }).click();
  await expect(card()).toHaveCount(0);
  await settle();
  expect(starts()).toBe(0);
  expect(await stored()).toBeNull();
  await h.page.reload();
  await h.page.waitForSelector('.bx-statel');
  await expect(card()).toBeVisible();
  await h.page.keyboard.press('Escape');
  await expect(card()).toHaveCount(0);
  await settle();
  expect(starts()).toBe(0);
  expect(await stored()).toBeNull();
});

test('el micrófono no se abre al volver del reposo mientras nadie haya elegido', async () => {
  h = await openView({ fresh: true });
  await card().getByRole('button', { name: 'Cerrar' }).click();
  h.emit({ type: 'agent', built: true, ready: true, powered: false });
  await h.page.waitForTimeout(300);
  h.emit({ type: 'agent', built: true, ready: true, powered: true });
  await settle();
  expect(starts()).toBe(0);
});

test('la mente que cae y vuelve no abre el micrófono sin elección', async () => {
  h = await openView({ fresh: true });
  await card().getByRole('button', { name: 'Cerrar' }).click();
  h.emit({ type: 'boot', stt: null, wake: null, tts: null, model: false, startedAt: 1, readyAt: null });
  await h.page.waitForTimeout(300);
  h.emit({ type: 'boot', stt: true, wake: true, tts: true, model: true, startedAt: 1, readyAt: 2 });
  await settle();
  expect(starts()).toBe(0);
});

test('mientras la mente arranca no hay tarjeta ni micrófono; con la mente arriba sale la tarjeta', async () => {
  h = await openView({ fresh: true });
  h.emit({ type: 'boot', stt: null, wake: null, tts: null, model: false, startedAt: 1, readyAt: null });
  await expect(card()).toHaveCount(0);
  await settle();
  expect(starts()).toBe(0);
  h.emit({ type: 'boot', stt: true, wake: true, tts: true, model: true, startedAt: 1, readyAt: 2 });
  await expect(card()).toBeVisible();
  expect(starts()).toBe(0);
});

for (const [mode, wantStarts] of [['always', 1], ['off', 0], ['ptt', 0]] as const) {
  test(`con «${mode}» ya guardado no hay tarjeta y se comporta como hoy (${wantStarts} /voice/start)`, async () => {
    h = await openView({ mic: mode });
    await settle();
    await expect(card()).toHaveCount(0);
    expect(starts()).toBe(wantStarts);
    // the modes were applied once, the way they were before the card existed
    expect(h.calls.filter((c) => c.path === '/voice/stop').length).toBe(mode === 'always' ? 0 : 1);
    await expect.poll(stored).toBe(mode);
  });
}

test('con el teclado: el foco está en la tarjeta, Tab recorre las opciones y Enter elige', async () => {
  h = await openView({ fresh: true });
  const p = h.page;
  await expect(card()).toBeVisible();
  await expect(card()).toBeFocused();
  // the dialog has its own name and the three choices are named buttons in a group
  await expect(card().getByRole('group', { name: 'Modo del micrófono' })).toBeVisible();
  const names: string[] = [];
  for (let i = 0; i < 6; i++) {
    await p.keyboard.press('Tab');
    const inside = await p.evaluate(() => !!document.activeElement?.closest('[role="dialog"]'));
    expect(inside).toBe(true);
    names.push(await p.evaluate(() => (document.activeElement as HTMLElement).innerText.split('\n')[0].toLowerCase()));
  }
  expect(names).toEqual(expect.arrayContaining(['apagado', 'siempre activo', 'mantener para hablar']));
  // Enter on «Apagado» chooses it
  await option(/Apagado/).focus();
  await p.keyboard.press('Enter');
  await expect(card()).toHaveCount(0);
  await expect.poll(stored).toBe('off');
  expect(starts()).toBe(0);
});

test('un Enter con una tarjeta de confirmación esperando no responde la confirmación mientras la tarjeta del micrófono está abierta', async () => {
  h = await openView({ fresh: true, items: [{ who: 'card', id: 'c1', ts: '12:00', kind: 'confirm', title: 'Borrar notas.txt', target: 'Escritorio', expires: Date.now() + 120_000, status: 'pending' }] });
  await expect(card()).toBeVisible();
  await h.page.keyboard.press('Enter');
  await h.page.keyboard.press('Escape');
  await settle();
  expect(h.calls.filter((c) => c.path === '/confirmation/answer')).toEqual([]);
});

test('el texto de la tarjeta en español dice la verdad en una frase', async () => {
  h = await openView({ fresh: true });
  await expect(card()).toContainText('BAXY escucha siempre en este equipo para oír su palabra de activación; el audio no sale de tu PC; puedes cambiarlo cuando quieras con el botón del micrófono o en Ajustes');
  await expect(option(/Apagado/)).toBeVisible();
  await expect(option(/Siempre activo/)).toBeVisible();
  await expect(option(/Siempre activo/)).toContainText('Por defecto');
  await expect(option(/Mantener para hablar/)).toBeVisible();
});

test('el texto de la tarjeta en inglés', async () => {
  h = await openView({ fresh: true });
  h.reply('/settings/general', () => ({ body: { language: 'en', languageInUse: 'en' } }));
  await h.page.reload();
  await expect(h.page.locator('.bx-gear')).toHaveAttribute('aria-label', 'Settings', { timeout: 10_000 });
  const en = h.page.getByRole('dialog', { name: 'Before the microphone opens' });
  await expect(en).toBeVisible();
  await expect(en).toContainText('BAXY always listens on this PC to hear its wake word; the audio never leaves your PC; you can change it whenever you like with the microphone button or in Settings');
  await expect(en.getByRole('button', { name: /Off/ })).toBeVisible();
  await expect(en.getByRole('button', { name: /Always on/ })).toHaveAttribute('aria-current', 'true');
  await expect(en.getByRole('button', { name: /Always on/ })).toContainText('Default');
  await expect(en.getByRole('button', { name: /Push to talk/ })).toBeVisible();
  expect(starts()).toBe(0);
});

test('elegir desde el menú del micrófono o desde Ajustes también cuenta como elegir', async () => {
  h = await openView({ fresh: true });
  await card().getByRole('button', { name: 'Cerrar' }).click();
  await h.page.locator('.bx-caret').click();
  await h.page.locator('.bx-micmenu button', { hasText: 'Apagado' }).click();
  await expect.poll(stored).toBe('off');
  await h.page.reload();
  await h.page.waitForSelector('.bx-statel');
  await settle();
  await expect(card()).toHaveCount(0);
});

test('elegir «Siempre activo» con BAXY en reposo no abre el micrófono: se aplica al despertar (revisión)', async () => {
  h = await openView({ fresh: true });
  h.emit({ type: 'agent', built: true, ready: true, powered: false });
  await h.page.waitForTimeout(300);
  await option(/Siempre activo/).click();
  await expect.poll(stored).toBe('always');
  await settle();
  expect(starts()).toBe(0);
  h.emit({ type: 'agent', built: true, ready: true, powered: true });
  await expect.poll(starts).toBe(1);
});

test('la tarjeta sale por encima de un panel que ya estaba abierto y se puede elegir en ella (revisión)', async () => {
  h = await openView({ fresh: true });
  // the mind is not up when the view loads again (the host's events so far end with it down): no card yet
  h.emit({ type: 'boot', stt: null, wake: null, tts: null, model: false, startedAt: 1, readyAt: null });
  await h.page.reload();
  await h.page.waitForSelector('.bx-statel');
  await expect(card()).toHaveCount(0);
  await h.page.locator('.bx-gear').click();
  await expect(h.page.locator('.settings-panel')).toBeVisible();
  h.emit({ type: 'boot', stt: true, wake: true, tts: true, model: true, startedAt: 1, readyAt: 2 });
  await expect(card()).toBeVisible();
  // a click reaches the card only if nothing covers it
  await option(/Apagado/).click();
  await expect.poll(stored).toBe('off');
  await expect(h.page.locator('.settings-panel')).toBeVisible();
  expect(starts()).toBe(0);
});

test('un modo que el host no tomó no queda elegido: la tarjeta vuelve y se puede elegir otra vez (revisión)', async () => {
  h = await openView({ fresh: true });
  let refuse = true;
  h.reply('/voice/stop', () => (refuse ? { status: 503 } : {}));
  await option(/Apagado/).click();
  await expect(card()).toBeVisible();
  expect(await stored()).toBeNull();
  refuse = false;
  await option(/Apagado/).click();
  await expect(card()).toHaveCount(0);
  await expect.poll(stored).toBe('off');
  expect(starts()).toBe(0);
});
