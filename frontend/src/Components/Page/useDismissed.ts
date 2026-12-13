import { useCallback, useEffect, useState } from 'react';

const storageKey = 'orchestrarr.bell.cleared';

// How long a cleared notification must be absent from the readings before it is forgotten: a reading that fails for a moment does not bring it back
export const forgottenAfterMs = 10 * 60 * 1000;

// Each cleared id, with when the readings stopped showing it (null while they show it)
type Cleared = Record<string, number | null>;

function read(): Cleared {
  try {
    const value: unknown = JSON.parse(globalThis.localStorage.getItem(storageKey) ?? '{}');
    return value !== null && typeof value === 'object' && !Array.isArray(value)
      ? Object.fromEntries(
          Object.entries(value).filter(
            (entry): entry is [string, number | null] => entry[1] === null || typeof entry[1] === 'number',
          ),
        )
      : {};
  } catch {
    return {};
  }
}

function write(cleared: Cleared) {
  try {
    globalThis.localStorage.setItem(storageKey, JSON.stringify(cleared));
  } catch {
    // A browser that keeps nothing still clears for the time of the page
  }
}

// What a new reading changes: an id shown again after a long absence is forgotten (it is told again), one that just went away is marked absent
function afterReading(cleared: Cleared, current: Set<string>, readAt: number): Cleared {
  const next: Cleared = {};
  for (const [id, absentSince] of Object.entries(cleared)) {
    const longGone = absentSince !== null && readAt - absentSince >= forgottenAfterMs;
    if (current.has(id)) {
      if (!longGone) {
        next[id] = null;
      }
    } else if (!longGone) {
      next[id] = absentSince ?? readAt;
    }
  }
  return next;
}

const same = (a: Cleared, b: Cleared) =>
  Object.keys(a).length === Object.keys(b).length && Object.entries(a).every(([id, since]) => b[id] === since);

// What the maintainer cleared from the bell, kept by this browser (ADR 0090). An id absent from the readings for a while is forgotten, so the same
// thing comes back if it happens again; a new event has a new id and is told.
export default function useDismissed(current: string[], readAt: number | null) {
  const [cleared, setCleared] = useState<Cleared>(read);
  const [lastReading, setLastReading] = useState<number | null>(null);

  // Adjusted while rendering, once for each new reading
  if (readAt !== null && readAt !== lastReading) {
    setLastReading(readAt);
    const next = afterReading(cleared, new Set(current), readAt);
    if (!same(next, cleared)) {
      setCleared(next);
    }
  }

  useEffect(() => write(cleared), [cleared]);

  const clear = useCallback((ids: string[]) => {
    setCleared((before) => ({ ...before, ...Object.fromEntries(ids.map((id) => [id, null])) }));
  }, []);

  return { cleared: new Set(Object.keys(cleared)), clear };
}
