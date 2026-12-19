import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { DestroyRef, computed, inject, signal, type Signal, type WritableSignal } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { catchError, defer, finalize, forkJoin, map, of, switchMap, throwError, type Observable } from 'rxjs';
import type { ProofCard } from './first-run-checklist.models';

interface NetworkProofScope {
  installationId: string;
  projectId: string;
  runnerId: string;
  repositoryUrl: string;
  integrationRef: string;
  requireDifferentHostFailureDomain: boolean;
}

interface TaskIdentity { taskId: string; taskKey: string; projectId: string }

interface CodingRun {
  runId: string;
  taskId: string;
  runnerId: string | null;
  fence: number | null;
  status: string;
  resultSha: string | null;
  repositoryId: string | null;
  finishedAt: string | null;
}

interface Handoff {
  runId: string;
  envelope: {
    sourceRunAttemptId: string;
    repositoryId: string;
    resultSha: string;
    immutableRemoteRef: string | null;
    artifactManifestDigest: string;
  };
}

interface Integration {
  projectId: string;
  taskId: string;
  sourceRunId: string;
  reviewAttemptId: string;
  repositoryId: string;
  repositoryUrl: string;
  integrationRef: string;
  resultRef: string;
  resultSha: string;
  status: string;
  integratedSha: string | null;
}

interface ReviewAttempt {
  attemptId: string;
  subjectId: string;
  taskId: string;
  executorId: string | null;
  hostId: string | null;
  fence: number;
  status: string;
  outcome: string | null;
}

interface ReviewSubject {
  subjectId: string;
  taskId: string;
  sourceRunId: string;
  repositoryId: string;
  expectedResultSha: string;
  resultRef: string;
  codingHostId: string | null;
}

interface Artifact { runId: string; fence: number }

interface NetworkProofReceipt {
  runId: string;
  fence: number;
  resultSha: string;
  resultRef: string;
  artifactCount: number;
  reviewAttemptId?: string;
  integratedSha?: string;
}

const networkProofKey = (scope: NetworkProofScope): string =>
  JSON.stringify([scope.installationId, scope.projectId, scope.runnerId, scope.repositoryUrl, scope.integrationRef,
    scope.requireDifferentHostFailureDomain]);

async function sampleId(scope: NetworkProofScope): Promise<string> {
  const identity = JSON.stringify([scope.installationId, scope.projectId, scope.runnerId]);
  const digest = await crypto.subtle.digest('SHA-256', new TextEncoder().encode(identity));
  return 'tsk_first_run_' + Array.from(new Uint8Array(digest), byte => byte.toString(16).padStart(2, '0')).join('');
}

function readOptional<T>(http: HttpClient, url: string): Observable<T | null> {
  return http.get<T>(url).pipe(catchError(error => error instanceof HttpErrorResponse && error.status === 404
    ? of(null) : throwError(() => error)));
}

function networkSample(http: HttpClient, scope: NetworkProofScope,
  creation?: SampleDraft): Observable<TaskIdentity | null> {
  return defer(() => sampleId(scope)).pipe(switchMap(id => {
    const tasks = `/api/v1/projects/${encodeURIComponent(scope.projectId)}/tasks`;
    const lookup = readOptional<TaskIdentity>(http, `${tasks}/${id}`).pipe(map(task => {
      if (task && (task.taskId !== id || task.projectId !== scope.projectId))
        throw new Error('Sample card identity mismatch.');
      return task;
    }));
    return lookup.pipe(switchMap(task => task || !creation ? of(task)
      : http.post<TaskIdentity>(tasks, { ...creation, taskId: id, state: '2-ready' }).pipe(
        map(created => {
          if (created.taskId !== id || created.projectId !== scope.projectId) throw new Error('Sample card identity mismatch.');
          return created;
        }),
        // Another request may have created the same card, or the response may have been lost.
        catchError(error => lookup.pipe(switchMap(existing => existing ? of(existing) : throwError(() => error)))),
      )));
  }));
}

const gitSha = (sha: string | null): sha is string => !!sha && /^(?:[a-f0-9]{40}|[a-f0-9]{64})$/i.test(sha);

