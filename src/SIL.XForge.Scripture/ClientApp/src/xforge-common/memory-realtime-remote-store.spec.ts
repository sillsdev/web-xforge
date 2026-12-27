import { MemoryRealtimeDocAdapter } from './memory-realtime-remote-store';

describe('MemoryRealtimeDocAdapter', () => {
  it('applies each catch-up op in turn while subscribing, and emits each as a remote change', async () => {
    const adapter = new MemoryRealtimeDocAdapter('test_docs', 'doc01', { name: 'Old name' }, undefined, 1);
    const catchUpOps = [
      [{ p: ['name'], od: 'Old name', oi: 'Middle name' }],
      [{ p: ['name'], od: 'Middle name', oi: 'New name' }]
    ];
    adapter.catchUpOnNextSubscribe(catchUpOps);
    const remoteChanges: any[] = [];
    adapter.remoteChanges$.subscribe(op => remoteChanges.push(op));

    // SUT
    await adapter.subscribe();

    expect(remoteChanges).toEqual(catchUpOps);
    expect(adapter.data).toEqual({ name: 'New name' });
    expect(adapter.version).toEqual(3);
  });

  it('emits the catch-up ops before the subscribe is answered', async () => {
    const adapter = new MemoryRealtimeDocAdapter('test_docs', 'doc01', { name: 'Old name' }, undefined, 1);
    adapter.catchUpOnNextSubscribe([[{ p: ['name'], od: 'Old name', oi: 'New name' }]]);
    const subscribedWhenChanged: boolean[] = [];
    adapter.remoteChanges$.subscribe(() => subscribedWhenChanged.push(adapter.subscribed));

    // SUT
    await adapter.subscribe();

    expect(subscribedWhenChanged).toEqual([false]);
    expect(adapter.subscribed).toBe(true);
  });

  it('transforms catch-up ops and pending ops against each other', async () => {
    // The data holds the pending op, which inserted 'a' at index 1 of ['x', 'y'].
    const adapter = new MemoryRealtimeDocAdapter('test_docs', 'doc01', { items: ['x', 'a', 'y'] }, undefined, 1);
    adapter.updatePendingOps([{ op: [{ p: ['items', 1], li: 'a' }], src: 'client01', seq: 1 }]);
    adapter.catchUpOnNextSubscribe([[{ p: ['items', 0], li: 'b' }]]);

    // SUT
    await adapter.subscribe();

    expect(adapter.data).toEqual({ items: ['b', 'x', 'a', 'y'] });
    expect(adapter.version).toEqual(2);
    expect(adapter.pendingOps).toEqual([{ op: [{ p: ['items', 2], li: 'a' }], src: 'client01', seq: 1 }]);
  });
});
