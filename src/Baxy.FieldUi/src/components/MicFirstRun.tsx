import { Panel } from './Panel';
import { Icon, type IconName } from './Icon';
import { useT, type Words } from '../i18n';
import type { MicMode } from '../types';

/* APPB13 (MICDEF1): the first launch of a profile that never chose a microphone mode. The default stays «Siempre activo»
   (00_IDENTIDAD: listens always, with a local wake word, and can be turned off with a visible switch), but the microphone
   is not opened until the person has seen this card and chosen: closing it without choosing opens nothing and it comes back
   at the next launch (nothing is saved until a mode is chosen). Its panel is the view's own (Panel: a veil, a dialog, Esc,
   Tab kept inside it, the focus given back). */

/** the mode the card marks, and the one a profile with nothing chosen is shown as */
export const DEFAULT_MIC: MicMode = 'always';

const OPTIONS: { id: MicMode; icon: IconName; label: Words; sub: Words }[] = [
  { id: 'off', icon: 'mic-off', label: { es: 'Apagado', en: 'Off' }, sub: { es: 'Solo texto', en: 'Text only' } },
  { id: 'always', icon: 'mic', label: { es: 'Siempre activo', en: 'Always on' }, sub: { es: 'Responde a «BAXY»', en: 'Answers to “BAXY”' } },
  { id: 'ptt', icon: 'wave', label: { es: 'Mantener para hablar', en: 'Push to talk' }, sub: { es: 'O la barra espaciadora', en: 'Or the space bar' } },
];

export function MicFirstRun({ onChoose, onLater }: { onChoose: (m: MicMode) => void; onLater: () => void }) {
  const t = useT();
  return (
    <Panel title={t('Antes de abrir el micrófono', 'Before the microphone opens')} onClose={onLater} width={460}>
      <div className="bx-micfirst">
        <p>{t(
          'BAXY escucha siempre en este equipo para oír su palabra de activación; el audio no sale de tu PC; puedes cambiarlo cuando quieras con el botón del micrófono o en Ajustes.',
          'BAXY always listens on this PC to hear its wake word; the audio never leaves your PC; you can change it whenever you like with the microphone button or in Settings.',
        )}</p>
        <div className="bx-pick" role="group" aria-label={t('Modo del micrófono', 'Microphone mode')}>
          {OPTIONS.map((o) => (
            <button key={o.id} className={'bx-pick-o' + (o.id === DEFAULT_MIC ? ' on' : '')} aria-current={o.id === DEFAULT_MIC ? 'true' : undefined}
              onClick={() => onChoose(o.id)}>
              <span className="t"><Icon name={o.icon} size={14} />{t.w(o.label)}</span>
              <span className="s">{t.w(o.sub)}</span>
              {o.id === DEFAULT_MIC ? <span className="bx-tag on">{t('Por defecto', 'Default')}</span> : null}
            </button>
          ))}
        </div>
      </div>
    </Panel>
  );
}
