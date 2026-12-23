import { Component, DestroyRef, NgZone, OnDestroy } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { BehaviorSubject, from, Observable } from 'rxjs';
import { filterNullish, fromElementResize, quietTakeUntilDestroyed } from './rxjs-util';

describe('filterNullUndefined', () => {
  it('should filter out only null and undefined values', () => {
    const source$: Observable<number | string | boolean | object | bigint | undefined | null> = from([
      0,
      1,
      undefined,
      null,
      NaN,
      {},
      'hello',
      '',
      null,
      false,
      undefined,
      -0,
      0n
    ]);
    const result$: Observable<number | string | boolean | object | bigint> = source$.pipe(filterNullish());

    const expected: (number | string | boolean | object | bigint)[] = [0, 1, NaN, {}, 'hello', '', false, -0, 0n];
    const result: (number | string | boolean | object | bigint)[] = [];
    result$.subscribe(value => result.push(value));

    expect(result).toEqual(expected);
  });
});

describe('quietTakeUntilDestroyed', () => {
  it('should unsubscribe observables when the destroyRef callback is called', () => {
    let onDestroyCallback: () => void;
    const destroyRef: DestroyRef = {
      onDestroy: (callback: () => void) => {
        onDestroyCallback = callback;
        return () => {};
      },
      destroyed: false
    };

    let completed = false;

    new BehaviorSubject(1).pipe(quietTakeUntilDestroyed(destroyRef)).subscribe({
      complete: () => {
        completed = true;
      }
    });

    expect(completed).toBeFalse();
    onDestroyCallback!();
    expect(completed).toBeTrue();
  });

  it('should unsubscribe when the component is destroyed', () => {
    const fixture = TestBed.createComponent(QuietTakeUntilDestroyedTestComponent);
    const component = fixture.componentInstance;
    expect(component.mainSubjectCompleted).toBeFalse();
    expect(component.subjectCreatedAfterDestroyCompleted).toBeFalse();
    fixture.destroy();
    expect(component.mainSubjectCompleted).toBeTrue();
    expect(component.subjectCreatedAfterDestroyCompleted).toBeTrue();
  });
});

