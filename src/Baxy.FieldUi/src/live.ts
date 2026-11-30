import { translator, type T } from './i18n';

export interface LivePart { k: 'net' | 'notice' | 'error'; t: string }

/** What the screen reader's live region says now, part by part: the internet banner and the notice shown with it (FIL21:
 *  both are drawn, so both are said), else a failure, else nothing. Each part is its own node in the region, so one that
 *  comes or leaves does not have the other read again. */
export function liveParts(banner: string | null, notice: { b: string; t: string } | null, error: string | null, t: T = translator('es')): LivePart[] {
  const said: LivePart[] = [];
  if (banner) said.push({ k: 'net', t: t('Salió a internet: ', 'Went online: ') + banner });
  if (notice) said.push({ k: 'notice', t: notice.b + ': ' + notice.t });
  return said.length || !error ? said : [{ k: 'error', t: error }];
}

/** The region's whole text (its parts, joined as the view joins them). */
export function liveText(banner: string | null, notice: { b: string; t: string } | null, error: string | null, t: T = translator('es')): string {
  return liveParts(banner, notice, error, t).map((p) => p.t).join(' · ');
}
