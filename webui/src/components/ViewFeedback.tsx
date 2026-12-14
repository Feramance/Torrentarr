export function LoadingState({ children }: { children: string }) {
  return (
    <div className="loading" role="status">
      <span className="spinner" aria-hidden="true" /> {children}
    </div>
  );
}

export function ViewError({
  message,
  staleAt,
  onRetry,
}: {
  message: string;
  staleAt?: string | null;
  onRetry?: () => void;
}) {
  return (
    <div className="view-error" role="alert">
      <span>
        {message}
        {staleAt && <> Showing data from {staleAt}.</>}
      </span>
      {onRetry && (
        <button className="btn ghost" type="button" onClick={onRetry}>
          Retry
        </button>
      )}
    </div>
  );
}

export function RefreshButton({
  loading,
  onRefresh,
  disabled = false,
}: {
  loading: boolean;
  onRefresh: () => void;
  disabled?: boolean;
}) {
  return (
    <button
      className="btn ghost toolbar-refresh"
      type="button"
      onClick={onRefresh}
      disabled={loading || disabled}
    >
      {loading && <span className="spinner" aria-hidden="true" />}
      {loading ? "Refreshing…" : "Refresh"}
    </button>
  );
}
