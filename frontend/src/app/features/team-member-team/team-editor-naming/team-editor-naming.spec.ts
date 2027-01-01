import { describe, expect, it } from 'vitest';
import { namingLabel, namingStrategyOf, namingStrategyValue, withNamingStrategy, type TeamDefinition } from '../team-editor.model';

const team: TeamDefinition = { schemaVersion: 1, members: [], relations: [], rights: [] };

describe('team naming strategy', () => {
  it('writes no value into the team file for the installation default', () => {
    const chosen = withNamingStrategy(team, 'V3');
    expect(chosen.namingStrategy).toBe('V3');
    const reset = withNamingStrategy(chosen, null);
    expect('namingStrategy' in reset).toBe(false);
    expect(JSON.stringify(reset)).toBe(JSON.stringify(team));
  });

  it('writes V1 to V3 as a string and keeps the theme and list of V4 and V5', () => {
    expect(namingStrategyValue({ kind: 'V2', theme: 'stars' })).toBe('V2');
    expect(namingStrategyValue({ kind: 'V4' })).toEqual({ kind: 'V4', theme: 'stars' });
    expect(namingStrategyValue({ kind: 'V5', names: ['Cypress'], order: 'random' }))
      .toEqual({ kind: 'V5', names: ['Cypress'], order: 'random' });
    expect(namingStrategyValue({ kind: 'V5', names: ['Cypress'], order: 'in-order' })).toEqual({ kind: 'V5', names: ['Cypress'] });
  });

  it('reads both team file forms and labels the installation default', () => {
    expect(namingStrategyOf('V1')).toEqual({ kind: 'V1' });
    expect(namingStrategyOf(undefined)).toBeNull();
    expect(namingLabel({ kind: 'V4', theme: 'rivers' })).toBe('V4 · Theme set (rivers)');
    expect(namingLabel(null)).toBe('V2 · Neutral first names');
  });
});
