import { firstValueFrom, of, throwError } from 'rxjs';
import { describe, expect, it } from 'vitest';
import type {
  ChatArtifactList, ChatArtifactsService, ChatArtifactVersionList,
} from '../../../../services/chat-artifacts.service';
import {
  ARTIFACT_PANEL_MAX_ARTIFACTS, artifactCommentLabel, artifactVersionNumber, loadChatArtifacts, toChatArtifact,
} from './orchestrator-artifact-workspace.util';

function versions(name: string, numbers: number[]): ChatArtifactVersionList {
  return {
    project: 'Demo', name,
    items: numbers.map(version => ({
      name, version, kind: 'prototype' as const, ownerMember: null, turnId: `turn-${version}`,
      createdAt: `2026-12-2${version}T09:00:00Z`, bytes: 100, sha256: `sha-${version}`, path: `artifacts/${name}/v${version}`,
    })),
  };
}

function list(names: string[]): ChatArtifactList {
  return {
    project: 'Demo', folder: 'artifacts',
    items: names.map(name => ({
      name, kind: 'prototype' as const, latestVersion: 2, versionCount: 2, updatedAt: '2026-12-22T09:00:00Z', ownerMember: null,
    })),
  };
}

describe('orchestrator artifact workspace helpers (AGT-5168)', () => {
  it('maps a stored artifact to the panel, versions oldest first and the owner named', () => {
    const summary = list(['pomodoro']).items[0];
    expect(toChatArtifact(summary, versions('pomodoro', [3, 1]).items)).toEqual({
      id: 'pomodoro', name: 'pomodoro', kind: 'prototype',
      owner: { id: 'orchestrator', name: 'Orchestrator', kind: 'agent' },
      versions: [
        { id: 'v1', label: 'v1', createdAt: '2026-12-21T09:00:00Z' },
        { id: 'v3', label: 'v3', createdAt: '2026-12-23T09:00:00Z' },
      ],
    });
    expect(toChatArtifact({ ...summary, ownerMember: '@designer' }, []).owner)
      .toEqual({ id: '@designer', name: '@designer', handle: 'designer', kind: 'agent' });
  });

  it('reads the version number only from a v<N> id', () => {
    expect(artifactVersionNumber('v12')).toBe(12);
    expect(artifactVersionNumber('v0')).toBeNull();
    expect(artifactVersionNumber('12')).toBeNull();
    expect(artifactVersionNumber('v1/../2')).toBeNull();
  });

  it('names element, data-ref and artifact version in the comment label', () => {
    expect(artifactCommentLabel({ label: 'Start timer', dataRef: 'timer' }, 'pomodoro', 'v1'))
      .toBe('Start timer [timer] in pomodoro/v1');
    expect(artifactCommentLabel({ label: 'timer', dataRef: 'timer' }, 'pomodoro', 'v2')).toBe('timer in pomodoro/v2');
    expect(artifactCommentLabel({ label: 'A long paragraph '.repeat(10) }, 'pomodoro', 'v2'))
      .toMatch(/^A long paragraph .{20,}… in pomodoro\/v2$/);
  });

  it('loads the newest artifacts with their versions and leaves out one whose versions fail', async () => {
    const names = Array.from({ length: ARTIFACT_PANEL_MAX_ARTIFACTS + 2 }, (_, index) => `a${index}`);
    const requested: string[] = [];
    const service = {
      list: () => of(list(names)),
      versions: (_project: string, name: string) => {
        requested.push(name);
        return name === 'a1' ? throwError(() => new Error('gone')) : of(versions(name, [1, 2]));
      },
    } as unknown as ChatArtifactsService;

    const artifacts = await firstValueFrom(loadChatArtifacts(service, 'Demo'));
    expect(requested).toHaveLength(ARTIFACT_PANEL_MAX_ARTIFACTS);
    expect(artifacts.map(item => item.id)).toEqual(names.slice(0, ARTIFACT_PANEL_MAX_ARTIFACTS).filter(name => name !== 'a1'));
  });

  it('answers an empty list without reading versions and fails when the list fails', async () => {
    const empty = { list: () => of(list([])), versions: () => { throw new Error('not expected'); } } as unknown as ChatArtifactsService;
    expect(await firstValueFrom(loadChatArtifacts(empty, 'Demo'))).toEqual([]);
    const failing = { list: () => throwError(() => new Error('503')) } as unknown as ChatArtifactsService;
    await expect(firstValueFrom(loadChatArtifacts(failing, 'Demo'))).rejects.toThrow('503');
  });
});
