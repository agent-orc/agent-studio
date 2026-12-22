import { HttpClient } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import type { Observable } from 'rxjs';

/** `prototype`, `app` (a work app) or `report`, declared by the artifact's HTML (AGT-5165). */
export type ChatArtifactKind = 'prototype' | 'app' | 'report';

/** One artifact of `GET /api/projects/{project}/artifacts`, newest first. */
export interface ChatArtifactSummary {
  name: string;
  kind: ChatArtifactKind;
  latestVersion: number;
  versionCount: number;
  updatedAt: string;
  /** Team member handle of a member chat; null for the orchestrator. */
  ownerMember: string | null;
}

export interface ChatArtifactList {
  project: string;
  folder: string;
  items: ChatArtifactSummary[];
}

/** One version of `GET /api/projects/{project}/artifacts/{name}/versions`, newest first. */
export interface ChatArtifactVersion {
  name: string;
  version: number;
  kind: ChatArtifactKind;
  ownerMember: string | null;
  turnId: string;
  createdAt: string;
  bytes: number;
  sha256: string;
  /** Folder of the version in the Studio data repository, `.../artifacts/<name>/v<N>`. */
  path: string;
}

export interface ChatArtifactVersionList {
  project: string;
  name: string;
  items: ChatArtifactVersion[];
}

/**
 * Read client for the chat artifacts of a project's Studio data repository
 * (AGT-5165, docs/system/contracts/studio-data-repository.md#chat-artifacts).
 * Artifacts are read-only here; a new version comes only from the chat.
 */
@Injectable({ providedIn: 'root' })
export class ChatArtifactsService {
  private readonly http = inject(HttpClient);

  list(project: string): Observable<ChatArtifactList> {
    return this.http.get<ChatArtifactList>(base(project));
  }

  versions(project: string, name: string): Observable<ChatArtifactVersionList> {
    return this.http.get<ChatArtifactVersionList>(`${base(project)}/${encodeURIComponent(name)}/versions`);
  }

  /** The stored HTML of one version, for the sandboxed frame. */
  html(project: string, name: string, version: number): Observable<string> {
    return this.http.get(`${base(project)}/${encodeURIComponent(name)}/versions/${version}`, { responseType: 'text' });
  }
}

function base(project: string): string {
  return `/api/projects/${encodeURIComponent(project)}/artifacts`;
}
