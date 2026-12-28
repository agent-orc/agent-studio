/**
 * The fields of the existing APIs the Run pages read (AGT-5023). The full
 * models live with their features (deployments, usage-cockpit, shell); those
 * features sit in the shell's import cycle, so the Run area reads the routes
 * inline with these shapes, as the Work area capacity panel does.
 */

/** `GET /api/deploy/matrix` (`DeployMatrixResponse` in features/deployments). */
export interface RunMatrix {
  readonly projects: readonly RunMatrixRow[];
}

interface RunMatrixRow {
  readonly projectId: string;
  readonly statuses: readonly RunEnvironmentStatus[];
  readonly tenantStatuses: readonly RunEnvironmentStatus[];
  readonly installation?: RunInstallation | null;
}

interface RunEnvironmentStatus {
  readonly environment: { readonly id: string; readonly name: string; readonly order: number; readonly kind: string };
  readonly currentRelease: { readonly version: string; readonly commitSha: string } | null;
  readonly currentDeployment: { readonly state: string; readonly finishedAtUtc: string | null } | null;
  readonly newerRelease: { readonly version: string } | null;
  readonly cardsSinceLastDeploy: readonly string[];
  readonly health: 'healthy' | 'unhealthy' | 'unknown';
  readonly tenant?: string | null;
  readonly instance?: {
    readonly liveSinceUtc: string | null;
    readonly lastRun: { readonly state: string; readonly commitSha: string | null } | null;
  } | null;
}

export interface RunInstallation {
  readonly version: string | null;
  readonly commit: string | null;
  readonly sinceUtc: string | null;
  readonly components: readonly InstalledPart[];
  readonly branch?: string | null;
  readonly tip?: string | null;
  readonly verification?: { readonly state: string; readonly source: string; readonly atUtc: string | null };
}

interface InstalledPart {
  readonly id: string;
  readonly name: string;
  readonly machine: string;
  readonly version: string | null;
  readonly commit: string | null;
  readonly health: string;
  readonly seenAtUtc?: string | null;
}

/** One item of `GET /api/operations/deploy-records` (`DeployRecord` in backend/Features/Deploy/Records). */
export interface RunDeployRecord {
  readonly id: string;
  readonly startedAtUtc: string;
  readonly endedAtUtc: string | null;
  readonly fromCommit?: string | null;
  readonly toCommit: string;
  readonly version: string | null;
  readonly outcome: string | null;
  readonly outageSeconds: number | null;
  readonly steps: readonly RunDeployStep[] | null;
  readonly cardsShipped: readonly string[] | null;
  readonly cardsInRange?: readonly string[] | null;
  readonly cardRangeDetail?: string | null;
  readonly note: string | null;
  readonly responsible?: string | null;
  readonly project?: string | null;
  readonly environmentId?: string | null;
}

export interface RunDeployStep {
  readonly name: string;
  readonly startedAtUtc: string | null;
  readonly endedAtUtc: string | null;
  readonly outcome: string | null;
  readonly note?: string | null;
}

export interface RunDeployRecordPage {
  readonly items: readonly RunDeployRecord[];
  readonly total: number;
  readonly offset: number;
  readonly missingRecordVersion?: string | null;
}

/** `GET /api/v1/operations/structure/execution` (`ExecutionSnapshot` in features/shell). */
export interface RunExecutionSnapshot {
  readonly sampledAt: string | null;
  readonly frames: readonly RunExecutionFrame[];
  readonly currentWorkloads: {
    readonly bindings: readonly {
      readonly lease: { readonly kind: string; readonly cardKey: string; readonly cardReference?: string | null; readonly executorId: string };
    }[] | null;
  } | null;
}

interface RunExecutionLocation {
  readonly hostId: string;
  readonly kind: string | null;
  readonly containerName: string | null;
}

interface RunExecutionFrame {
  readonly at: string;
  readonly hostCpu: readonly {
    readonly location: RunExecutionLocation; readonly wholeHostPercent: number | null; readonly logicalCores: number | null;
  }[];
  readonly roleSlots: readonly {
    readonly location: RunExecutionLocation;
    readonly executorId: string;
    readonly name: string;
    readonly role: string;
    readonly advertised: { readonly slots: number | null };
    readonly occupied: { readonly slots: number | null } | null;
  }[];
}

