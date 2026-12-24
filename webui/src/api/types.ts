export type ArrType = "radarr" | "sonarr" | "lidarr" | string;

export interface WorkerLoopProgress {
  phase: string;
  startedAt: string;
  wakeAt?: string | null;
  lastSuccess?: string | null;
  currentAction?: string | null;
  currentActionAt?: string | null;
  lastAction?: string | null;
  lastActionAt?: string | null;
}

export interface ProcessInfo {
  searchesTriggered?: number | null;
  itemsSearched?: number | null;
  downloadingCount?: number | null;
  seedingCount?: number | null;
  observedAt?: string | null;
  observationError?: string | null;
  pausedLastPass?: number | null;
  resumedLastPass?: number | null;
  handledLastPass?: number | null;
  monitoredCategoryCount?: number | null;
  torrent?: WorkerLoopProgress | null;
  search?: WorkerLoopProgress | null;
  freeSpacePaused?: number;
  restartable?: boolean;
  category: string;
  name: string;
  kind: string;
  pid: number | null;
  alive: boolean;
  rebuilding?: boolean;
  searchSummary?: string;
  searchTimestamp?: string;
  queueCount?: number;
  categoryCount?: number;
  metricType?: string;
  status?: string;
  restartKey?: string;
}

export interface ProcessesResponse {
  processes: ProcessInfo[];
}

export interface SearchDecisionItem {
  id: number;
  type: string;
  seriesId: number | null;
  season: number | null;
  artistId: number | null;
  authorId: number | null;
  reason: string;
  scope: string;
}

export interface SearchDecisionResponse {
  preview: {
    observedAt: string;
    ageSeconds: number;
    candidateCount: number;
    items: SearchDecisionItem[];
    deferred: { item: SearchDecisionItem; reason: string }[];
  } | null;
  history: {
    item: SearchDecisionItem;
    outcome: string;
    cycleId: string;
    observedAt: string;
    completedAt: string | null;
    grabbedAt: string | null;
    noGrabAt?: string | null;
    occurrences: number;
  }[];
}

export interface ArrInfo {
  category: string;
  name: string;
  type: ArrType;
  alive?: boolean;
  configured?: boolean;
  health?:
    | "unconfigured"
    | "unmanaged"
    | "unknown"
    | "stopped"
    | "observed"
    | "unhealthy";
  observedAt?: string | null;
}

export interface ArrListResponse {
  arr: ArrInfo[];
  counts?: {
    radarr?: RadarrCounts;
    sonarr?: {
      available: number;
      monitored: number;
      missing?: number;
    };
    lidarr?: LidarrCounts;
  };
  ready?: boolean;
}

export interface QbitInstance {
  scanIntervalSeconds?: number;
  alive: boolean;
  host: string;
  port: number;
  version: string | null;
  configured?: boolean;
  health?: "disabled" | "unconfigured" | "observed" | "unknown";
  observedAt?: string | null;
}

export interface TorrentDistribution {
  distribution: {
    [category: string]: {
      [instanceName: string]: number;
    };
  };
}

export interface QbitCategorySeedingConfig {
  maxRatio: number;
  maxTime: number;
  removeMode: number;
  downloadLimit: number;
  uploadLimit: number;
}

export interface QbitCategory {
  downloadingCount?: number;
  observedAt?: string | null;
  observationError?: string | null;
  scanIntervalSeconds?: number;
  category: string;
  instance: string;
  managedBy: "qbit" | "arr";
  torrentCount: number;
  seedingCount: number;
  totalSize: number;
  avgRatio: number;
  avgSeedingTime: number;
  seedingConfig: QbitCategorySeedingConfig | null;
}

export interface ClientObservation {
  observedAt: string | null;
  error: string | null;
  scanIntervalSeconds: number;
}

export interface QbitCategoriesResponse {
  observations?: Record<string, ClientObservation>;
  categories: QbitCategory[];
  ready: boolean;
}

export interface LogSearchMatch {
  file: string;
  line: number;
  text: string;
  start_bytes?: number;
  end_bytes?: number;
  inode?: number;
  context_before?: string[];
  context_after?: string[];
}

export interface LogSearchResponse {
  query: string;
  truncated: boolean;
  matches: LogSearchMatch[];
  files_searched: string[];
}

