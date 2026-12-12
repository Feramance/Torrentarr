import type { JSX } from "react";
import { getRadarrOpenMovieUrl } from "../../api/client";
import type { RadarrMovie } from "../../api/types";
import { radarrMovieThumbnailUrl } from "../../utils/arrThumbnailUrl";
import { ArrDetailOverview } from "./ArrDetailOverview";
import { ArrCustomFormatFields } from "./ArrCustomFormats";
import {
  ArrHasFileBadge,
  ArrMonitoredBadge,
  ArrReasonBadge,
} from "./ArrStatusCells";

interface RadarrMovieDetailBodyProps {
  movie: RadarrMovie;
  category: string;
  instanceLabel: string;
}

export function RadarrMovieDetailBody({
  movie,
  category,
  instanceLabel,
}: RadarrMovieDetailBodyProps): JSX.Element {
  const id = movie.id;
  const openUrl =
    id != null && category ? getRadarrOpenMovieUrl(category, id) : null;
  const poster =
    id != null && category ? radarrMovieThumbnailUrl(category, id) : null;
  const reason = movie.reason as string | null | undefined;
  return (
    <ArrDetailOverview
      poster={poster}
      openUrl={openUrl}
      instanceLabel={instanceLabel}
    >
      <dt>Year</dt>
      <dd>{movie.year ?? "—"}</dd>
      <dt>Monitored</dt>
      <dd>
        <ArrMonitoredBadge monitored={Boolean(movie.monitored)} />
      </dd>
      <dt>Has file</dt>
      <dd>
        <ArrHasFileBadge hasFile={Boolean(movie.hasFile)} />
      </dd>
      <dt>Quality profile</dt>
      <dd>{movie.qualityProfileName ?? "—"}</dd>
      <ArrCustomFormatFields
        hasFile={Boolean(movie.hasFile)}
        score={movie.customFormatScore}
        minimum={movie.minCustomFormatScore}
        names={movie.customFormatNames}
      />
      <dt>Reason</dt>
      <dd>
        <ArrReasonBadge reason={reason} />
      </dd>
    </ArrDetailOverview>
  );
}