/** The parts of `GET /api/usage/cockpit` (`UsageCockpitResponse`) the pages show; the shell owns the reader. */
export interface RunUsageSnapshot {
  readonly generatedAt: string;
  readonly clis: readonly {
    readonly cliId: string;
    readonly plan: string | null;
    readonly windows: readonly {
      readonly id: string; readonly label: string; readonly usedPct: number | null;
      readonly resetAtUtc: string | null; readonly resetLabel: string | null;
    }[];
  }[];
  readonly runs: readonly {
    readonly id: string; readonly projectId: string; readonly taskId: string; readonly taskKey: string | null;
    readonly effectiveCli: string; readonly effectiveModel: string; readonly fallbackReason: string | null;
    readonly provisionalCostUsd: number | null;
  }[];
  readonly slots: readonly {
    readonly name: string; readonly occupied: number | null; readonly capacity: number | null;
    readonly availability: { readonly status: string };
  }[];
}

/** `GET /api/operator/capacity`, the queued cards. */
export interface RunCapacity {
  readonly queuedCards?: readonly {
    readonly project: string; readonly cardKey: string; readonly outcome: string; readonly reason: string;
    readonly targetCli: string | null; readonly targetModel: string | null;
  }[];
}

/** `GET /api/operations/studio-version` (`StudioVersionResponse` in backend/Features/Deploy/StudioVersion). */
export interface StudioVersionSnapshot {
  readonly settings: {
    readonly hold: {
      readonly on: boolean; readonly by?: string | null; readonly byName?: string | null;
      readonly atUtc?: string | null; readonly reason?: string | null; readonly offAtUtc?: string | null;
    };
    readonly refused: readonly {
      readonly commit: string; readonly by: string; readonly byName?: string | null; readonly atUtc: string; readonly reason?: string | null;
    }[];
    readonly versionsPerDay: number;
    readonly distanceHours: number;
    readonly quietFrom: string;
    readonly quietUntil: string;
    readonly timeZone: string;
  };
  readonly next: NextStudioVersion | null;
  readonly decision: {
    readonly result: 'may-start' | 'wait' | 'needs-owner';
    readonly reason: string | null;
    readonly earliestUtc: string | null;
    readonly facts: readonly StudioOwnerFact[];
  } | null;
  readonly canWrite: boolean;
}

export interface NextStudioVersion {
  readonly commit: string;
  readonly liveCommit: string;
  readonly version: string | null;
  readonly attempt: string | null;
  readonly ownerFacts: readonly StudioOwnerFact[];
  readonly cards: readonly string[] | null;
  readonly cardsDetail: string | null;
  readonly askedAtUtc: string;
  readonly start: { readonly commit: string; readonly by: string; readonly byName?: string | null; readonly atUtc: string } | null;
}

export interface StudioOwnerFact {
  readonly rule: string;
  readonly subject: string;
  readonly old?: unknown;
  readonly new?: unknown;
}

/** The parts of `GET /api/projects/{project}/deploy/instance` (`InstanceDeployView`) the page reads: the live version and the run reports. */
export interface StudioInstance {
  readonly live: {
    readonly version: string; readonly commitSha: string; readonly liveSinceUtc: string | null; readonly cards: readonly StudioCardText[];
  } | null;
  readonly latestRun: {
    readonly id: string; readonly version: string; readonly targetCommit: string; readonly state: string;
    readonly startedAtUtc: string; readonly finishedAtUtc: string | null; readonly lastReportAtUtc: string;
    readonly fromVersionRoute: boolean; readonly message: string | null;
    readonly steps: readonly {
      readonly name: string; readonly state: string; readonly startedAtUtc: string | null;
      readonly finishedAtUtc: string | null; readonly message: string | null;
    }[];
  } | null;
  /** Cards of develop after the live version, oldest first. */
  readonly notLiveYet: readonly StudioCardText[];
  readonly developCommit?: string | null;
}

interface StudioCardText {
  readonly key: string;
  readonly title: string | null;
  readonly landedCommit?: string | null;
}