export interface QbitTorrentOverview {
  hash: string;
  name: string;
  category: string;
  tags: string[];
  state: string;
  progress: number;
  priority: number;
  eta: number;
  availability: number;
  size: number;
  totalSize: number;
  downloaded: number;
  uploaded: number;
  amountLeft: number;
  ratio: number;
  dlspeed: number;
  upspeed: number;
  numSeeds: number;
  numLeechs: number;
  numComplete: number;
  numIncomplete: number;
  addedOn: number;
  completionOn: number;
  seedingTime: number;
  timeActive: number;
  lastActivity: number;
  ratioLimit: number;
  seedingTimeLimit: number;
  dlLimit: number;
  upLimit: number;
}

export interface QbitOverviewCategory {
  category: string;
  qbitInstance: string;
  instance?: string;
  managedBy: "qbit" | "arr";
  arrName: string | null;
  torrentCount: number;
  seedingCount: number;
  totalSize: number;
  avgRatio: number;
  avgSeedingTime: number;
  seedingConfig: QbitCategorySeedingConfig | null;
  torrents: QbitTorrentOverview[];
  /** True when the server capped the torrent list for this category. */
  torrentsTruncated?: boolean;
}

export interface QbitActivitySummary {
  instance: string;
  torrentCount: number;
  totalSize: number;
  downloading: number;
  seeding: number;
  stopped: number;
  other: number;
}

export type TransferRange = "1h" | "24h" | "7d";
export interface TransferBucket {
  timestamp: string;
  downloadRate: number | null;
  uploadRate: number | null;
  samples: number;
  expectedSamples: number;
}
export interface TransferHistoryResponse {
  range: TransferRange;
  bucketMinutes: number;
  generatedAt: string;
  series: { instance: string; points: TransferBucket[] }[];
}

export interface QbitOverviewResponse {
  summaries?: QbitActivitySummary[];
  matchingSummaries?: QbitActivitySummary[];
  observations?: Record<string, QbitObservation>;
  instances: string[];
  categories: QbitOverviewCategory[];
  ready: boolean;
}

export interface QbitObservation {
  observedAt: string | null;
  error: string | null;
  scanIntervalSeconds: number;
}

export interface QbitTorrentPage {
  torrents: QbitTorrentOverview[];
  total: number;
  page: number;
  pageSize: number;
  observation: QbitObservation;
}

export type QbitOverviewTorrent = QbitTorrentOverview;

export interface ConfigSchemaField {
  section: string;
  path: string[];
  key: string;
  kind: string;
  label: string;
  default: unknown;
  comments: string | string[];
  required: boolean;
  secure: boolean;
  uiExpose: boolean;
  applyLive: boolean | null;
  requiresRestart: boolean | null;
  options?: string[];
  description?: string;
  placeholder?: string;
  nativeUnit?: "seconds" | "minutes";
  allowNegative?: boolean;
  minimum?: number;
  maximum?: number;
  arrKinds?: string[];
  itemFields?: ConfigSchemaField[];
  ruleOptions?: { id: string; label: string; arrKinds: string[] }[];
}

export interface ConfigSchemaResponse {
  version: number;
  sections: Record<string, ConfigSchemaField[]>;
}

export interface StatusResponse {
  qbitInstances: { [instanceName: string]: QbitInstance }; // Multi-instance info
  arrs: ArrInfo[];
  workerSupervisionSupported?: boolean;
  ready?: boolean;
}

export interface RestartResponse {
  status: string;
  restarted?: string[];
}

export interface LogFileInfo {
  name: string;
  size: number;
  modified: string;
}

export interface LogsListResponse {
  files: LogFileInfo[];
}

export interface RadarrCounts {
  available: number;
  monitored: number;
}

export interface RadarrMovie {
  id?: number;
  title?: string;
  year?: number;
  monitored?: boolean;
  hasFile?: boolean;
  reason?: string | null;
  qualityProfileId?: number | null;
  qualityProfileName?: string | null;
  customFormatScore?: number | null;
  customFormatNames?: string[] | null;
  minCustomFormatScore?: number | null;
  [key: string]: unknown;
}

export interface RadarrMoviesResponse {
  category: string;
  counts: RadarrCounts;
  total: number;
  page: number;
  page_size: number;
  movies: RadarrMovie[];
}

export interface SonarrEpisode {
  id?: number;
  title?: string;
  episodeNumber?: number;
  seasonNumber?: number;
  monitored?: boolean;
  hasFile?: boolean;
  airDateUtc?: string;
  reason?: string | null;
  customFormatScore?: number | null;
  customFormatNames?: string[] | null;
  [key: string]: unknown;
}

