import { useMemo, type JSX } from "react";
import { getSonarrOpenSeriesUrl } from "../../api/client";
import { arrTypeLabel } from "../../config/arrSections";
import { sonarrSeriesThumbnailUrl } from "../../utils/arrThumbnailUrl";
import { ArrCustomFormatCell } from "./ArrCustomFormats";
import { ArrDetailDisclosure } from "./ArrDetailDisclosure";
import { ArrDetailOverview } from "./ArrDetailOverview";
import {
  ArrHasFileBadge,
  ArrMonitoredBadge,
  ArrReasonBadge,
} from "./ArrStatusCells";

export type SonarrEpisodeRow = {
  __instance: string;
  series: string;
  season: number | string;
  episode: number | string;
  title: string;
  monitored: boolean;
  hasFile: boolean;
  airDate: string;
  customFormatScore?: number | null;
  customFormatNames?: string[] | null;
  reason?: string | null;
};

export type SonarrSeriesGroup = {
  instance: string;
  series: string;
  qualityProfileName?: string | null;
  minCustomFormatScore?: number | null;
  seriesId?: number;
  episodes: SonarrEpisodeRow[];
};

function sortEpisodes(a: SonarrEpisodeRow, b: SonarrEpisodeRow): number {
  const s = String(a.season).localeCompare(String(b.season), undefined, {
    numeric: true,
  });
  if (s !== 0) return s;
  const ea = Number(a.episode);
  const eb = Number(b.episode);
  if (Number.isFinite(ea) && Number.isFinite(eb)) return ea - eb;
  return String(a.episode).localeCompare(String(b.episode), undefined, {
    numeric: true,
  });
}

export function SonarrSeriesGroupDetailBody({
  group,
  category,
}: {
  group: SonarrSeriesGroup;
  category: string;
}): JSX.Element {
  const openUrl =
    group.seriesId != null && category
      ? getSonarrOpenSeriesUrl(category, group.seriesId)
      : null;
  const poster =
    group.seriesId != null && category
      ? sonarrSeriesThumbnailUrl(category, group.seriesId)
      : null;
  const bySeason = useMemo(() => {
    const m = new Map<string, SonarrEpisodeRow[]>();
    for (const e of group.episodes) {
      const sk = String(e.season);
      if (!m.has(sk)) m.set(sk, []);
      m.get(sk)!.push(e);
    }
    for (const arr of m.values()) {
      arr.sort(sortEpisodes);
    }
    return Array.from(m.entries()).sort(([a], [b]) =>
      a.localeCompare(b, undefined, { numeric: true }),
    );
  }, [group.episodes]);

  return (
    <div className="arr-detail-layout">
      <ArrDetailOverview
        poster={poster}
        openUrl={openUrl}
        instanceLabel={group.instance || arrTypeLabel("sonarr")}
      >
        <dt>Instance</dt>
        <dd>{group.instance || "—"}</dd>
        <dt>Quality profile</dt>
        <dd>{group.qualityProfileName?.trim() || "—"}</dd>
        <dt>Minimum custom format score</dt>
        <dd>{group.minCustomFormatScore ?? "—"}</dd>
      </ArrDetailOverview>
      <section className="arr-detail-collection">
        <h3>Seasons</h3>
        {bySeason.length === 0 ? (
          <p className="hint">No episodes in the current selection.</p>
        ) : (
          <div className="arr-detail-collection__items">
            {bySeason.map(([season, eps]) => (
              <ArrDetailDisclosure
                key={season}
                title={`Season ${season} (${eps.length} episodes)`}
                defaultOpen={bySeason.length <= 3}
              >
                <div className="table-wrapper">
                  <table className="responsive-table">
                    <thead>
                      <tr>
                        <th>Ep</th>
                        <th>Title</th>
                        <th>Monitored</th>
                        <th>File</th>
                        <th>Air</th>
                        <th>Custom formats</th>
                        <th>Reason</th>
                      </tr>
                    </thead>
                    <tbody>
                      {eps.map((ep) => (
                        <tr key={`${ep.season}-${ep.episode}-${ep.title}`}>
                          <td data-label="Episode">{ep.episode}</td>
                          <td data-label="Title">{ep.title}</td>
                          <td data-label="Monitored">
                            <ArrMonitoredBadge monitored={ep.monitored} />
                          </td>
                          <td data-label="File">
                            <ArrHasFileBadge hasFile={ep.hasFile} />
                          </td>
                          <td data-label="Air">{ep.airDate || "—"}</td>
                          <td data-label="Custom formats">
                            <ArrCustomFormatCell
                              hasFile={ep.hasFile}
                              score={ep.customFormatScore}
                              names={ep.customFormatNames}
                            />
                          </td>
                          <td data-label="Reason">
                            <ArrReasonBadge reason={ep.reason} />
                          </td>
                        </tr>
                      ))}
                    </tbody>
                  </table>
                </div>
              </ArrDetailDisclosure>
            ))}
          </div>
        )}
      </section>
    </div>
  );
}
