// A small hook for the screens of slice S1.71b: runs a read when the screen opens and again on `reload`, and gives `null` while it runs.
import { useCallback, useEffect, useState } from 'react';

export function useLoaded<T>(load: () => Promise<T>, deps: readonly unknown[]): { value: T | null; reload: () => void } {
  const [value, setValue] = useState<T | null>(null);
  const [tick, setTick] = useState(0);
  const reload = useCallback(() => setTick((n) => n + 1), []);
  useEffect(() => {
    let live = true;
    setValue(null);
    void load().then((v) => {
      if (live) setValue(v);
    });
    return () => {
      live = false;
    };
    // eslint-disable-next-line react-hooks/exhaustive-deps -- the caller names what a new read depends on
  }, [...deps, tick]);
  return { value, reload };
}
