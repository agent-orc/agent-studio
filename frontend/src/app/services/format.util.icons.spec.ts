import { CLI_TYPES } from '../models/task.model';
import { cliTypeIcon, cliTypeLabel, taskModeIcon, taskModeLabel } from './format.util';

describe('CLI and mode icons', () => {
  it('gives every CLI its own icon beside its name', () => {
    expect(CLI_TYPES.map(cliTypeIcon)).toEqual(expect.arrayContaining(['asterisk', 'code', 'sparkles']));
    expect(new Set(CLI_TYPES.map(cliTypeIcon)).size).toBe(CLI_TYPES.length);
    expect(cliTypeIcon('claude')).toBe('asterisk');
    expect(cliTypeLabel('claude')).toContain('Claude');
  });

  it('gives every mode its own icon beside its name', () => {
    const modes = ['planning', 'research', 'concept', 'coding'] as const;
    expect(modes.map(taskModeIcon)).toEqual(['clipboard-list', 'search', 'file-text', 'code']);
    expect(modes.map(taskModeLabel)).toEqual(['Planning', 'Research', 'Concept', 'Coding']);
  });
});
