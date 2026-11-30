export interface RunnerEnrollmentRequest {
  id: string;
  comparisonCode: string;
  name: string;
  purpose: 'coding' | 'review' | 'deploy';
  cores: number;
  memoryBytes: number;
  operatingSystem: string;
  projects: readonly string[];
  scopes: readonly string[];
  requestedAt: string;
  expiresAt: string;
}

export const HOST_PURPOSE_LABELS = { coding: 'Coding', review: 'Review', deploy: 'Deploy' } as const;

const memoryFormat = new Intl.NumberFormat('en-US', { maximumFractionDigits: 1 });

export function enrollmentMemory(bytes: number): string {
  return bytes > 0 ? `${memoryFormat.format(bytes / 1024 ** 3)} GiB` : 'Memory unavailable';
}
