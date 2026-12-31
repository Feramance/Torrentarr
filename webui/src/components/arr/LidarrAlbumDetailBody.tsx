import type { JSX } from "react";
import type { LidarrAlbumEntry, LidarrTrack } from "../../api/types";
import { ArrCustomFormatFields } from "./ArrCustomFormats";
import {
  ArrHasFileBadge,
  ArrMonitoredBadge,
  ArrReasonBadge,
  lidarrReasonLabel,
} from "./ArrStatusCells";

type Albumish = LidarrAlbumEntry & { __instance?: string };

/** Format the verified native track duration, stored in seconds. */
function formatTrackDurationSeconds(seconds: number): string {
  const sec = Math.round(seconds);
  return `${Math.floor(sec / 60)}:${String(sec % 60).padStart(2, "0")}`;
}

export function LidarrAlbumDetailBody({
  entry,
}: {
  entry: Albumish;
  category: string;
}): JSX.Element {
  const album = entry.album as Record<string, unknown>;
  const albumId = album?.["id"] as number | undefined;
  const title = (album?.["title"] as string | undefined) || "—";
  const artist = (album?.["artistName"] as string | undefined) || "—";
  const release = album?.["releaseDate"] as string | undefined;
  const monitored = album?.["monitored"] as boolean | undefined;
  const hasFile = album?.["hasFile"] as boolean | undefined;
  const reason = album?.["reason"] as string | null | undefined;
  const qProf =
    (album?.["qualityProfileName"] as string | null | undefined) ?? "—";
  const tracks: LidarrTrack[] = entry.tracks || [];
  const totals = entry.totals;

  return (
    <div className="arr-detail-layout">
      <dl className="arr-detail-dl">
        <dt>Album</dt>
        <dd>{title}</dd>
        <dt>Artist</dt>
        <dd>{artist}</dd>
        <dt>Release</dt>
        <dd>{release ? new Date(release).toLocaleDateString() : "—"}</dd>
        <dt>Monitored</dt>
        <dd>
          <ArrMonitoredBadge monitored={Boolean(monitored)} />
        </dd>
        <dt>Has file</dt>
        <dd>
          <ArrHasFileBadge hasFile={Boolean(hasFile)} />
        </dd>
        <dt>Quality profile</dt>
        <dd>{qProf}</dd>
        <ArrCustomFormatFields
          hasFile={Boolean(hasFile)}
          score={entry.album.customFormatScore}
          minimum={entry.album.minCustomFormatScore}
          names={entry.album.customFormatNames}
        />
        <dt>Reason</dt>
        <dd>
          <ArrReasonBadge reason={lidarrReasonLabel(reason)} />
        </dd>
        {totals ? (
          <>
            <dt>Track totals</dt>
            <dd>
              {totals.available ?? 0} available / {totals.monitored ?? 0}{" "}
              monitored
            </dd>
          </>
        ) : null}
      </dl>
      {tracks.length > 0 ? (
        <div className="table-wrapper">
          <table className="tracks-table">
            <thead>
              <tr>
                <th>#</th>
                <th>Title</th>
                <th>Duration</th>
                <th>Has File</th>
                <th>Reason</th>
              </tr>
            </thead>
            <tbody>
              {tracks.map((track) => {
                const trackReason =
                  typeof track.reason === "string" && track.reason.trim() !== ""
                    ? track.reason.trim()
                    : reason ?? null;
                return (
                  <tr
                    key={`${albumId ?? "a"}-${track.id ?? track.trackNumber}-${track.title}`}
                    className={
                      track.hasFile ? "track-available" : "track-missing"
                    }
                  >
                    <td data-label="#">{track.trackNumber ?? "—"}</td>
                    <td data-label="Title">{track.title ?? "—"}</td>
                    <td data-label="Duration">
                      {track.duration != null &&
                      Number.isFinite(Number(track.duration))
                        ? formatTrackDurationSeconds(Number(track.duration))
                        : "—"}
                    </td>
                    <td data-label="Has File">
                      <ArrHasFileBadge hasFile={Boolean(track.hasFile)} />
                    </td>
                    <td data-label="Reason">
                      <ArrReasonBadge reason={lidarrReasonLabel(trackReason)} />
                    </td>
                  </tr>
                );
              })}
            </tbody>
          </table>
        </div>
      ) : (
        <p className="hint">No track list in the current response.</p>
      )}
    </div>
  );
}
