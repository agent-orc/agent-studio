import { copyFeedback } from './copy-feedback.util';

describe('copyFeedback', () => {
  it('returns the icon and the words of each state apart', () => {
    expect(copyFeedback('idle')).toEqual({ icon: 'clipboard-list', text: 'Copy' });
    expect(copyFeedback('copied')).toEqual({ icon: 'check-circle', text: 'Copied' });
    expect(copyFeedback('failed')).toEqual({ icon: 'alert-triangle', text: 'Copy failed' });
  });

  it('uses the idle label and the failure words of the button', () => {
    const idle = { icon: null, text: 'Copy diff' };
    expect(copyFeedback('idle', idle, 'Failed')).toBe(idle);
    expect(copyFeedback('failed', idle, 'Failed').text).toBe('Failed');
  });
});