export interface SonarrSeason {
  monitored: number;
  available: number;
  missing?: number;
  episodes: SonarrEpisode[];
}

export interface SonarrSeriesEntry {
  series: Record<string, unknown> & {
    qualityProfileId?: number | null;
    minCustomFormatScore?: number | null;
    qualityProfileName?: string | null;
  };
  totals: {
    available: number;
    monitored: number;
    missing?: number;
  };
  seasons: Record<string, SonarrSeason>;
}

export interface SonarrSeriesResponse {
  category: string;
  total: number;
  page: number;
  page_size: number;
  counts: {
    available: number;
    monitored: number;
    missing?: number;
  };
  series: SonarrSeriesEntry[];
}

export interface LidarrCounts {
  available: number;
  monitored: number;
  missing?: number;
}

export interface LidarrTrack {
  reason?: string | null;
  id?: number;
  trackNumber?: number | string;
  title?: string;
  duration?: number;
  hasFile?: boolean;
  trackFileId?: number | null;
  monitored?: boolean;
  albumId?: number;
  albumTitle?: string;
  artistTitle?: string;
  artistId?: number;
}

export interface LidarrAlbum {
  id?: number;
  title?: string;
  artistId?: number;
  artistName?: string;
  releaseDate?: string;
  monitored?: boolean;
  hasFile?: boolean;
  reason?: string | null;
  tracks?: LidarrTrack[];
  trackCount?: number;
  trackFileCount?: number;
  percentOfTracks?: number;
  qualityProfileId?: number | null;
  qualityProfileName?: string | null;
  [key: string]: unknown;
}

export interface LidarrAlbumEntry {
  album: Record<string, unknown> & {
    qualityProfileId?: number | null;
    customFormatScore?: number | null;
    customFormatNames?: string[] | null;
    minCustomFormatScore?: number | null;
    qualityProfileName?: string | null;
  };
  totals: {
    available: number;
    monitored: number;
    missing?: number;
  };
  tracks: LidarrTrack[];
  [key: string]: unknown;
}

export interface LidarrArtistEntry {
  artist: {
    id: number;
    name?: string;
    monitored?: boolean;
    qualityProfileName?: string | null;
    searched?: boolean;
    albumsMonitored?: number;
    albumsAvailable?: number;
    albumsMissing?: number;
    albumCount?: number;
    trackTotalCount?: number;
  };
}

export type LidarrArtistBrowseEntry = LidarrArtistEntry;

export interface LidarrArtistsResponse {
  category: string;
  counts: LidarrCounts;
  counts_tracks?: LidarrCounts;
  album_total?: number;
  total: number;
  page: number;
  page_size: number;
  artists: LidarrArtistEntry[];
}

export interface LidarrArtistDetailResponse {
  category: string;
  counts: LidarrCounts;
  counts_tracks?: LidarrCounts;
  artist: LidarrArtistEntry["artist"];
  albums: LidarrAlbumEntry[];
}

export interface LidarrTracksResponse {
  category: string;
  counts: {
    available: number;
    monitored: number;
    missing: number;
  };
  total: number;
  page: number;
  page_size: number;
  tracks: LidarrTrack[];
}

export interface ReadarrCounts {
  available: number;
  monitored: number;
  missing?: number;
  quality_met?: number;
  requests?: number;
}

export interface ReadarrAuthorEntry {
  author: {
    id: number;
    arrId?: number;
    name?: string;
    monitored?: boolean;
    qualityProfileName?: string | null;
    searched?: boolean;
    bookCount?: number;
    booksMonitored?: number;
    booksAvailable?: number;
    booksMissing?: number;
  };
}

export interface ReadarrAuthorsResponse {
  category: string;
  counts: ReadarrCounts;
  author_total?: number;
  book_total?: number;
  total: number;
  page: number;
  page_size: number;
  authors: ReadarrAuthorEntry[];
}

export interface ReadarrBook {
  id?: number;
  title?: string;
  authorId?: number;
  authorName?: string;
  releaseDate?: string;
  monitored?: boolean;
  hasFile?: boolean;
  reason?: string | null;
  customFormatScore?: number | null;
  customFormatNames?: string[] | null;
  minCustomFormatScore?: number | null;
  qualityProfileName?: string | null;
}

export interface ReadarrAuthorDetailResponse {
  category: string;
  counts: ReadarrCounts;
  author: ReadarrAuthorEntry["author"];
  books: Array<{ book: ReadarrBook }>;
}

