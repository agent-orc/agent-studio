import { computed, signal } from '@angular/core';

const count = signal(1);

export const doubled = computed(() => count() * 2);

export const withBody = computed(() => {
  return count() * 3;
});

export const missingReturn = computed(() => {
  count();
});

export const missingReturnFunction = computed(function () {
  count();
});

export const innerReturnOnly = computed(() => {
  const inner = () => count();
  inner();
});
