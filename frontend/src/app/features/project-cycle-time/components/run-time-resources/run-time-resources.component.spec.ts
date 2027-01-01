import { TestBed } from '@angular/core/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { describe, expect, it } from 'vitest';
import type { RunTimeWorkerResources } from '../../models/project-run-time.model';
import { runTimeFixture } from '../cycle-time-run-time/run-time-fixtures';
import { RunTimeResourcesComponent } from './run-time-resources.component';

describe('RunTimeResourcesComponent', () => {
  async function render() {
    await TestBed.configureTestingModule({
      imports: [RunTimeResourcesComponent],
      providers: [provideZonelessChangeDetection()],
    }).compileComponents();
    const fixture = TestBed.createComponent(RunTimeResourcesComponent);
    const root: HTMLElement = fixture.nativeElement;
    const setRows = async (rows: RunTimeWorkerResources[]) => {
      fixture.componentRef.setInput('resources', rows);
      await fixture.whenStable();
    };
    const hosts = () => Array.from(root.querySelectorAll('tbody'));
    const snapshot = runTimeFixture().workerResources!;
    await setRows(snapshot);
    return { hosts, setRows, snapshot };
  }

  it('keeps CPU and peak memory aligned with their own measured counts and units', async () => {
    const { hosts } = await render();
    const [coding, review, unknown] = hosts();
    const cells = (group: HTMLElement, key: string) => Array.from(group.querySelectorAll(
      `[data-resource="${key}"] td`), cell => cell.textContent.trim());
    expect(coding.textContent).toContain('Median CPU quota 300 %');
    expect(cells(coding, 'cpu')).toEqual(['940 / 983', '1,830 s', '6,200 s', '2,400 s']);
    expect(cells(coding, 'memory')).toEqual(['805 / 983', '6.4 GiB', '9.0 GiB', '7.0 GiB']);
    expect(cells(review, 'cpu')).toEqual(['602 / 975', '421 s', '870 s', '495 s']);
    expect(cells(review, 'memory')).toEqual(['601 / 975', '2.0 GiB', '4.0 GiB', '2.5 GiB']);
    expect(cells(unknown, 'cpu')).toEqual(['0 / 25', 'No readings']);
    expect(cells(unknown, 'memory')).toEqual(['0 / 25', 'No readings']);
  });

  it('retains the host and kind across new snapshots, refreshes values and removes obsolete groups', async () => {
    const { hosts, setRows, snapshot } = await render();
    const [coding, review] = hosts();
    const originalCpu = coding.querySelector('[data-resource="cpu"]');
    const changed = {
      ...snapshot[0], cpu: { ...snapshot[0].cpu, p50Seconds: 0.001 }, p50MemoryPeakBytes: 512 * 1024 ** 2,
    };
    await setRows([{ ...snapshot[1] }, changed, { ...snapshot[1], host: changed.host }]);

    expect(hosts()[0]).toBe(review);
    expect(hosts()[1]).toBe(coding);
    expect(hosts()[2]).not.toBe(coding);
    expect(hosts()[1].querySelector('[data-resource="cpu"]')).toBe(originalCpu);
    expect(coding.textContent).toContain('<0.01 s');
    expect(coding.textContent).toContain('512 MiB');
    const cpuOnly = { ...changed, memoryRuns: 0, p50MemoryPeakBytes: null, p90MemoryPeakBytes: null, meanMemoryPeakBytes: null };
    await setRows([cpuOnly]);
    expect(hosts()).toHaveLength(1);
    expect(hosts()[0]).toBe(coding);
    expect(coding.querySelector('[data-resource="memory"]')?.textContent).toContain('No readings');
    expect(coding.querySelector('[data-resource="cpu"]')?.textContent).toContain('<0.01 s');
    await setRows([]);
    expect(hosts()).toHaveLength(0);
  });
});
