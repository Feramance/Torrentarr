import { useCallback, useEffect, useState } from "react";

export type ArrBrowseMode = "list" | "icon";

const defaultMode: ArrBrowseMode = "icon";

function readStored(key: string, legacyKey: string): ArrBrowseMode {
  try {
    const v = localStorage.getItem(legacyKey) ?? localStorage.getItem(key);
    if (v === "list" || v === "icon") return v;
  } catch {
    // ignore
  }
  return defaultMode;
}

/**
 * List = tabular view without browse thumbnails. Icon = tile grid with posters (default).
 */
export function useArrBrowseMode(
  appKey: "radarr" | "sonarr" | "lidarr" | "readarr",
): {
  mode: ArrBrowseMode;
  setMode: (m: ArrBrowseMode) => void;
} {
  const storageKey = `torrentarr.arrBrowseMode.${appKey}`;
  const legacyKey = `qbitrr.arrBrowseMode.${appKey}`;
  const [mode, setModeState] = useState<ArrBrowseMode>(() =>
    readStored(storageKey, legacyKey),
  );

  useEffect(() => {
    try {
      const previous = localStorage.getItem(legacyKey);
      if (previous === null) return;
      localStorage.setItem(
        storageKey,
        previous === "list" || previous === "icon" ? previous : defaultMode,
      );
      localStorage.removeItem(legacyKey);
    } catch {
      // A failed write must leave the previous preference available for retry.
    }
  }, [storageKey, legacyKey]);

  const setMode = useCallback(
    (m: ArrBrowseMode) => {
      setModeState(m);
      try {
        localStorage.setItem(storageKey, m);
        localStorage.removeItem(legacyKey);
      } catch {
        // ignore
      }
    },
    [storageKey, legacyKey],
  );

  return { mode, setMode };
}
