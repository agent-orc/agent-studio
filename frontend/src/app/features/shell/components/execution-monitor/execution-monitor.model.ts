import type { StructureStamp } from '../../../structure/structure.model';

interface Location {
  hostId: string;
  machineId: string;
  kind: string | null;
  machineVirtualization: string | null;
  containerName: string | null;
}

interface HostCpu {
  location: Location;
  wholeHostPercent: number | null;
  logicalCores: number | null;
  sample: StructureStamp;
}

interface ContainerCpu {
  location: Location;
  containerId: string;
  role: string | null;
  cpuCoresUsed: number | null;
  sample: StructureStamp;
}

interface SlotCount {
  slots: number | null;
  sample: StructureStamp;
}

interface RoleSlots {
  location: Location;
  executorId: string;
  instanceId: string;
  name: string;
  role: string;
  advertised: SlotCount;
  occupied: SlotCount | null;
}

interface Lease {
  kind: string;
  attemptId: string;
  cardKey: string;
  cardReference?: string | null;
  projectId: string;
  executorId: string;
  instanceId: string | null;
  acquiredAt: string;
  expiresAt: string;
}

interface Workload {
  lease: Lease;
  location: Location;
  sample: StructureStamp;
}

interface Workloads {
  sample: StructureStamp;
  bindings: Workload[] | null;
  incomplete: boolean;
}

export interface ExecutionSnapshot {
  sampledAt: string | null;
  asOf: string;
  stepSeconds: number;
  windowSeconds: number;
  frames: {
    at: string;
    hostCpu: HostCpu[];
    containerCpu: ContainerCpu[];
    roleSlots: RoleSlots[];
    capacityAvailable: boolean;
    capacityTruncated: boolean;
  }[];
  currentWorkloads: Workloads | null;
}

interface Claim {
  cardReference?: string | null;
  taskKey: string;
  attemptId: string;
  deliveredAt: string;
  executorId: string;
}

interface Refusal {
  executorId: string;
  instanceId: string;
  hostId: string;
  reason: string;
  observedAt: string;
  capabilityKeys: string[];
  steps: { stepId: string; capabilityKey: string }[];
}

interface Coverage {
  capabilityKey: string;
  status: string;
  refusingHosts: number;
}

export interface WaitingWork {
  cardReference?: string | null;
  project: string;
  taskKey: string;
  lane: string;
  laneEntryAt: string | null;
  attemptId: string | null;
  attemptCreatedAt: string | null;
  lastDeliveredClaim: Claim | null;
  cause: string | null;
  unfulfilledDependencyCount: number | null;
  refusals: Refusal[];
  coverage: Coverage[];
}

interface Repair {
  id: string;
  action: string;
  at: string | null;
  summary: string;
  executors: string[];
  outcome: string;
  nextDeliveredClaim: Claim | null;
}

export interface StallEpisode {
  cardReference?: string | null;
  id: string;
  project: string;
  taskKey: string | null;
  attemptId: string | null;
  startedAt: string | null;
  observedAt: string;
  endedAt: string | null;
  cause: string | null;
  state: string | null;
  activeJobs?: number | null;
  repairs: Repair[];
}

interface CardRounds {
  cardReference?: string | null;
  project: string;
  taskKey: string;
  observedAt: string;
  deliveredCount: number | null;
  rounds: { attemptId: string; blockingAspects: string[] }[];
}

export interface QueueEvidence {
  observedAt: string;
  boardAvailable: boolean;
  waitingWork: WaitingWork[];
  stallEpisodes: StallEpisode[];
  waitingWorkTruncated: boolean;
  stallEpisodesTruncated: boolean;
  reviewRounds?: CardRounds[] | null;
  reviewRoundsTruncated?: boolean;
}

export interface Machine {
  id: string;
  location: Location;
  cpu: HostCpu[];
  containers: ContainerCpu[];
  executors: { slots: RoleSlots; work: Workload[] }[];
}

export function executionMachines(snapshot: ExecutionSnapshot | null): Machine[] {
  if (!snapshot) return [];
  const machines = new Map<string, Machine>();
  const containers = new Map<string, Map<string, ContainerCpu>>();
  const roles = new Map<string, RoleSlots>();

  function machine(location: Location): Machine {
    const id = location.machineId;
    let row = machines.get(id);
    if (!row) {
      row = { id, location, cpu: [], containers: [], executors: [] };
      machines.set(id, row);
    }
    return row;
  }

  for (const frame of snapshot.frames) {
    for (const point of frame.hostCpu) machine(point.location).cpu.push(point);
    for (const point of frame.containerCpu) {
      machine(point.location);
      const id = point.location.machineId;
      if (!containers.has(id)) containers.set(id, new Map());
      containers.get(id)!.set(point.containerId, point);
    }
    for (const point of frame.roleSlots) roles.set(point.executorId, point);
  }

  for (const [id, points] of containers) machines.get(id)!.containers = [...points.values()];

  const bindings = snapshot.currentWorkloads?.bindings ?? [];
  for (const slots of roles.values()) {
    const work = bindings
      .filter(row => row.lease.executorId === slots.executorId
        && (row.lease.instanceId === null || row.lease.instanceId === slots.instanceId));
    machine(slots.location).executors.push({ slots, work });
  }
  return [...machines.values()].sort((a, b) => a.id.localeCompare(b.id));
}
