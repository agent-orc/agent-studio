import { DestroyRef, inject, signal, type Signal } from '@angular/core';

/** The width below which the task detail renders its full-width phone primary. */
const TASK_PHONE_QUERY = '(max-width: 599px)';

/**
 * AGT-3830: whether the task detail uses its phone layout, kept current as
 * the viewport changes. The head stacks the acceptance refusal on the phone,
 * and the banner and toast that repeat it elsewhere step back (AGT-5859).
 * Call it in an injection context.
 */
export function taskPhoneLayout(): Signal<boolean> {
  const media = typeof matchMedia === 'function' ? matchMedia(TASK_PHONE_QUERY) : null;
  const phone = signal(media?.matches ?? false);
  if (media) {
    const update = (event: MediaQueryListEvent) => phone.set(event.matches);
    media.addEventListener('change', update);
    inject(DestroyRef).onDestroy(() => media.removeEventListener('change', update));
  }
  return phone.asReadonly();
}
