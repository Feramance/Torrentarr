import { EmptyState } from "../components/EmptyState";
import { LiveSwitch } from "../components/LiveSwitch";
import {
  LoadingState,
  RefreshButton,
  ViewError,
} from "../components/ViewFeedback";
import {
  useCallback,
  useEffect,
  useId,
  useMemo,
  useRef,
  useState,
  type JSX,
} from "react";
import {
  colourLog,
  datedLogStream,
  logFileLabel,
  logLevel,
  newestAggregate,
  newestStreamLog,
} from "./logPresentation";
import { LazyLog } from "@melloware/react-logviewer";
import {
  getLogDelta,
  getLogDownloadUrl,
  getLogStreamUrl,
  getLogTailJson,
  getLogs,
  searchLogs,
} from "../api/client";
import type { LogSearchMatch, LogTailPayload } from "../api/types";
import { useToast } from "../context/ToastContext";
import { useWebUI } from "../context/WebUIContext";
import { isDarkTheme } from "../utils/theme";
import { useInterval } from "../hooks/useInterval";
import { IconImage } from "../components/IconImage";
import { CopyButton } from "../components/CopyButton";
import type { NavigateTabDetail } from "../utils/navigateTab";
import Select from "react-select";
import { getSelectStyles } from "../config/reactSelectTheme";
import RefreshIcon from "../icons/refresh-arrow.svg";
import DownloadIcon from "../icons/download.svg";

interface LogsViewProps {
  active: boolean;
  relatedLogs?: NavigateTabDetail["relatedLogs"];
}

type LiveTransport = "sse" | "poll";

const DEFAULT_LOG_TAIL_LINES = 2000;
const RING_BUFFER_MAX_LINES = 20_000;
const POLL_INTERVAL_MS = 1800;
const LEVEL_OPTIONS = [
  "ERROR",
  "WARNING",
  "NOTICE",
  "INFO",
  "DEBUG",
  "TRACE",
  "CRITICAL",
  "SUCCESS",
] as const;

function describeError(reason: unknown, context: string): string {
  if (reason instanceof Error && reason.message) {
    return `${context}: ${reason.message}`;
  }
  if (typeof reason === "string" && reason.trim().length) {
    return `${context}: ${reason}`;
  }
  return context;
}

function splitLogLines(content: string): string[] {
  if (!content) {
    return [];
  }
  const lines = content.split("\n");
  if (lines.length > 0 && lines[lines.length - 1] === "") {
    lines.pop();
  }
  return lines;
}

function payloadLines(payload: LogTailPayload): string[] {
  return payload.line_start_bytes
    ? payload.content.split("\n").slice(0, payload.line_start_bytes.length)
    : splitLogLines(payload.content);
}

function olderCursor(payload: LogTailPayload) {
  return payload.older_bytes ?? payload.start_bytes ?? 0;
}

function readMatch(match: LogSearchMatch) {
  return getLogTailJson(match.file, {
    lines: 200,
    aroundLine: match.line,
    ...(match.start_bytes != null &&
      match.end_bytes != null &&
      match.inode != null && {
        match: {
          start: match.start_bytes,
          end: match.end_bytes,
          inode: match.inode,
        },
      }),
  });
}