export interface ConfigVersionWarning {
  type: "config_version_mismatch";
  message: string;
  currentVersion: string;
}

export interface ConfigResponseWithWarning {
  config: Record<string, unknown>;
  warning: ConfigVersionWarning;
}

// ConfigDocument is always a plain object with string keys
// The warning structure is handled internally by getConfig()
export type ConfigDocument = Record<string, unknown>;

export interface ConfigUpdatePayload {
  changes: Record<string, unknown>;
  renames?: Record<string, string>;
  keepFreeSpaceProtectionOff?: string;
}

export interface UpdateState {
  in_progress: boolean;
  last_result: "success" | "error" | null;
  last_error: string | null;
  completed_at: string | null;
}

export interface MetaResponse {
  update_channel?: "latest" | "stable" | "nightly";
  auto_update_supported?: boolean;
  auto_update_error?: string | null;
  current_version: string;
  is_test_build?: boolean;
  latest_version: string | null;
  update_available: boolean;
  changelog: string | null; // Latest version changelog
  current_version_changelog: string | null; // Current version changelog
  changelog_url: string | null;
  repository_url: string;
  homepage_url: string;
  last_checked: string | null;
  error?: string | null;
  update_state: UpdateState;
  installation_type:
    | "docker"
    | "dotnet"
    | "binary"
    | "git"
    | "source"
    | "unknown";
  binary_download_url: string | null;
  binary_download_name: string | null;
  binary_download_size: number | null;
  binary_download_error: string | null;
  /** When false, login screen is skipped. */
  auth_required?: boolean;
  /** When true, show username/password form on login page. */
  local_auth_enabled?: boolean;
  /** When true, show "Sign in with OIDC" on login page. */
  oidc_enabled?: boolean;
  /** When true, show welcome/setup screen to create username and password before accessing the app. */
  setup_required?: boolean;
  /** Public path prefix when behind a reverse proxy (e.g. /qbitrr). */
  url_base?: string;
}

export interface ConfigRestartRequirement {
  component: string;
  category: string;
  kind: string;
}

export interface ConfigUpdateResponse {
  restartRequirements?: ConfigRestartRequirement[];
  application?: ConfigurationApplicationStatus;
  warning?: string | null;
  status: string;
  configReloaded: boolean;
  reloadType:
    | "live"
    | "none"
    | "frontend"
    | "webui"
    | "single_arr"
    | "multi_arr"
    | "full";
  affectedInstances: string[];
}

export interface TorrentClientInfo {
  id: string;
  QbitInstance: string;
  type: string;
  connected: boolean;
  version: string | null;
  capabilities: Record<string, boolean>;
  managedCategories: string[];
}

export type MaintenanceOperation =
  | "ErrorRecovery"
  | "OrphanScan"
  | "HardlinkAudit"
  | "UnregisteredCleanup"
  | "CategoryReconcile"
  | "AutomaticManagement"
  | "PrivateTagging"
  | "TrackerErrorTagging"
  | "RepairPaused"
  | "RecycleRetention";

export interface MaintenanceAction {
  operation: MaintenanceOperation;
  id: string;
  kind: string;
  clientInstanceId: string;
  torrentHash?: string;
  torrentName?: string;
  path?: string;
  bytes: number;
  reason: string;
  arguments?: Record<string, string>;
  destructive: boolean;
  blockedReason?: string;
  requiredCapabilities: string[];
}

export interface MaintenanceDiagnostic {
  code: string;
  severity: "warning" | "error";
  clientInstanceId: string;
  operations: (MaintenanceOperation | number)[];
  message: string;
  remediation: string;
  affectedFiles: number;
  affectedTorrents: number;
  examples: {
    torrentHash?: string;
    torrentName?: string;
    clientPath?: string;
    localPath?: string;
  }[];
}

export interface MaintenanceOperationResult {
  clientInstanceId: string;
  operation: MaintenanceOperation | number;
  state: "ready" | "partial" | "blocked" | "disabled";
  examined: number;
  excluded: number;
  uninspectable: number;
  actionable: number;
  blockedActions: number;
  reason?: string;
}

export interface MaintenancePlan {
  isDraft?: boolean;
  planId: string;
  expiresAt: string;
  configurationFingerprint: string;
  clientInstanceIds: string[];
  operations: MaintenanceOperation[];
  actions: MaintenanceAction[];
  warnings: string[];
  criticalErrors: string[];
  diagnostics: MaintenanceDiagnostic[];
  operationResults: MaintenanceOperationResult[];
  candidateCount: number;
  blockedCount: number;
  candidateBytes: number;
}

