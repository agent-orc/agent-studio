import { StepFailure } from '../../scripts/release/product-scenario/runner.mjs';
import { queuedFixtureJob } from './deploy-job.mjs';

export async function runFixtureRelease(step, ctx, record, site) {
  const readEnvironments = () => ctx.owner.environments(ctx.state.project.name);
  async function deploymentView(kind, artifacts) {
    const view = await readEnvironments();
    const target = view.environments.find(item => item.declaration.kind === kind);
    if (!target) return view;
    const job = queuedFixtureJob(view, target.declaration.id, artifacts);
    if (!job) return view;
    const result = await site.deployJob(job.id);
    if (!result) return view;
    record.note(kind + 'Job', result);
    return readEnvironments();
  }

  if (ctx.state.preview) return step.run(ctx, record, { deploymentView });
  const release = await site.publish('approval-check');
  record.note('separateFixtureRelease', release.version);
  await step.run(ctx, record, { release, deploymentView });
  throw new StepFailure('The manager released a separate fixture artifact. No accepted wish release was observed.');
}