export function LogsView({ active, relatedLogs }: LogsViewProps): JSX.Element {
  const [pageVisible, setPageVisible] = useState(!document.hidden);
  useEffect(() => {
    const changed = () => setPageVisible(!document.hidden);
    document.addEventListener("visibilitychange", changed);
    return () => document.removeEventListener("visibilitychange", changed);
  }, []);
  const [files, setFiles] = useState<string[]>([]);
  const [selected, setSelected] = useState<string>("");
  const [lines, setLines] = useState<string[]>([]);
  const [follow, setFollow] = useState(true);
  const [liveUpdates, setLiveUpdates] = useState(true);
  const [showMoreMenu, setShowMoreMenu] = useState(false);
  const [transport, setTransport] = useState<LiveTransport>("sse");
  /** When true, use delta polling instead of SSE (after stream failures). */
  const [forcePoll, setForcePoll] = useState(false);
  const [offsetFromEnd, setOffsetFromEnd] = useState(0);
  const [loadingList, setLoadingList] = useState(false);
  const [listError, setListError] = useState("");
  const [contentError, setContentError] = useState("");
  const [searchError, setSearchError] = useState("");
  const [loadingContent, setLoadingContent] = useState(false);
  const [loadingMore, setLoadingMore] = useState(false);
  const [hasMoreAbove, setHasMoreAbove] = useState(true);
  const [levelFilters, setLevelFilters] = useState<Set<string>>(new Set());
  const [searchQuery, setSearchQuery] = useState("");
  const [includeRotated, setIncludeRotated] = useState(true);
  const [searchRequest, setSearchRequest] = useState<{
    file: string;
    query: string;
  }>();
  const levels = useMemo(() => Array.from(levelFilters), [levelFilters]);
  const [searching, setSearching] = useState(false);
  const [searchMatches, setSearchMatches] = useState<LogSearchMatch[]>([]);
  const [searchTruncated, setSearchTruncated] = useState(false);
  const [showSearchPanel, setShowSearchPanel] = useState(false);
  const [dismissedRelated, setDismissedRelated] =
    useState<NavigateTabDetail["relatedLogs"]>();
  const related = relatedLogs !== dismissedRelated ? relatedLogs : undefined;
  const [relatedResult, setRelatedResult] = useState<{
    request: NonNullable<typeof relatedLogs>;
    levels: string[];
    matches?: LogSearchMatch[];
    truncated?: boolean;
    error?: boolean;
  }>();
  const relatedFile = useMemo(
    () =>
      related
        ? newestStreamLog(
            files,
            related.stream,
            related.startedAt?.slice(0, 10).replaceAll("-", ""),
          )
        : undefined,
    [related, files],
  );
  const [pendingScrollLine, setPendingScrollLine] = useState<number | null>(
    null,
  );
  /** Generation of the loaded JSON tail; zero while replacing the window. */
  const [tailReady, setTailReady] = useState(0);

  const listGeneration = useRef(0);
  const followRef = useRef(follow);
  const followStreamRef = useRef<string | null>("all");
  const linesRef = useRef<string[]>([]);
  const headBytesRef = useRef(0);
  const lineStartsRef = useRef<(number | undefined)[]>([]);
  const windowEpoch = useRef(0);
  const polling = useRef(false);
  const nextBytesRef = useRef(0);
  const inodeRef = useRef(0);
  const eventSourceRef = useRef<EventSource | null>(null);
  const sseFailCountRef = useRef(0);
  const selectedRef = useRef(selected);
  const liveUpdatesRef = useRef(liveUpdates);
  const liveGeneration = useRef(0);
  const activeRef = useRef(active);
  const offsetFromEndRef = useRef(offsetFromEnd);
  const forcePollRef = useRef(forcePoll);
  const openStreamRef = useRef<() => void>(() => {});
  const pendingMatchRef = useRef<LogSearchMatch | null>(null);

  const { push } = useToast();
  const { theme } = useWebUI();
  const isDark = isDarkTheme(theme);
  const fileOptions = useMemo(
    () => files.map((file) => ({ value: file, label: logFileLabel(file) })),
    [files],
  );
  const selectStyles = useMemo(() => getSelectStyles(isDark), [isDark]);
  const [lazyLogEpoch, setLazyLogEpoch] = useState(0);
  const loadedSearchLabel = useId();
  const labelLoadedSearch = useCallback(
    (viewer: HTMLDivElement | null) => {
      // The viewer's search options do not expose its input label.
      const input = viewer?.querySelector<HTMLInputElement>(
        ".react-lazylog-searchbar-input",
      );
      if (!input) return;
      input.id = `${loadedSearchLabel}-input`;
      input.setAttribute("aria-labelledby", loadedSearchLabel);
    },
    [loadedSearchLabel],
  );
  const prevActiveRef = useRef(active);

  if (selectedRef.current !== selected) {
    selectedRef.current = selected;
    windowEpoch.current++;
  }

  useEffect(() => {
    followRef.current = follow;
  }, [follow]);

  useEffect(() => {
    liveUpdatesRef.current = liveUpdates;
  }, [liveUpdates]);

  useEffect(() => {
    activeRef.current = active && pageVisible;
  }, [active, pageVisible]);

  useEffect(() => {
    offsetFromEndRef.current = offsetFromEnd;
  }, [offsetFromEnd]);

  useEffect(() => {
    forcePollRef.current = forcePoll;
  }, [forcePoll]);

  useEffect(() => {
    if (active && !prevActiveRef.current) {
      setLazyLogEpoch((prev) => prev + 1);
    }
    prevActiveRef.current = active;
  }, [active]);

  const atTailWindow = offsetFromEnd === 0;
  const liveActive =
    active &&
    pageVisible &&
    liveUpdates &&
    atTailWindow &&
    !!selected &&
    tailReady > 0;

  const closeStream = useCallback(() => {
    if (eventSourceRef.current) {
      eventSourceRef.current.close();
      eventSourceRef.current = null;
    }
  }, []);

  const applyPayload = useCallback(
    (payload: LogTailPayload, mode: "replace" | "append") => {
      nextBytesRef.current = payload.next_bytes;
      inodeRef.current = payload.inode;
      const incoming = payloadLines(payload);
      const starts = payload.line_start_bytes ?? incoming.map(() => undefined);
      if (mode === "replace" || payload.rotated) {
        linesRef.current = incoming.slice(-RING_BUFFER_MAX_LINES);
        lineStartsRef.current = starts.slice(-RING_BUFFER_MAX_LINES);
        headBytesRef.current = olderCursor(payload);
        setLines(linesRef.current);
        setOffsetFromEnd(0);
        setHasMoreAbove(headBytesRef.current > 0);
        return;
      }
      if (incoming.length === 0) return;
      const combined = [...linesRef.current, ...incoming];
      const offsets = [...lineStartsRef.current, ...starts];
      const drop = Math.max(0, combined.length - RING_BUFFER_MAX_LINES);
      if (drop > 0) {
        // Older servers omit byte anchors. Use the original estimate for compatibility only.
        headBytesRef.current =
          offsets[drop] ??
          headBytesRef.current +
            new TextEncoder().encode(combined.slice(0, drop).join("\n") + "\n")
              .length;
        setHasMoreAbove(headBytesRef.current > 0);
      }
      linesRef.current = combined.slice(drop);
      lineStartsRef.current = offsets.slice(drop);
      setLines(linesRef.current);
    },
    [],
  );

  const loadList = useCallback(async (background = false) => {
    const generation = ++listGeneration.current;
    if (!background) setLoadingList(true);
    try {
      const data = await getLogs();
      if (generation !== listGeneration.current) return;
      const list = (data.files ?? []).map((file) =>
        typeof file === "string" ? file : file.name,
      );
      setFiles(list);
      setListError("");
      if (list.length) {
        const aggregate = newestAggregate(list);
        const stream = followStreamRef.current;
        const canFollow =
          liveUpdatesRef.current &&
          activeRef.current &&
          offsetFromEndRef.current === 0 &&
          (!background || followRef.current);
        setSelected((prev) => {
          const latest =
            stream === "all"
              ? aggregate
              : stream
                ? newestStreamLog(list, stream)
                : undefined;
          if (latest && (!prev || canFollow)) return latest;
          if (prev && list.includes(prev)) {
            return prev;
          }
          return (
            latest ??
            aggregate ??
            list.find((file) => file === "All.log") ??
            list[0]
          );
        });
      } else {
        setSelected("");
      }
    } catch (error) {
      if (generation === listGeneration.current)
        setListError(describeError(error, "Failed to refresh log list"));
    } finally {
      if (generation === listGeneration.current) setLoadingList(false);
    }
  }, []);

  useEffect(() => {
    if (!active) return;
    const id = window.setTimeout(() => {
      void loadList();
    }, 0);
    return () => window.clearTimeout(id);
  }, [active, loadList]);

  useEffect(() => {
    if (!active || !relatedFile) return;
    const id = window.setTimeout(() => {
      followStreamRef.current = null;
      setSelected(relatedFile);
    }, 0);
    return () => window.clearTimeout(id);
  }, [active, relatedFile]);

  useEffect(() => {
    if (!active || !related?.runId || !relatedFile) return;
    let current = true;
    const id = window.setTimeout(() => {
      void searchLogs(
        relatedFile,
        "\\| Operation\\[" +
          (related.operation ?? "MaintenanceRun") +
          "\\] \\| CycleId\\[" +
          related.runId +
          "\\](?: \\||$)",
        {
          regex: true,
          caseSensitive: true,
          includeRotated: true,
          includeDates: true,
          context: 2,
          ...(levels.length ? { levels } : {}),
        },
      ).then(
        (result) =>
          current &&
          setRelatedResult({
            request: related,
            levels,
            matches: result.matches,
            truncated: result.truncated,
          }),
        () =>
          current &&
          setRelatedResult({ request: related, levels, error: true }),
      );
    }, 0);
    return () => {
      current = false;
      window.clearTimeout(id);
    };
  }, [active, related, relatedFile, levels]);

  const fetchTail = useCallback(
    async (showLoading: boolean = false) => {
      if (!selected) return;
      const epoch = ++windowEpoch.current;
      closeStream();
      setTailReady(0);
      if (showLoading) setLoadingContent(true);
      setContentError("");
      try {
        const pending = pendingMatchRef.current;
        if (pending && pending.file === selected) {
          pendingMatchRef.current = null;
          const around = await readMatch(pending);
          if (selectedRef.current !== selected || windowEpoch.current !== epoch)
            return;
          applyPayload(around, "replace");
          setOffsetFromEnd(1);
          setFollow(false);
          setHasMoreAbove(olderCursor(around) > 0);
          setPendingScrollLine(
            pending.line -
              (around.start_line ?? Math.max(1, pending.line - 100)) +
              1,
          );
          setTailReady(epoch);
          closeStream();
        } else {
          const payload = await getLogTailJson(selected, {
            lines: DEFAULT_LOG_TAIL_LINES,
            offset: 0,
          });
          if (selectedRef.current !== selected || windowEpoch.current !== epoch)
            return;
          applyPayload(payload, "replace");
          setOffsetFromEnd(0);
          setHasMoreAbove(olderCursor(payload) > 0);
          setPendingScrollLine(null);
          setTailReady(epoch);
        }
      } catch (error) {
        if (selectedRef.current !== selected || windowEpoch.current !== epoch)
          return;
        setTailReady(0);
        setContentError(describeError(error, `Failed to read ${selected}`));
      } finally {
        if (
          showLoading &&
          selectedRef.current === selected &&
          windowEpoch.current === epoch
        )
          setLoadingContent(false);
      }
    },
    [selected, applyPayload, closeStream],
  );

  const loadMoreAbove = useCallback(async () => {
    if (!selected || loadingMore || !hasMoreAbove) return;
    const epoch = ++windowEpoch.current;
    const nextOffset = offsetFromEnd + DEFAULT_LOG_TAIL_LINES;
    closeStream();
    setOffsetFromEnd(nextOffset);
    setLoadingMore(true);
    try {
      const payload = await getLogTailJson(selected, {
        lines: DEFAULT_LOG_TAIL_LINES,
        beforeBytes: headBytesRef.current,
        sinceBytes: nextBytesRef.current,
        inode: inodeRef.current,
      });
      if (selectedRef.current !== selected || windowEpoch.current !== epoch)
        return;
      if (payload.rotated) {
        applyPayload(payload, "replace");
        return;
      }
      const previousHead = headBytesRef.current;
      headBytesRef.current = olderCursor(payload);
      const older = payloadLines(payload);
      setHasMoreAbove(
        headBytesRef.current > 0 && headBytesRef.current < previousHead,
      );
      setPendingScrollLine(null);
      if (older.length > 0) {
        linesRef.current = [...older, ...linesRef.current].slice(
          0,
          RING_BUFFER_MAX_LINES,
        );
        lineStartsRef.current = [
          ...(payload.line_start_bytes ?? older.map(() => undefined)),
          ...lineStartsRef.current,
        ].slice(0, RING_BUFFER_MAX_LINES);
        setLines(linesRef.current);
        setOffsetFromEnd(nextOffset);
        // Pause live while browsing history
        closeStream();
      }
    } catch (error) {
      push(
        describeError(error, `Failed to load older logs for ${selected}`),
        "error",
      );
    } finally {
      setLoadingMore(false);
    }
  }, [
    selected,
    offsetFromEnd,
    loadingMore,
    hasMoreAbove,
    push,
    closeStream,
    applyPayload,
  ]);

  const pollDelta = useCallback(async () => {
    if (!selected || !atTailWindow || polling.current) return;
    polling.current = true;
    const epoch = windowEpoch.current;
    const generation = liveGeneration.current;
    try {
      const payload = await getLogDelta(
        selected,
        nextBytesRef.current,
        inodeRef.current,
        DEFAULT_LOG_TAIL_LINES,
      );
      if (
        selectedRef.current !== selected ||
        windowEpoch.current !== epoch ||
        liveGeneration.current !== generation ||
        !liveUpdatesRef.current ||
        !activeRef.current
      )
        return;
      applyPayload(payload, payload.rotated ? "replace" : "append");
      setTransport("poll");
    } catch {
      // Background delta polls must stay silent — transient failures spam toasts.
    } finally {
      polling.current = false;
    }
  }, [selected, atTailWindow, applyPayload]);

  const openStream = useCallback(() => {
    if (!selected || offsetFromEndRef.current > 0) return;
    closeStream();
    if (forcePollRef.current) {
      setTransport("poll");
      return;
    }
    const fileName = selected;
    const epoch = windowEpoch.current;
    const generation = liveGeneration.current;
    const url = getLogStreamUrl(
      fileName,
      nextBytesRef.current,
      inodeRef.current,
      DEFAULT_LOG_TAIL_LINES,
    );
    const es = new EventSource(url, { withCredentials: true });
    eventSourceRef.current = es;
    setTransport("sse");

    const onPayload = (event: MessageEvent, mode: "append" | "replace") => {
      try {
        const payload = JSON.parse(String(event.data)) as LogTailPayload;
        if (
          eventSourceRef.current !== es ||
          selectedRef.current !== fileName ||
          windowEpoch.current !== epoch
        )
          return;
        applyPayload(payload, mode);
        sseFailCountRef.current = 0;
        setTransport("sse");
      } catch {
        // ignore malformed events
      }
    };

    es.addEventListener("append", (event) => {
      onPayload(event as MessageEvent, "append");
    });
    es.addEventListener("rotated", (event) => {
      onPayload(event as MessageEvent, "replace");
    });
    es.addEventListener("reconnect", (event) => {
      if (
        eventSourceRef.current !== es ||
        selectedRef.current !== fileName ||
        windowEpoch.current !== epoch
      )
        return;
      try {
        const data = JSON.parse(String((event as MessageEvent).data)) as {
          next_bytes?: number;
          inode?: number;
        };
        if (typeof data.next_bytes === "number") {
          nextBytesRef.current = data.next_bytes;
        }
        if (typeof data.inode === "number") {
          inodeRef.current = data.inode;
        }
      } catch {
        // ignore
      }
      closeStream();
      window.setTimeout(() => {
        if (
          selectedRef.current === fileName &&
          windowEpoch.current === epoch &&
          liveGeneration.current === generation &&
          liveUpdatesRef.current &&
          activeRef.current &&
          offsetFromEndRef.current === 0 &&
          !forcePollRef.current
        ) {
          openStreamRef.current();
        }
      }, 250);
    });
    es.onerror = () => {
      if (eventSourceRef.current !== es) return;
      sseFailCountRef.current += 1;
      closeStream();
      if (sseFailCountRef.current >= 2) {
        setForcePoll(true);
        setTransport("poll");
      } else {
        window.setTimeout(() => {
          if (
            selectedRef.current === fileName &&
            windowEpoch.current === epoch &&
            liveGeneration.current === generation &&
            liveUpdatesRef.current &&
            activeRef.current &&
            offsetFromEndRef.current === 0
          ) {
            openStreamRef.current();
          }
        }, 1000);
      }
    };
  }, [selected, closeStream, applyPayload]);

  useEffect(() => {
    openStreamRef.current = openStream;
  }, [openStream]);

  // Load content when file changes (defer setState out of the effect body)
  useEffect(() => {
    if (!selected) return;
    closeStream();
    nextBytesRef.current = 0;
    inodeRef.current = 0;
    sseFailCountRef.current = 0;
    const id = window.setTimeout(() => {
      setForcePoll(false);
      setTailReady(0);
      linesRef.current = [];
      lineStartsRef.current = [];
      setLines([]);
      setSearchMatches([]);
      setSearchError("");
      setSearching(false);
      setSearchRequest((request) =>
        request?.file === selected ? request : undefined,
      );
      setPendingScrollLine(null);
      setOffsetFromEnd(0);
      setHasMoreAbove(true);
      void fetchTail(true);
    }, 0);
    return () => {
      window.clearTimeout(id);
      closeStream();
    };
  }, [selected, fetchTail, closeStream]);

  // Manage live transport (wait for initial tail so since_bytes is correct)
  useEffect(() => {
    if (!liveActive) {
      closeStream();
      return;
    }
    if (forcePoll) {
      return;
    }
    openStream();
    return () => {
      closeStream();
    };
  }, [liveActive, tailReady, forcePoll, openStream, closeStream]);

  useInterval(
    () => {
      void pollDelta();
    },
    liveActive && (transport === "poll" || forcePoll) ? POLL_INTERVAL_MS : null,
  );

  useInterval(
    () => {
      void loadList(true);
    },
    active &&
      pageVisible &&
      liveUpdates &&
      atTailWindow &&
      follow &&
      followStreamRef.current
      ? 15000
      : null,
  );

  const handleRefreshLogs = useCallback(() => {
    setForcePoll(false);
    sseFailCountRef.current = 0;
    void fetchTail(true);
  }, [fetchTail]);

  const handleJumpToLatest = useCallback(() => {
    setFollow(true);
    setPendingScrollLine(null);
    setForcePoll(false);
    sseFailCountRef.current = 0;
    setOffsetFromEnd(0);
    void fetchTail(false);
  }, [fetchTail]);

  const handleScroll = useCallback(
    (args: {
      scrollTop: number;
      scrollHeight: number;
      clientHeight: number;
    }) => {
      const distanceFromBottom =
        args.scrollHeight - args.scrollTop - args.clientHeight;
      if (distanceFromBottom > 80) {
        followRef.current = false;
        if (follow) setFollow(false);
      } else if (distanceFromBottom <= 24) {
        followRef.current = true;
        if (!follow) setFollow(true);
      }
    },
    [follow],
  );

  const toggleLevel = useCallback((level: string) => {
    setLevelFilters((prev) => {
      const next = new Set(prev);
      if (next.has(level)) {
        next.delete(level);
      } else {
        next.add(level);
      }
      return next;
    });
  }, []);

  const { filteredLines, visibleScrollLine } = useMemo(() => {
    let currentLevel: string | undefined;
    let visibleLineCount = 0;
    let target: number | undefined;
    const filteredLines = lines.filter((line, index) => {
      currentLevel = logLevel(line) ?? currentLevel;
      if (levelFilters.size > 0 && !levelFilters.has(currentLevel ?? ""))
        return false;
      visibleLineCount++;
      if (index + 1 === pendingScrollLine) target = visibleLineCount;
      return true;
    });
    return { filteredLines, visibleScrollLine: target };
  }, [lines, levelFilters, pendingScrollLine]);
  const filteredText = filteredLines.join("\n");

  const runServerSearch = useCallback(() => {
    if (!selected || !searchQuery.trim()) return;
    setShowSearchPanel(true);
    setSearchRequest({ file: selected, query: searchQuery.trim() });
  }, [selected, searchQuery]);

  useEffect(() => {
    if (!active || related?.runId || searchRequest?.file !== selected) return;
    let current = true;
    const id = window.setTimeout(async () => {
      setSearching(true);
      setSearchError("");
      setSearchMatches([]);
      setSearchTruncated(false);
      try {
        const result = await searchLogs(selected, searchRequest.query, {
          includeRotated,
          context: 2,
          maxMatches: 200,
          ...(levels.length ? { levels } : {}),
        });
        if (!current) return;
        setSearchMatches(result.matches);
        setSearchTruncated(result.truncated);
      } catch (error) {
        if (current) setSearchError(describeError(error, "Search failed"));
      } finally {
        if (current) setSearching(false);
      }
    }, 0);
    return () => {
      current = false;
      window.clearTimeout(id);
    };
  }, [active, related?.runId, selected, searchRequest, includeRotated, levels]);

  const openSearchMatch = useCallback(
    async (match: LogSearchMatch) => {
      followStreamRef.current = null;
      const epoch = ++windowEpoch.current;
      closeStream();
      setOffsetFromEnd(1);
      try {
        if (match.file !== selected) {
          pendingMatchRef.current = match;
          setSelected(match.file);
          return;
        }
        const payload = await readMatch(match);
        if (selectedRef.current !== selected || windowEpoch.current !== epoch)
          return;
        applyPayload(payload, "replace");
        setOffsetFromEnd(1);
        setFollow(false);
        setHasMoreAbove(olderCursor(payload) > 0);
        setPendingScrollLine(
          match.line -
            (payload.start_line ?? Math.max(1, match.line - 100)) +
            1,
        );
        closeStream();
      } catch (error) {
        push(describeError(error, "Failed to open match"), "error");
      }
    },
    [selected, applyPayload, closeStream, push],
  );

  const viewerText = useMemo(
    () => colourLog(filteredText || " ", isDark),
    [filteredText, isDark],
  );

  const correlation =
    relatedResult?.request === related && relatedResult?.levels === levels
      ? relatedResult
      : undefined;
  const displayedMatches = related?.runId
    ? correlation?.matches ?? []
    : searchMatches;
  return (
    <section className="card logs-view" aria-label="Logs">
      <div className="card-body logs-view__body">
        <div className="logs-toolbar page-toolbar">
          <div className="logs-toolbar__file field">
            <label htmlFor="logs-file-select">Log file</label>
            <Select
              inputId="logs-file-select"
              options={fileOptions}
              value={
                selected
                  ? { value: selected, label: logFileLabel(selected) }
                  : null
              }
              onChange={(option) => {
                if (related) setDismissedRelated(related);
                const next = option?.value || "";
                const stream = datedLogStream(next);
                followStreamRef.current =
                  stream && newestStreamLog(files, stream) === next
                    ? stream
                    : null;
                if (next !== selected) setSelected(next);
              }}
              isDisabled={!files.length}
              styles={selectStyles}
            />
          </div>
          <div className="logs-toolbar__actions">
            <LiveSwitch
              label="Live"
              checked={liveUpdates}
              onChange={(checked) => {
                liveUpdatesRef.current = checked;
                liveGeneration.current++;
                setLiveUpdates(checked);
                if (!checked) closeStream();
                else if (!atTailWindow) handleJumpToLatest();
              }}
            />
            {(!follow || !atTailWindow) && (
              <button
                type="button"
                className="btn ghost"
                onClick={handleJumpToLatest}
              >
                Jump to latest
              </button>
            )}
            <button
              type="button"
              className="btn ghost"
              onClick={() =>
                selected && window.open(getLogDownloadUrl(selected), "_blank")
              }
              disabled={!selected}
            >
              <IconImage src={DownloadIcon} />
              Download
            </button>
            <CopyButton
              text={filteredText}
              label="Copy Logs"
              onCopy={() => push("Logs copied to clipboard", "success")}
            />
            <div className="logs-toolbar__more">
              <button
                type="button"
                className="btn ghost"
                aria-expanded={showMoreMenu}
                aria-haspopup="menu"
                onClick={() => setShowMoreMenu((v) => !v)}
              >
                More
              </button>
              {showMoreMenu ? (
                <div className="logs-toolbar__more-menu" role="menu">
                  <button
                    type="button"
                    className="btn small ghost"
                    role="menuitem"
                    onClick={() => {
                      void loadList();
                      setShowMoreMenu(false);
                    }}
                    disabled={loadingList}
                  >
                    <IconImage src={RefreshIcon} />
                    Reload file list
                  </button>
                </div>
              ) : null}
            </div>
          </div>
          <RefreshButton
            loading={loadingContent}
            disabled={!selected}
            onRefresh={handleRefreshLogs}
          />
        </div>

        <div className="logs-toolbar__meta hint">
          <span title={selected || undefined}>
            {selected ? logFileLabel(selected) : "No file"}
          </span>
          <span>·</span>
          <span>
            {levelFilters.size > 0
              ? `${filteredLines.length.toLocaleString()} of ${lines.length.toLocaleString()} loaded lines`
              : `${lines.length.toLocaleString()} loaded lines`}
          </span>
          {hasMoreAbove && (
            <span>
              · Earlier entries are on disk. Load older entries or download the
              complete file.
            </span>
          )}
          {lines.length >= RING_BUFFER_MAX_LINES && (
            <span>
              · Viewer limited to {RING_BUFFER_MAX_LINES.toLocaleString()}{" "}
              lines; the complete file is retained on disk.
            </span>
          )}
        </div>

        {liveUpdates && !atTailWindow && (
          <p className="hint" role="status">
            Streaming is paused while viewing older lines.
          </p>
        )}
        {listError && (
          <ViewError message={listError} onRetry={() => void loadList()} />
        )}
        {contentError && (
          <ViewError message={contentError} onRetry={handleRefreshLogs} />
        )}
        {searchError && (
          <ViewError
            message={searchError}
            onRetry={() => void runServerSearch()}
          />
        )}
        <div
          className="logs-level-chips"
          role="group"
          aria-label="Log level filters"
        >
          {LEVEL_OPTIONS.map((level) => {
            const activeChip = levelFilters.has(level);
            return (
              <button
                key={level}
                type="button"
                className={`logs-chip ${activeChip ? "logs-chip--active" : ""} logs-chip--${level.toLowerCase()}`}
                onClick={() => toggleLevel(level)}
                aria-pressed={activeChip}
              >
                {level}
              </button>
            );
          })}
          {levelFilters.size > 0 && (
            <button
              type="button"
              className="btn ghost logs-chip-clear"
              onClick={() => setLevelFilters(new Set())}
            >
              Clear filters
            </button>
          )}
        </div>

        {!related?.runId && (
          <div className="logs-search-bar">
            <label className="field toolbar-search">
              Search file
              <input
                type="search"
                placeholder="Search log file on server…"
                title="Server-side search across the selected log file (and rotated files if enabled). Use the viewer's find control to search loaded lines only."
                value={searchQuery}
                onChange={(e) => setSearchQuery(e.target.value)}
                onKeyDown={(e) => {
                  if (e.key === "Enter") {
                    void runServerSearch();
                  }
                }}
                disabled={!selected}
              />
            </label>
            <label className="hint inline logs-toolbar__check">
              <input
                type="checkbox"
                checked={includeRotated}
                onChange={(e) => setIncludeRotated(e.target.checked)}
              />
              <span>Include rotated</span>
            </label>
            <button
              type="button"
              className="btn"
              onClick={() => void runServerSearch()}
              disabled={!selected || !searchQuery.trim() || searching}
            >
              {searching ? "Searching…" : "Search file"}
            </button>
            <button
              type="button"
              className="btn ghost"
              onClick={() => setShowSearchPanel((v) => !v)}
              disabled={searchMatches.length === 0 && !showSearchPanel}
            >
              {showSearchPanel ? "Hide results" : "Show results"}
              {searchMatches.length > 0 ? ` (${searchMatches.length})` : ""}
            </button>
          </div>
        )}

        {related && (
          <div className="actions">
            <span role="status">
              {loadingList
                ? "Loading log streams…"
                : !relatedFile
                  ? "This log stream is unavailable or has expired."
                  : !related.runId
                    ? "Browsing the worker stream"
                    : correlation?.error
                      ? "Related log search failed."
                      : !correlation
                        ? related.operation === "SearchSubmission"
                          ? "Searching for the search decision…"
                          : "Searching for the maintenance run…"
                        : correlation.truncated
                          ? "The search reached its limit. Older records may be unavailable in these results."
                          : displayedMatches.length === 0
                            ? levels.length
                              ? "No retained logs matched this run and the selected levels."
                              : "No retained logs matched this run."
                            : `${related.operation === "SearchSubmission" ? "Search decision" : "Maintenance run"} ${related.runId}`}
            </span>
            <button
              type="button"
              className="btn ghost small"
              onClick={() => setDismissedRelated(related)}
            >
              Return to log browsing
            </button>
          </div>
        )}
        {(related?.runId ? displayedMatches.length > 0 : showSearchPanel) && (
          <div className="logs-search-results">
            {!related && searchTruncated && (
              <div className="hint logs-search-truncated">
                Search was limited. Narrow the search or download the file to
                inspect all entries.
              </div>
            )}
            {displayedMatches.length === 0 ? (
              !searching &&
              !searchError && <EmptyState title="No search results" />
            ) : (
              <>
                <ul className="logs-search-list">
                  {displayedMatches.map((match) => (
                    <li
                      key={`${match.file}:${match.line}:${match.text.slice(0, 40)}`}
                    >
                      <button
                        type="button"
                        className="logs-search-match"
                        onClick={() => void openSearchMatch(match)}
                      >
                        <span
                          className="logs-search-match__meta"
                          title={match.file}
                        >
                          {logFileLabel(match.file)}:{match.line}
                        </span>
                        <code className="logs-search-match__text">
                          {match.text}
                        </code>
                      </button>
                    </li>
                  ))}
                </ul>
              </>
            )}
          </div>
        )}

        <div className="logs-viewer">
          {(loadingContent || loadingList) && !lines.length && (
            <LoadingState>Loading logs…</LoadingState>
          )}
          {filteredLines.length > 0 ? (
            <div
              key={`${lazyLogEpoch}-${selected}`}
              ref={labelLoadedSearch}
              className="logs-viewer__lazy"
            >
              <label
                className="logs-viewer__search-label"
                id={loadedSearchLabel}
                htmlFor={`${loadedSearchLabel}-input`}
              >
                Find in loaded lines
              </label>
              <LazyLog
                text={viewerText}
                follow={atTailWindow && follow}
                enableSearch
                enableSearchNavigation
                internacionalization={{
                  searchBar: { searchPlaceholder: "Search text…" },
                }}
                caseInsensitive
                selectableLines
                extraLines={1}
                scrollToLine={visibleScrollLine}
                onScroll={handleScroll}
              />
            </div>
          ) : (
            !loadingContent &&
            !loadingList &&
            !contentError &&
            !listError && (
              <EmptyState
                title={
                  lines.length > 0
                    ? "No loaded lines match these filters"
                    : selected
                      ? "This log file is empty."
                      : "Select a log file to view."
                }
              />
            )
          )}
          {hasMoreAbove && lines.length > 0 && (
            <div className="logs-viewer__older">
              <button
                type="button"
                className="btn ghost"
                onClick={() => void loadMoreAbove()}
                disabled={loadingMore}
              >
                {loadingMore ? (
                  <>
                    <span className="spinner" />
                    Loading…
                  </>
                ) : (
                  "Load older"
                )}
              </button>
            </div>
          )}
        </div>
      </div>
    </section>
  );
}
