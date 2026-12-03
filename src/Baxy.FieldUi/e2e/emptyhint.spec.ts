import { expect, test } from '@playwright/test';
import { openView, stopHost, type Host } from './host';

/* VIVO159 (01-12, the installed 1.5.9 on the notebook): with the microphone «Al pulsar», a new conversation said
   «Escribe o di «BAXY»», though in that mode saying «BAXY» does nothing; the box under it said «Escribe o mantén espacio».
   The empty conversation says what the box says for the mode the person chose. Against the stand-in host (host.ts). */

test.use({ actionTimeout: 10_000 });

let h: Host;
test.afterEach(async () => { await h?.close(); });
test.afterAll(async () => { await stopHost(); });

const empty = () => h.page.locator('.bx-c4-empty');

test('al pulsar: la conversación nueva dice que se mantenga espacio, no que se diga «BAXY»', async () => {
  h = await openView({ mic: 'ptt' });
  await expect(empty()).toHaveText('Conversación nueva. Escribe o mantén espacio.');
});

test('micrófono apagado: la conversación nueva sólo invita a escribir', async () => {
  h = await openView({ mic: 'off' });
  await expect(empty()).toHaveText('Conversación nueva. Escribe a BAXY.');
});

test('siempre, con la palabra de activación escuchando: la conversación nueva invita a decir «BAXY»', async () => {
  h = await openView({ mic: 'always' });
  h.emit({ type: 'voice', available: true, mode: 'wake', speaking: false, no_wake: false });
  await expect(empty()).toHaveText('Conversación nueva. Escribe o di «BAXY».');
});

test('siempre, sin palabra de activación: no invita a decir «BAXY», como la caja', async () => {
  h = await openView({ mic: 'always' });
  h.emit({ type: 'voice', available: true, mode: 'off', speaking: false, no_wake: true, wake_problem: 'wake_missing' });
  await expect(empty()).toHaveText('Conversación nueva. Escribe a BAXY.');
  await expect(h.page.locator('input[aria-label="Escribe a BAXY"]')).toHaveAttribute('placeholder', 'Escribe a BAXY');
});
