/** Project pickup intent as stored in the project settings. */
export type ProjectPickupMode = 'auto' | 'manual' | 'paused';

/** Project settings own pickup intent; local runner status supplies a fallback while settings load. */
export function projectRunnerMode(
  name: string,
  pickupModes: Readonly<Record<string, ProjectPickupMode>>,
  projects: Readonly<Record<string, { mode?: string } | undefined>>,
): string {
  const pickupMode = pickupModes[name];
  if (pickupMode === 'auto') return 'auto-continuous';
  if (pickupMode === 'manual' || pickupMode === 'paused') return pickupMode;
  return projects[name]?.mode ?? 'manual';
}