export interface MaintenanceRunSummary {
  skippedReasons?: string[];
  blocked: number;
  pending: number;
  operationResults: MaintenanceOperationResult[];
  diagnostics: MaintenanceDiagnostic[];
  runId: string;
  startedAt: string;
  completedAt?: string;
  trigger: string;
  clientInstanceIds: string[];
  planned: number;
  applied: number;
  skipped: number;
  failed: number;
  bytesMoved: number;
  bytesReclaimed?: number;
  result: string;
  errors: string[];
}

export interface MaintenanceStatus {
  configurationFingerprint?: string;
  cleanup?: {
    clientInstanceId: string;
    automatic: boolean;
    nextRun?: string;
    notices: string[];
  }[];
  inspections?: {
    clientInstanceId: string;
    lastSucceededAt?: string;
    nextAttempt?: string;
    consecutiveFailures: number;
  }[];
  recovery?: {
    clientInstanceId: string;
    torrentHash: string;
    torrentName: string;
    operation: MaintenanceOperation;
    stage: string;
    reason: string;
    attempts: number;
    requiresAttention?: boolean;
    failureSince?: string;
  }[];
  operations?: {
    clientInstanceId: string;
    operation: MaintenanceOperation;
    enabled: boolean;
    executionMode: string;
    schedule: string;
    nextRun?: string;
    authorized: boolean;
  }[];
  protection?: {
    clientInstanceId: string;
    torrentHash: string;
    torrentName: string;
    tracker: string;
    state: string;
    unknownReason?:
      | "invalid-protection-evidence"
      | "tracker-accounting-unconfirmed"
      | "no-tracker-reported"
      | "no-matching-tracker-rule"
      | null;
    reason: string;
    trackerStatus?: number | null;
    trackerMessage?: string | null;
    observedSeedSeconds: number;
    remainingSeedSeconds: number;
    deadline?: string;
    deadlineMissed?: boolean;
    estimatedLocalClearance?: string;
    trackerReviewRequired?: boolean;
    trackerRegistrationRejected?: boolean;
    latestRecoveryStart?: string;
    latestCompletion?: string;
    estimatedCompletion?: string;
    completionRisk?: string;
    deadlineRisk: string;
    recoveryStatus?: string | null;
    recoveryExcluded?: boolean;
    nextTrackerRetry?: string | null;
    expectedTrackerAnnounce?: string | null;
    seedingInProgress?: boolean;
    nativeStopLimitRisk?: boolean;
    storagePauseRisk?: boolean;
    localEstimate: boolean;
  }[];
  running: boolean;
  currentRun?: MaintenanceRunSummary;
  currentRuns?: MaintenanceRunSummary[];
  lastRun?: MaintenanceRunSummary;
  armed: Record<string, boolean>;
  armedOperations: Record<string, MaintenanceOperation[]>;
  nextScheduledRun: Record<string, string | null>;
}

export interface LogTailPayload {
  start_bytes?: number;
  start_inode?: number;
  start_line?: number;
  older_bytes?: number | null;
  line_start_bytes?: number[] | null;
  content: string;
  next_bytes: number;
  size: number;
  inode: number;
  rotated: boolean;
  truncated: boolean;
}

export type ReadarrBookEntry = {
  book: ReadarrBook;
  totals?: { available: number; monitored: number; missing?: number };
};

export interface ConfigurationApplicationStatus {
  acceptedRevision: number;
  state: "applied" | "pending" | "error";
  components: Record<
    string,
    { appliedRevision: number; error?: string | null }
  >;
  error?: string | null;
}

export interface LiveConfigurationEvent {
  application: ConfigurationApplicationStatus;
  webui: {
    host: string;
    port: number;
    urlBase: string;
    behindHttpsProxy: boolean;
    theme: string;
    viewDensity: string;
    liveArr: boolean;
  };
  listener?: {
    savedHost: string;
    savedPort: number;
    proof: string;
    error?: string | null;
  };
}

export interface TorrentAutomationStatus {
  protectionIssues?: {
    clientInstanceId: string;
    code: string;
    subject: string;
    title: string;
    affectedTorrents: number;
  }[];
  trackerIssues?: {
    clientInstanceId: string;
    torrentHash: string;
    torrentName: string;
    reason: string;
    requiresAttention?: boolean;
  }[];
  protection: NonNullable<MaintenanceStatus["protection"]>;
  recovery: NonNullable<MaintenanceStatus["recovery"]>;
  inspections: NonNullable<MaintenanceStatus["inspections"]>;
}

