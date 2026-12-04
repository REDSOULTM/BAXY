import { expect, test } from '@playwright/test';
import { readdirSync, readFileSync, statSync } from 'node:fs';
import { join } from 'node:path';
import { build, type Rollup } from 'vite';
import { ROOT } from './headless';

/* Baxy.App publishes src/Baxy.FieldUi/dist as it is in git (Baxy.App.csproj, Content Include="..\Baxy.FieldUi\dist\**\*"):
   nothing rebuilds it on the way to the product. The 1.5.11 candidate changed SettingsPanel.tsx (two voice switches)
   without running `pnpm build`, and the installed BAXY showed the 1.5.10 settings. So the committed dist must be exactly
   what the view's sources build to today: the same file names (Vite puts a content hash in them) with the same bytes, and
   the public/ files copied unchanged. Built in memory, nothing is written; no browser, no app. */

const DIST = join(ROOT, 'dist');
const PUBLIC = join(ROOT, 'public');

function files(dir: string): string[] {
  return readdirSync(dir, { recursive: true, encoding: 'utf8' })
    .filter((f) => statSync(join(dir, f)).isFile())
    .map((f) => f.split('\\').join('/'))
    .sort();
}

test('the committed dist is what the sources build to', async () => {
  const built = (await build({ root: ROOT, logLevel: 'silent', build: { write: false } })) as Rollup.RollupOutput | Rollup.RollupOutput[];
  const outputs = (Array.isArray(built) ? built : [built]).flatMap((b) => b.output);
  const fromSources = new Map<string, Buffer>(outputs.map((o) => [o.fileName, Buffer.from(o.type === 'chunk' ? o.code : o.source)]));
  const copied = files(PUBLIC);

  const committed = files(DIST);
  expect(committed.filter((f) => !copied.includes(f)), 'rebuild the view: cd src/Baxy.FieldUi; pnpm build').toEqual([...fromSources.keys()].sort());
  for (const [name, bytes] of fromSources) {
    expect(readFileSync(join(DIST, name)).equals(bytes), `dist/${name} differs from the build of the sources`).toBe(true);
  }
  for (const name of copied) {
    expect(readFileSync(join(DIST, name)).equals(readFileSync(join(PUBLIC, name))), `dist/${name} differs from public/${name}`).toBe(true);
  }
});
