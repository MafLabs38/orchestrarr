import { useCallback, useEffect, useState } from 'react';

const storageKey = 'orchestrarr.bell.cleared';

function read(): string[] {
  try {
    const value: unknown = JSON.parse(globalThis.localStorage.getItem(storageKey) ?? '[]');
    return Array.isArray(value) ? value.filter((id): id is string => typeof id === 'string') : [];
  } catch {
    return [];
  }
}

function write(ids: string[]) {
  try {
    globalThis.localStorage.setItem(storageKey, JSON.stringify(ids));
  } catch {
    // A browser that keeps nothing still clears for the time of the page
  }
}

// What the maintainer cleared from the bell, kept by this browser (ADR 0090). An id that no longer holds is forgotten once everything was read, so the
// same thing comes back if it happens again; a new event has a new id and is told.
export default function useDismissed(current: string[], loaded: boolean) {
  const [cleared, setCleared] = useState<string[]>(read);
  const [readKey, setReadKey] = useState<string | null>(null);
  const key = current.join('\n');

  // Adjusted while rendering, once for each new reading: what was cleared and no longer holds is forgotten
  if (loaded && key !== readKey) {
    setReadKey(key);
    const kept = cleared.filter((id) => current.includes(id));
    if (kept.length !== cleared.length) {
      setCleared(kept);
    }
  }

  useEffect(() => write(cleared), [cleared]);

  const clear = useCallback((ids: string[]) => {
    setCleared((before) => [...new Set([...before, ...ids])]);
  }, []);

  return { cleared: new Set(cleared), clear };
}
