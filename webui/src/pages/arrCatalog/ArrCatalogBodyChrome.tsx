import type { ReactNode } from "react";
import { LoadingState } from "../../components/ViewFeedback";

export function ArrCatalogBodyChrome({
  summaryLine,
  loading,
  loadingHint,
  hasRows,
  children,
  footer,
}: {
  summaryLine: ReactNode;
  loading: boolean;
  loadingHint: string;
  hasRows: boolean;
  children: ReactNode;
  footer?: ReactNode;
}) {
  return (
    <div className="section-stack animate-fade-in">
      <div className="arr-catalog-summary">{summaryLine}</div>
      <div className="arr-catalog-body" aria-busy={loading}>
        {children}
        {loading && !hasRows && <LoadingState>{loadingHint}</LoadingState>}
      </div>
      {footer}
    </div>
  );
}
