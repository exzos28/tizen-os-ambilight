// Runtime APIs that build.target can't lower, for Tizen 5.5 (Chromium 69). Imported first.
// Preact schedules every re-render with queueMicrotask (Chromium 71+): without it only the
// first render works and the remote does nothing (#37).

if (typeof queueMicrotask !== 'function') {
  const resolved = Promise.resolve();
  window.queueMicrotask = (cb: VoidFunction) => {
    resolved.then(cb).catch((e) => setTimeout(() => { throw e; }));
  };
}

// Chromium 76+: Outputs blinks all controllers at once.
if (typeof Promise.allSettled !== 'function') {
  Promise.allSettled = (<T>(values: Iterable<T | PromiseLike<T>>) =>
    Promise.all(Array.from(values, (v) => Promise.resolve(v).then(
      (value) => ({ status: 'fulfilled' as const, value }),
      (reason: unknown) => ({ status: 'rejected' as const, reason }),
    )))) as typeof Promise.allSettled;
}

export {};
