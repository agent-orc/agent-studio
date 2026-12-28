import { Injectable } from '@angular/core';
import { readServersBrief, type ServersBrief } from '../models/server-brief';
import { BriefSource } from './brief-source';

/**
 * How busy every server is: `GET /api/operator/servers/brief` (AGT-5591). The
 * pages Servers, Today and Operations share the answer.
 */
@Injectable({ providedIn: 'root' })
export class ServerBriefService extends BriefSource<ServersBrief> {
  constructor() {
    // The machines report every few seconds; the list is a look, not a monitor.
    super({ address: '/api/operator/servers/brief', copy: 'servers', refreshMs: 60_000, parse: readServersBrief });
  }
}
