import { useStatisticsUpdates } from "../../hooks/useStatisticsUpdates";
import { useEffect, useState } from "react";
import type { JSX } from "react";
import { getLidarrOpenArtistUrl } from "../../api/client";
import { getLidarrArtistDetail } from "../../api/client";
import type { LidarrArtistDetailResponse } from "../../api/types";
import { arrTypeLabel } from "../../config/arrSections";
import { lidarrArtistThumbnailUrl } from "../../utils/arrThumbnailUrl";
import { ArrDetailDisclosure } from "./ArrDetailDisclosure";
import { ArrDetailOverview } from "./ArrDetailOverview";
import { LidarrAlbumDetailBody } from "./LidarrAlbumDetailBody";
import { ArrMonitoredBadge } from "./ArrStatusCells";

export function LidarrArtistDetailBody({
  category,
  artistId,
  instanceLabel,
}: {
  category: string;
  artistId: number;
  /** Sidebar label for this Arr instance (shown in the overview). */
  instanceLabel?: string | null;
}): JSX.Element {
  const [payload, setPayload] = useState<LidarrArtistDetailResponse | null>(
    null,
  );
  const [revision, setRevision] = useState(0);
  const [observedAt, setObservedAt] = useState<string | null>(null);
  useStatisticsUpdates(true, () => {
    setRevision((value) => value + 1);
  });
  const [error, setError] = useState<string | null>(null);

  useEffect(() => {
    let cancelled = false;
    void getLidarrArtistDetail(category, artistId).then(
      (data) => {
        if (!cancelled) {
          setPayload(data);
          setError(null);
          setObservedAt(new Date().toLocaleString());
        }
      },
      (e: unknown) => {
        if (!cancelled) {
          setError(e instanceof Error ? e.message : "Failed to load artist");
        }
      },
    );
    return () => {
      cancelled = true;
    };
  }, [category, artistId, revision]);

  if (error && !payload) {
    return (
      <p className="hint" role="alert">
        {error}
      </p>
    );
  }

  if (!payload) {
    return (
      <div className="loading" role="status">
        <span className="spinner" /> Loading artist…
      </div>
    );
  }

  const a = payload.artist;
  const poster =
    artistId > 0 && category
      ? lidarrArtistThumbnailUrl(category, artistId)
      : null;
  const profileName =
    (a?.["qualityProfileName"] as string | null | undefined) ?? null;
  const hintLabel = instanceLabel?.trim();

  const albums = payload.albums ?? [];
  const openUrl =
    artistId > 0 && category
      ? getLidarrOpenArtistUrl(category, artistId)
      : null;

  return (
    <div className="arr-detail-layout">
      {error && (
        <p className="observation-stale" role="status">
          {error} · Showing data from {observedAt}
        </p>
      )}
      <ArrDetailOverview
        poster={poster}
        openUrl={openUrl}
        instanceLabel={hintLabel || arrTypeLabel("lidarr")}
      >
        {hintLabel && (
          <>
            <dt>Instance</dt>
            <dd>{hintLabel}</dd>
          </>
        )}
        {profileName?.trim() && (
          <>
            <dt>Quality profile</dt>
            <dd>{profileName.trim()}</dd>
          </>
        )}
        <dt>Artist</dt>
        <dd>{String(a?.["name"] ?? "—")}</dd>
        <dt>Monitored</dt>
        <dd>
          <ArrMonitoredBadge monitored={Boolean(a?.["monitored"])} />
        </dd>
        <dt>Albums</dt>
        <dd>{Number(a?.["albumCount"] ?? 0).toLocaleString()}</dd>
        <dt>Tracks (total)</dt>
        <dd>{Number(a?.["trackTotalCount"] ?? 0).toLocaleString()}</dd>
      </ArrDetailOverview>

      <section className="arr-detail-collection">
        <h3>Albums</h3>
        {albums.length === 0 ? (
          <p className="hint">
            No albums for this artist in the local catalog.
          </p>
        ) : (
          <div className="arr-detail-collection__items">
            {albums.map((albumEntry, idx) => {
              const alb = albumEntry.album as Record<string, unknown>;
              const albTitle = String(alb?.["title"] ?? "Album");
              const trackCount = Array.isArray(albumEntry.tracks)
                ? albumEntry.tracks.length
                : 0;
              return (
                <ArrDetailDisclosure
                  key={String(alb?.["id"] ?? idx)}
                  title={
                    trackCount > 0
                      ? `${albTitle} (${trackCount} tracks)`
                      : albTitle
                  }
                  defaultOpen={albums.length <= 3}
                >
                  <LidarrAlbumDetailBody
                    entry={albumEntry}
                    category={category}
                  />
                </ArrDetailDisclosure>
              );
            })}
          </div>
        )}
      </section>
    </div>
  );
}