function readNetworkReceipt(http: HttpClient, scope: NetworkProofScope,
  taskId: string): Observable<NetworkProofReceipt | null> {
  const task = `/api/v1/projects/${encodeURIComponent(scope.projectId)}/tasks/${encodeURIComponent(taskId)}`;
  return http.get<{ run: CodingRun }[]>(`${task}/attempts`).pipe(switchMap(attempts => {
    // The attempt list is oldest first. A retry must earn its own receipt.
    const run = attempts.at(-1)?.run;
    if (!run || run.taskId !== taskId || run.runnerId !== scope.runnerId || !run.fence || run.fence < 1
      || !run.finishedAt || !['done', 'success', 'successfulcompletion'].includes(run.status.toLowerCase())) return of(null);
    const root = `/api/v1/runs/${encodeURIComponent(run.runId)}`;
    const fence = run.fence;
    return readOptional<Handoff>(http, `${root}/result-handoff`).pipe(switchMap(handoff => {
      const result = handoff?.envelope;
      if (!result || handoff.runId !== run.runId || result.sourceRunAttemptId !== run.runId
        || result.repositoryId !== run.repositoryId || !gitSha(run.resultSha)
        || result.resultSha.toLowerCase() !== run.resultSha.toLowerCase()
        || !/^[a-f0-9]{64}$/i.test(result.artifactManifestDigest)
        || result.immutableRemoteRef !== `refs/heads/agent-studio/results/${run.runId}/fence-${fence}/${result.resultSha.toLowerCase()}`)
        return of(null);
      const resultRef = result.immutableRemoteRef;
      return forkJoin({
        artifacts: http.get<Artifact[]>(`${root}/artifacts`),
        integrations: http.get<Integration[]>(`/api/v1/integrations?taskId=${encodeURIComponent(taskId)}`),
      }).pipe(switchMap(({ artifacts, integrations }) => {
        const receipt: NetworkProofReceipt = { runId: run.runId, fence, resultSha: result.resultSha, resultRef,
          artifactCount: artifacts.filter(artifact => artifact.runId === run.runId && artifact.fence === fence).length };
        const command = [...integrations].reverse().find(integration => integration.taskId === taskId
          && integration.projectId === scope.projectId && integration.sourceRunId === run.runId
          && integration.repositoryId === result.repositoryId && integration.repositoryUrl === scope.repositoryUrl
          && integration.integrationRef === scope.integrationRef && integration.resultRef === resultRef
          && integration.resultSha.toLowerCase() === result.resultSha.toLowerCase()
          && integration.reviewAttemptId && integration.status !== 'superseded');
        if (!command) return of(receipt);
        return readOptional<ReviewAttempt>(http, `/api/v1/reviews/attempts/${encodeURIComponent(command.reviewAttemptId)}`).pipe(
          switchMap(attempt => {
            if (!attempt || attempt.attemptId !== command.reviewAttemptId || attempt.taskId !== taskId
              || !attempt.executorId || attempt.executorId === scope.runnerId || !attempt.hostId || attempt.fence < 1
              || !['reported', 'cleaned'].includes(attempt.status) || attempt.outcome !== 'Pass') return of(receipt);
            return readOptional<ReviewSubject>(http, `/api/v1/reviews/subjects/${encodeURIComponent(attempt.subjectId)}`).pipe(
              map(subject => {
                if (!subject || subject.subjectId !== attempt.subjectId || subject.taskId !== taskId
                  || subject.sourceRunId !== run.runId || subject.repositoryId !== result.repositoryId
                  || subject.resultRef !== resultRef || subject.expectedResultSha.toLowerCase() !== result.resultSha.toLowerCase()
                  || (scope.requireDifferentHostFailureDomain
                    && (!subject.codingHostId || subject.codingHostId === attempt.hostId))) return receipt;
                return { ...receipt, reviewAttemptId: attempt.attemptId,
                  integratedSha: command.status === 'integrated' && gitSha(command.integratedSha)
                    ? command.integratedSha : undefined };
              }));
          }));
      }));
    }));
  }));
}

interface NetworkProofRead {
  key: string;
  card: ProofCard | null;
  receipt: NetworkProofReceipt | null;
}

interface SampleDraft { title: string; body: string; cliType: string }

export function createNetworkProof(scope: Signal<NetworkProofScope | null>, proofError: WritableSignal<string | null>) {
  const http = inject(HttpClient);
  const destroyRef = inject(DestroyRef);
  const read = signal<NetworkProofRead | null>(null);
  const creating = signal(false);
  let generation = 0;
  const key = computed(() => {
    const current = scope();
    return current ? networkProofKey(current) : null;
  });
  const currentRead = computed(() => {
    const value = read();
    return value?.key === key() ? value : null;
  });

  function refresh(creation?: SampleDraft): void {
    const target = scope();
    const targetKey = key();
    if (!target || !targetKey || creating()) return;
    if (creation) creating.set(true);
    const request = ++generation;
    const isCurrent = () => request === generation && targetKey === key();
    networkSample(http, target, creation).pipe(
      switchMap(task => {
        if (!isCurrent()) return of(null);
        proofError.set(null);
        const card = task ? { id: task.taskId, taskKey: task.taskKey, projectId: target.projectId,
          installationId: target.installationId } : null;
        const prior = currentRead();
        read.set({ key: targetKey, card, receipt: card && prior?.card?.id === card.id ? prior.receipt : null });
        return card ? readNetworkReceipt(http, target, card.id) : of(null);
      }),
      takeUntilDestroyed(destroyRef),
      finalize(() => {
        if (!creation) return;
        creating.set(false);
        if (!destroyRef.destroyed && !isCurrent()) refresh();
      }),
    ).subscribe({
      next: receipt => {
        const value = currentRead();
        if (isCurrent() && value) read.set({ ...value, receipt });
      },
      error: () => {
        if (!isCurrent()) return;
        const value = currentRead();
        if (value) read.set({ ...value, receipt: null });
        proofError.set(creation && !value?.card
          ? 'The sample card could not be created. Check project routing and try again.'
          : 'The proof card could not be read. Retry after the Task Server reconnects.');
      },
    });
  }

  return { refresh, creating: creating.asReadonly(), card: computed(() => currentRead()?.card ?? null),
    receipt: computed(() => currentRead()?.receipt ?? null) };
}
