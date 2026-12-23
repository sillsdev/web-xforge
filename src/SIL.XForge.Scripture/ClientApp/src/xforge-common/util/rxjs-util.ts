import { DestroyRef, NgZone } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { MonoTypeOperatorFunction, Observable, OperatorFunction } from 'rxjs';
import { debounceTime, filter } from 'rxjs/operators';
import { hasStringProp } from '../../type-utils';

/**
 * Rxjs pipeable operator function to filters out null and undefined values.
 *
 * @returns {OperatorFunction<T | undefined, T>} An observable that emits only values that are not null or undefined.
 */
export function filterNullish<T>(): OperatorFunction<T | undefined | null, T> {
  return filter((value): value is T => value != null);
}

/**
 * Like `takeUntilDestroyed`, but catches and logs NG0911 errors (unless `options.logWarnings` is false).
 */
export function quietTakeUntilDestroyed<T>(
  destroyRef: DestroyRef,
  options = { logWarnings: true }
): MonoTypeOperatorFunction<T> {
  const stack = new Error().stack;
  const wrappedDestroyRef = {
    onDestroy(callback: () => void): () => void {
      try {
        return destroyRef.onDestroy(callback);
      } catch (error) {
        const isNG0911 = hasStringProp(error, 'message') && error.message.includes('NG0911');
        if (isNG0911 && options.logWarnings) {
          console.warn('NG0911 error caught and ignored. Original stack: ', stack);
        }
        if (!isNG0911) throw error;
        callback();
        return () => {};
      }
    },
    destroyed: destroyRef.destroyed
  };
  return takeUntilDestroyed(wrappedDestroyRef);
}

/**
 * Creates an observable that emits once the size of the element has stopped changing for `debounceMs`, whatever caused
 * the change (such as the window being resized, or a neighbouring pane being shown or hidden). It also emits after
 * subscribing, because ResizeObserver reports the initial size.
 *
 * It does not emit when the element ends up without a size, such as when it is in a tab that gets hidden, because
 * nothing can be measured in it then. Showing the element again is a resize, so changes made while it was hidden are
 * not missed.
 *
 * ResizeObserver can report on every frame during a resize, so the reports and the debounce timer run outside the
 * Angular zone to avoid running change detection each time. Only the debounced emission enters the zone, which it must
 * do explicitly because Zone.js does not patch ResizeObserver.
 */
export function fromElementResize(element: Element, ngZone: NgZone, debounceMs: number): Observable<void> {
  const sizes$ = new Observable<DOMRectReadOnly>(subscriber => {
    const resizeObserver = new ResizeObserver(entries => subscriber.next(entries[entries.length - 1].contentRect));
    resizeObserver.observe(element);
    return () => resizeObserver.disconnect();
  });
  return new Observable<void>(subscriber =>
    ngZone.runOutsideAngular(() =>
      sizes$
        .pipe(
          debounceTime(debounceMs),
          // Filter after the debounce, so that hiding the element also cancels a resize that is still being debounced
          filter(size => size.width > 0 || size.height > 0)
        )
        .subscribe(() => ngZone.run(() => subscriber.next()))
    )
  );
}