export interface FailureDiagnosis {
  dependency: string;
  operation: string;
  cause: string;
  confidence: string;
  summary: string;
  remediation: string;
  httpStatus?: number | null;
  transportStatus?: string | null;
  retryAt?: string | null;
}

export interface IssueEvidence {
  failure?: FailureDiagnosis | null;
  automaticRecheckEligibleAt?: string | null;
  detail?: string | null;
  removal?: {
    name: string;
    category: string;
    intent: string;
    context?: string | null;
    blockers: { code: string; reason: string; remediation: string }[];
  } | null;
  operations?: string[] | null;
  affectedArrInstances?: string[] | null;
  affectedFiles?: number | null;
  affectedTorrents?: number | null;
  files?:
    | {
        torrentHash: string | null;
        torrentName: string | null;
        clientPath: string | null;
        localPath: string | null;
      }[]
    | null;
}

export interface OperationalRepairProgress {
  state: "checking" | "waiting" | "blocked" | "upstream" | "verified";
  lastAttemptAt?: string | null;
  nextAttemptAt?: string | null;
  verifiedAt?: string | null;
}

export interface OperationalRepairHistoryEntry {
  startedAt: string;
  finishedAt: string;
  outcome: "verified" | "blocked" | "not-verified";
  detail?: string | null;
}

export interface OperationalIssue {
  id: number;
  code: string;
  category: "automation" | "system";
  arrInstance: string;
  clientInstance: string;
  subjectType: string;
  subjectId: string;
  subjectName?: string | null;
  subjectCategory?: string | null;
  relatedLogStream?: string | null;
  repairProgress?: OperationalRepairProgress | null;
  repairHistory?: OperationalRepairHistoryEntry[] | null;
  evidence?: IssueEvidence | null;
  severity: "warning" | "error";
  title: string;
  impact: string;
  remediation: string;
  target: string;
  firstObserved: string;
  lastObserved: string;
  resolvedAt: string | null;
  resolution?: string | null;
  occurrences: number;
}
export interface OperationalIssueGroup extends OperationalIssue {
  affected: number;
  hasWarnings?: boolean;
  hasResolvedItems?: boolean;
  examples: OperationalIssue[];
}
export interface PendingOperationalIssue {
  report: Omit<
    OperationalIssue,
    "id" | "firstObserved" | "lastObserved" | "resolvedAt" | "occurrences"
  >;
  resolved: boolean;
  observedAt: string;
}
export interface IssuesResponse {
  available: boolean;
  total: number | null;
  items: OperationalIssueGroup[];
  page: number;
  pageSize: number;
  pending: PendingOperationalIssue[];
}
export interface IssuesSummary {
  instances?: string[];
  available: boolean;
  activeGroups: number | null;
  counts: {
    category: string;
    severity: string;
    arrInstance: string;
    clientInstance: string;
    code: string;
    affected: number;
  }[];
  pending: PendingOperationalIssue[];
}

export interface FreeSpaceStatistics {
  clientInstanceId: string;
  path: string;
  error: string | null;
  freeBytes: number;
  thresholdBytes: number;
  committedBytes: number | null;
  remainingAllocationBytes: number | null;
  lastCompletedPass: string | null;
  blockedReason: string | null;
}

export interface ArrActivityPoint {
  timestamp: string;
  queueDepth: number | null;
  searchesCompleted: number | null;
  importsConfirmed: number | null;
  queueSamples: number;
  completionSamples: number;
  expectedSamples: number;
}
export interface ArrActivitySeries {
  instance: string;
  type: string;
  points: ArrActivityPoint[];
}
export interface ArrActivityHistory {
  range: TransferRange;
  bucketMinutes: number;
  generatedAt: string;
  series: ArrActivitySeries[];
}

export interface WorkerHistoryEvent {
  logStream?: string;
  runId?: string;
  id: number;
  timestamp: string;
  instance: string;
  loop: string;
  type: string;
  source: "worker" | "observed";
  subjectType: string;
  subjectId: string;
  summary: string;
  outcome: string;
  details: string;
  clientInstance: string;
  commandId: number | null;
  completedAt: string | null;
}

export interface WorkerHistoryResponse {
  entries: WorkerHistoryEvent[];
  workers: string[];
  types: string[];
  nextCursor: number | null;
}
