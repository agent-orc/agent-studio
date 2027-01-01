import { HttpErrorResponse } from '@angular/common/http';
import { describe, expect, it } from 'vitest';
import { SaveQueue } from './save-queue';

describe('SaveQueue', () => {
  it('sends the latest choice even when the previous save fails', async () => {
    const sent: string[] = [];
    const queue = new SaveQueue<string>(async value => {
      sent.push(value);
      if (value === 'first') throw new HttpErrorResponse({ status: 502 });
    });
    const done = queue.save('first');
    void queue.save('second');
    void queue.save('latest');
    await done;
    expect(sent).toEqual(['first', 'latest']);
    expect([queue.wanted(), queue.failure()]).toEqual([null, null]);
  });

  it('sends one value at a time and only the newest of the waiting ones', async () => {
    const sent: number[] = [];
    const finish: (() => void)[] = [];
    const queue = new SaveQueue<number>(value => { sent.push(value); return new Promise(resolve => finish.push(resolve)); });
    const done = queue.save(1);
    void queue.save(2);
    void queue.save(3);
    expect(sent).toEqual([1]);
    expect(queue.wanted()).toBe(3);
    finish[0]();
    await Promise.resolve();
    await Promise.resolve();
    expect(sent).toEqual([1, 3]);
    finish[1]();
    await done;
    expect(queue.wanted()).toBeNull();
  });

  it('goes back after a refusal with its sentence, and saves again afterwards', async () => {
    let refuse: unknown = new HttpErrorResponse({ status: 400, error: { errorCode: 'choice-incomplete', error: 'Choose one widget.' } });
    const queue = new SaveQueue<number>(() => refuse ? Promise.reject(refuse) : Promise.resolve());
    await queue.save(1);
    expect([queue.wanted(), queue.failure()]).toEqual([null, 'Choose one widget.']);
    refuse = new HttpErrorResponse({ status: 404 });
    await queue.save(2);
    expect(queue.failure()).toBe('Not available in this version.');
    refuse = new HttpErrorResponse({ status: 502, error: '<html>' });
    await queue.save(2);
    expect(queue.failure()).toBe('The change was not saved. Try again.');
    refuse = null;
    await queue.save(3);
    expect([queue.wanted(), queue.failure()]).toEqual([null, null]);
  });
});
