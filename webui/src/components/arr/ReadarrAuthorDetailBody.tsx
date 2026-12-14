import { useStatisticsUpdates } from "../../hooks/useStatisticsUpdates";
import { useEffect, useState } from "react";
import type { JSX } from "react";
import { getReadarrOpenAuthorUrl } from "../../api/client";
import { getReadarrAuthorDetail } from "../../api/client";
import type { ReadarrAuthorDetailResponse } from "../../api/types";
import { arrTypeLabel } from "../../config/arrSections";
import { readarrAuthorThumbnailUrl } from "../../utils/arrThumbnailUrl";
import { ArrDetailDisclosure } from "./ArrDetailDisclosure";
import { ArrDetailOverview } from "./ArrDetailOverview";
import { ReadarrBookDetailBody } from "./ReadarrBookDetailBody";
import { ArrMonitoredBadge } from "./ArrStatusCells";

export function ReadarrAuthorDetailBody({
  category,
  authorId,
  instanceLabel,
}: {
  category: string;
  authorId: number;
  /** Sidebar label for this Arr instance (shown in the overview). */
  instanceLabel?: string | null;
}): JSX.Element {
  const [payload, setPayload] = useState<ReadarrAuthorDetailResponse | null>(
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
    void getReadarrAuthorDetail(category, authorId).then(
      (data) => {
        if (!cancelled) {
          setPayload(data);
          setError(null);
          setObservedAt(new Date().toLocaleString());
        }
      },
      (e: unknown) => {
        if (!cancelled) {
          setError(e instanceof Error ? e.message : "Failed to load author");
        }
      },
    );
    return () => {
      cancelled = true;
    };
  }, [category, authorId, revision]);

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
        <span className="spinner" /> Loading author…
      </div>
    );
  }

  const a = payload.author;
  const poster =
    authorId > 0 && category
      ? readarrAuthorThumbnailUrl(category, authorId)
      : null;
  const profileName =
    (a?.["qualityProfileName"] as string | null | undefined) ?? null;
  const hintLabel = instanceLabel?.trim();

  const books = payload.books ?? [];
  const openUrl =
    authorId > 0 && category
      ? getReadarrOpenAuthorUrl(category, authorId)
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
        instanceLabel={hintLabel || arrTypeLabel("readarr")}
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
        <dt>Author</dt>
        <dd>{String(a?.["name"] ?? "—")}</dd>
        <dt>Monitored</dt>
        <dd>
          <ArrMonitoredBadge monitored={Boolean(a?.["monitored"])} />
        </dd>
        <dt>Books</dt>
        <dd>{Number(a?.["bookCount"] ?? 0).toLocaleString()}</dd>
      </ArrDetailOverview>

      <section className="arr-detail-collection">
        <h3>Books</h3>
        {books.length === 0 ? (
          <p className="hint">No books for this author in the local catalog.</p>
        ) : (
          <div className="arr-detail-collection__items">
            {books.map((bookEntry, idx) => {
              const bk = bookEntry.book as Record<string, unknown>;
              const bkTitle = String(bk?.["title"] ?? "Book");
              return (
                <ArrDetailDisclosure
                  key={String(bk?.["id"] ?? idx)}
                  title={bkTitle}
                  defaultOpen={books.length <= 3}
                >
                  <ReadarrBookDetailBody entry={bookEntry} />
                </ArrDetailDisclosure>
              );
            })}
          </div>
        )}
      </section>
    </div>
  );
}
