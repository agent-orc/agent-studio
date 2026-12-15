/** Whether a pull-gate worker has reported inside the server's two-minute heartbeat window. */
export function gateWorkerReporting(lastHeartbeat: string, now = Date.now()): boolean {
  return now - Date.parse(lastHeartbeat) < 120_000;
}
