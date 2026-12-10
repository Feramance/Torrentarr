import type { ReactNode } from "react";
import { ArrExternalLink } from "./ArrExternalLink";
import { ArrPosterImage } from "./ArrPosterImage";

export function ArrDetailOverview({
  poster,
  openUrl,
  instanceLabel,
  children,
}: {
  poster: string | null;
  openUrl: string | null;
  instanceLabel: string;
  children: ReactNode;
}) {
  return (
    <div className="arr-detail-overview">
      {poster && (
        <div className="arr-detail-overview__poster">
          <ArrPosterImage src={poster} alt="" />
        </div>
      )}
      <div className="arr-detail-overview__info">
        <dl className="arr-detail-dl">{children}</dl>
        <ArrExternalLink href={openUrl} instanceLabel={instanceLabel} />
      </div>
    </div>
  );
}
