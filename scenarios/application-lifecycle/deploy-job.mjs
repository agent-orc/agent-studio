import assert from 'node:assert/strict';

export const deployHostId = 'scenario-host';

export function queuedFixtureJob(view, environmentId, artifacts, { isStop = false, isRollback = false } = {}) {
  return view.jobs.findLast(job => job.status === 'queued' && job.hostId === deployHostId
    && job.environmentId === environmentId && artifacts.includes(job.artifact)
    && job.kind === 'standard' && job.template === 'static' && !job.runbookName && !job.tenant
    && Boolean(job.isStop) === isStop && Boolean(job.isRollback) === isRollback);
}

export async function deployFixtureJob(request, apply, jobId) {
  assert.ok(jobId, 'A fixture deployment job ID is required');
  const job = await request('/api/deploy/jobs/claim', { hostId: deployHostId, jobId });
  if (!job) return null;
  const route = '/api/deploy/jobs/' + encodeURIComponent(job.project) + '/' + encodeURIComponent(job.id);
  const report = (healthy, evidence) => request(route + '/report', { leaseToken: job.leaseToken, healthy, evidence });
  let status;
  try {
    assert.equal(job.id, jobId, 'Studio claimed a different deployment job');
    status = await apply(job, route);
  } catch (error) {
    await report(false, 'deploy-step-failed');
    throw error;
  }
  const healthy = job.isStop ? status === 404 : status >= 200 && status < 300;
  await report(healthy, healthy ? 'health-ok' : 'health-http-failed');
  return { job: job.id, environment: job.environmentId, artifact: job.artifact, healthStatus: status };
}
