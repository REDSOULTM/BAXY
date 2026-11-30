import type { ModelReading } from './causes';

/* VUL1 (2026-11-09): what the window says is left of the model's read never goes up while the person waits. On an RX
   7600 on Vulkan the host's count, taken from the pace measured so far, fell to «2 min» and then rose to 4 and 5 when
   the read slowed down (INFORME_AMD3.md §1): at 4 min of waiting the window promised more than it had at 2. A count
   above the least one already said is not said: the window says the read takes longer than expected, with its
   percentage, until the count is back at or under what was said. The host's count itself is not changed. */

/* ARR2 (P6, 2026-11-21): nor does a phrase stay longer than the time it says. On the GTX 1650's cold start (VIVR1) the
   window said «queda menos de 1 min» at 535 s and kept it until the read ended at 609 s: from 595 s on, that minute had
   passed and the window still promised it. Past the time it says, counted from when it was first said, the window says
   the read takes longer than expected, as it does for a count that rose; a count under it is said again. */

/** what is said for ``seconds`` left, as a rank: 0 for «less than 1 min», else the minutes (causes.readingText). */
const rank = (seconds: number) => (seconds < 60 ? 0 : Math.ceil(seconds / 60));

/** whether the phrase of ``least`` said at ``saidAt`` (ms) already promised an end that is past at ``now``. */
const passed = (least: number | null, saidAt: number | null, now: number) =>
  least != null && saidAt != null && now - saidAt > (least === 0 ? 60 : least * 60) * 1000;

/** The host's reading as the window may say it after ``before``, the one it holds: the same read going on keeps the
    least minutes said so far (``least``); a count above them goes without its minutes and as ``slower``. Another
    read (a different prompt, or one that starts again) keeps nothing of the last. */
export function heldReading(next: ModelReading | null, before: ModelReading | null, now = Date.now()): ModelReading | null {
  if (!next) return null;
  const same = !!before && before.total === next.total && next.done >= before.done;
  const least = same ? before!.least ?? null : null;
  const saidAt = same ? before!.saidAt ?? null : null;
  if (next.seconds_left == null) return { ...next, least, saidAt, slower: false };
  const count = rank(next.seconds_left);
  if (least != null && count > least) return { ...next, seconds_left: null, least, saidAt, slower: true };
  if (least != null && count === least) return readingNow({ ...next, least, saidAt, slower: false }, now);
  return { ...next, least: count, saidAt: now, slower: false };
}

/** The held reading as the window says it at ``now`` (ms): a phrase whose time has passed is not said (ARR2). */
export function readingNow(reading: ModelReading, now: number): ModelReading {
  if (reading.seconds_left == null || !passed(reading.least ?? null, reading.saidAt ?? null, now)) return reading;
  return { ...reading, seconds_left: null, slower: true };
}