describe('fromElementResize', () => {
  const debounceMs = 50;
  let element: HTMLElement;
  let ngZone: NgZone;

  beforeEach(() => {
    element = document.createElement('div');
    element.style.width = '100px';
    element.style.height = '50px';
    document.body.appendChild(element);
    ngZone = TestBed.inject(NgZone);
  });

  afterEach(() => {
    element.remove();
  });

  /** ResizeObserver notifications are delivered after layout, so wait until a frame has been rendered. */
  function nextFrames(): Promise<void> {
    return new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(() => resolve())));
  }

  /** Waits for a ResizeObserver notification and for the debounce after it to pass. */
  async function settle(debounceToWaitForMs: number = debounceMs): Promise<void> {
    await nextFrames();
    await new Promise(resolve => setTimeout(resolve, debounceToWaitForMs + 50));
  }

  it('should emit when the element is resized without the window being resized', async () => {
    let emissionCount = 0;
    const subscription = fromElementResize(element, ngZone, debounceMs).subscribe(() => emissionCount++);
    await settle();
    const emissionCountBeforeResize = emissionCount;

    element.style.width = '300px';
    await settle();

    expect(emissionCount).toBe(emissionCountBeforeResize + 1);
    subscription.unsubscribe();
  });

  it('should emit once when the element is resized over several frames', async () => {
    // Much longer than the frames between resizes, so that slow frames do not let the debounce pass during the resizing
    const longDebounceMs = 500;
    let emissionCount = 0;
    const subscription = fromElementResize(element, ngZone, longDebounceMs).subscribe(() => emissionCount++);
    await settle(longDebounceMs);
    const emissionCountBeforeResize = emissionCount;

    // Like a pane being dragged: a new size on each frame
    for (const width of [150, 200, 250, 300]) {
      element.style.width = `${width}px`;
      await nextFrames();
    }
    await settle(longDebounceMs);

    expect(emissionCount).toBe(emissionCountBeforeResize + 1);
    subscription.unsubscribe();
  });

  it('should not emit when the element is hidden, but emit when it is shown again', async () => {
    let emissionCount = 0;
    const subscription = fromElementResize(element, ngZone, debounceMs).subscribe(() => emissionCount++);
    await settle();
    const emissionCountBeforeHiding = emissionCount;

    element.style.display = 'none';
    await settle();
    expect(emissionCount).toBe(emissionCountBeforeHiding);

    element.style.display = '';
    await settle();
    expect(emissionCount).toBe(emissionCountBeforeHiding + 1);
    subscription.unsubscribe();
  });

  it('should not emit for a resize when the element is hidden before the debounce has passed', async () => {
    const longDebounceMs = 500;
    let emissionCount = 0;
    const subscription = fromElementResize(element, ngZone, longDebounceMs).subscribe(() => emissionCount++);
    await settle(longDebounceMs);
    const emissionCountBeforeResize = emissionCount;

    element.style.width = '300px';
    await nextFrames();
    element.style.display = 'none';
    await settle(longDebounceMs);

    expect(emissionCount).toBe(emissionCountBeforeResize);
    subscription.unsubscribe();
  });

  it('should stop observing when unsubscribed', async () => {
    let emissionCount = 0;
    const subscription = fromElementResize(element, ngZone, debounceMs).subscribe(() => emissionCount++);
    await settle();
    const emissionCountBeforeUnsubscribe = emissionCount;
    subscription.unsubscribe();

    element.style.width = '300px';
    await settle();

    expect(emissionCount).toBe(emissionCountBeforeUnsubscribe);
  });

  it('should emit inside the Angular zone so that change detection runs', async () => {
    const insideAngularZone: boolean[] = [];
    const subscription = ngZone.runOutsideAngular(() =>
      fromElementResize(element, ngZone, debounceMs).subscribe(() => insideAngularZone.push(NgZone.isInAngularZone()))
    );
    element.style.width = '300px';
    await settle();

    expect(insideAngularZone.length).toBeGreaterThan(0);
    expect(insideAngularZone.every(inZone => inZone)).toBeTrue();
    subscription.unsubscribe();
  });

  it('should enter the Angular zone once per emission, not once per resize notification', async () => {
    // A stand-in zone, because Angular itself also calls run() on the real one
    const zone = {
      run: jasmine.createSpy('run').and.callFake((fn: () => unknown) => fn()),
      runOutsideAngular: jasmine.createSpy('runOutsideAngular').and.callFake((fn: () => unknown) => fn())
    };
    let emissionCount = 0;
    const subscription = fromElementResize(element, zone as unknown as NgZone, debounceMs).subscribe(
      () => emissionCount++
    );
    for (const width of [150, 200, 250, 300]) {
      element.style.width = `${width}px`;
      await nextFrames();
    }
    await settle();

    expect(zone.runOutsideAngular).toHaveBeenCalledTimes(1);
    expect(emissionCount).toBeGreaterThan(0);
    expect(zone.run).toHaveBeenCalledTimes(emissionCount);
    subscription.unsubscribe();
  });
});

@Component({})
class QuietTakeUntilDestroyedTestComponent implements OnDestroy {
  mainSubjectCompleted = false;
  subjectCreatedAfterDestroyCompleted = false;

  constructor(private destroyRef: DestroyRef) {
    new BehaviorSubject(1).pipe(quietTakeUntilDestroyed(this.destroyRef)).subscribe({
      complete: () => {
        this.mainSubjectCompleted = true;
      }
    });
  }

  ngOnDestroy(): void {
    new BehaviorSubject(1).pipe(quietTakeUntilDestroyed(this.destroyRef, { logWarnings: false })).subscribe({
      complete: () => {
        this.subjectCreatedAfterDestroyCompleted = true;
      }
    });
  }
}
