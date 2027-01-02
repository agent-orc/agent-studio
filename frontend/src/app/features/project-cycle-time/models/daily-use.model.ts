export type DailyPeriod = '30d' | '90d' | '1y' | 'all';

interface DailyMachine {
  id: string;
  name: string;
}

export interface DailyHost {
  hours: number;
  cpuMean: number | null;
  cpuP95: number | null;
  cpuMax: number | null;
  load1: number | null;
  memoryMeanBytes: number | null;
  memoryMaxBytes: number | null;
  slotsMean: number;
  slotsMax: number;
}

export interface DailyValues {
  count: number;
  median: number;
  p90: number;
  max: number;
}

interface DailyRuns {
  kind: 'coding' | 'review';
  total: number;
  measured: number;
  cgroup: number;
  processTree: number;
  cores: DailyValues | null;
  peakBytes: DailyValues | null;
}

export interface DailyUseResponse {
  since: string;
  until: string;
  machines: DailyMachine[];
  days: {
    day: string;
    machine: DailyMachine;
    host: DailyHost | null;
    runs: DailyRuns[];
  }[];
}
