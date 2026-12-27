import { fakeAsync, flush, TestBed } from '@angular/core/testing';
import * as OTJson0 from 'ot-json0';
import { MemoryOfflineStore } from '../memory-offline-store';
import { MemoryRealtimeDocAdapter } from '../memory-realtime-remote-store';
import { provideTestRealtime } from '../test-realtime-providers';
import { TestRealtimeService } from '../test-realtime.service';
import { TypeRegistry } from '../type-registry';
import { RealtimeDoc } from './realtime-doc';
import { RealtimeOfflineData } from './realtime-offline-data';

const COLLECTION = 'test_docs';
const DOC_ID = 'doc01';

describe('RealtimeDoc', () => {
  it('saves to the offline store the catch-up received while subscribing a doc loaded from the offline store', fakeAsync(() => {
    const env = new TestEnvironment();
    env.storeOffline(1, { name: 'Old name' });
    env.adapter.catchUpOnNextSubscribe([
      [{ p: ['name'], od: 'Old name', oi: 'Middle name' }],
      [{ p: ['name'], od: 'Middle name', oi: 'New name' }]
    ]);

    // SUT
    void env.doc.subscribe();
    env.wait();

    expect(env.adapter.subscribed).toBe(true);

    expect(env.storedOffline()).toEqual(jasmine.objectContaining({ v: 3, data: { name: 'New name' } }));
  }));

  it('leaves the offline store as it is when subscribing does not catch up the doc', fakeAsync(() => {
    const env = new TestEnvironment();
    env.storeOffline(1, { name: 'Old name' });
    const put = spyOn(env.realtimeService.offlineStore, 'put').and.callThrough();
    // Not here calling env.adapter.catchUpOnNextSubscribe.

    // SUT
    void env.doc.subscribe();
    env.wait();

    expect(env.adapter.subscribed).toBe(true);

    expect(put).not.toHaveBeenCalled();
  }));

  it('keeps the pending ops when saving the catch-up received while subscribing', fakeAsync(() => {
    const env = new TestEnvironment();
    // The user wrote notes while offline. The offline store keeps the doc's data with that edit already applied, and
    // keeps the edit as a pending op, to be sent to the server.
    const offlineNotes = 'Notes written offline';
    const pendingOps = [{ op: [{ p: ['notes'], oi: offlineNotes }] }];
    env.storeOffline(1, { name: 'Old name', notes: offlineNotes }, pendingOps);
    env.adapter.catchUpOnNextSubscribe([[{ p: ['name'], od: 'Old name', oi: 'New name' }]]);

    // SUT
    void env.doc.subscribe();
    env.wait();

    expect(env.adapter.subscribed).toBe(true);

    // The user's offline edit to the notes is still stored as a pending op, beside the caught-up name. (If saving the
    // catch-up dropped the pending ops, the stored pendingOps would be empty, and the edit would never be sent to the
    // server.)
    expect(env.storedOffline()).toEqual(
      jasmine.objectContaining({ v: 2, data: { name: 'New name', notes: offlineNotes }, pendingOps: pendingOps })
    );
  }));

  it('stores the data it has once subscribed, when subscribing replaced the data loaded from the offline store', fakeAsync(() => {
    const env = new TestEnvironment();
    env.storeOffline(1, { name: 'Old name' });
    env.adapter.replaceWithSnapshotOnNextSubscribe(10, { name: 'New name' });

    // SUT
    void env.doc.subscribe();
    env.wait();

    expect(env.adapter.subscribed).toBe(true);

    expect(env.storedOffline()).toEqual(jasmine.objectContaining({ v: 10, data: { name: 'New name' } }));
  }));

  it('removes the doc from the offline store, when subscribing replaced its data with the snapshot of a deleted doc', fakeAsync(() => {
    const env = new TestEnvironment();
    env.storeOffline(1, { name: 'Old name' });
    env.adapter.replaceWithSnapshotOnNextSubscribe(10, undefined);
    let deleteCount = 0;
    env.doc.delete$.subscribe(() => deleteCount++);

    // SUT
    void env.doc.subscribe();
    env.wait();

    expect(deleteCount).toBe(1);
    expect(env.storedOffline()).toBeUndefined();
  }));
});

describe('RealtimeDoc change streams', () => {
  it('remoteChanges$ and changes$ emit, but remoteOps$ and ops$ do not, when the data is created', fakeAsync(() => {
    const env = new TestEnvironment();
    const streams = env.watchStreams();

    // SUT
    // The doc's data is created by another client (as reported by the adapter's create$), with no op.
    env.adapter.recreate({ name: 'New name' });
    env.wait();

    expect(env.doc.data).toEqual({ name: 'New name' });
    expect(streams.remoteChangesCount).toBe(1);
    expect(streams.changesCount).toBe(1);
    expect(streams.remoteOps).toEqual([]);
    expect(streams.ops).toEqual([]);
  }));

  it('remoteChanges$ and changes$ emit, but remoteOps$ and ops$ do not, when this client creates the doc', fakeAsync(() => {
    const env = new TestEnvironment();
    const streams = env.watchStreams();

    // SUT
    void env.doc.create({ name: 'New name' });
    env.wait();

    expect(env.doc.data).toEqual({ name: 'New name' });
    expect(streams.remoteChangesCount).toBe(1);
    expect(streams.changesCount).toBe(1);
    expect(streams.remoteOps).toEqual([]);
    expect(streams.ops).toEqual([]);
  }));

  it('remoteChanges$ and changes$ emit, but remoteOps$ and ops$ do not, when the data is replaced by the current snapshot', fakeAsync(() => {
    const env = new TestEnvironment();
    env.storeOffline(1, { name: 'Old name' });
    env.adapter.replaceWithSnapshotOnNextSubscribe(10, { name: 'New name' });
    const streams = env.watchStreams();

    // SUT
    void env.doc.subscribe();
    env.wait();

    expect(env.doc.data).toEqual({ name: 'New name' });
    expect(streams.remoteChangesCount).toBe(1);
    expect(streams.changesCount).toBe(1);
    expect(streams.remoteOps).toEqual([]);
    expect(streams.ops).toEqual([]);
  }));

  it('remoteOps$ and ops$ emit the ops, and remoteChanges$ and changes$ emit, when a remote op is applied', fakeAsync(() => {
    const env = new TestEnvironment({ name: 'Old name' });
    const streams = env.watchStreams();
    const op = [{ p: ['name'], od: 'Old name', oi: 'New name' }];

    // SUT
    void env.adapter.submitOp(op, false);
    env.wait();

    expect(env.doc.data).toEqual({ name: 'New name' });
    expect(streams.remoteChangesCount).toBe(1);
    expect(streams.changesCount).toBe(1);
    expect(streams.remoteOps).toEqual([op]);
    expect(streams.ops).toEqual([op]);
  }));

  it('changes$ and ops$ emit, but remoteChanges$ and remoteOps$ do not, when a local op is submitted', fakeAsync(() => {
    const env = new TestEnvironment({ name: 'Old name' });
    const streams = env.watchStreams();
    const op = [{ p: ['name'], od: 'Old name', oi: 'New name' }];

    // SUT
    void env.doc.submit(op, true);
    env.wait();

    expect(streams.remoteChangesCount).toBe(0);
    expect(streams.changesCount).toBe(1);
    expect(streams.remoteOps).toEqual([]);
    expect(streams.ops).toEqual([op]);
  }));
});

/** A realtime doc of a test collection. */
class TestDoc extends RealtimeDoc {
  static readonly COLLECTION = COLLECTION;
  static readonly INDEX_PATHS = [];
}

/** What the doc's change streams have emitted. */
interface WatchedStreams {
  remoteChangesCount: number;
  changesCount: number;
  remoteOps: unknown[];
  ops: unknown[];
}

class TestEnvironment {
  readonly realtimeService: TestRealtimeService;
  readonly doc: RealtimeDoc;

  /** Sets up the doc, holding the given data if any (as though loaded from the server), or not yet created. */
  constructor(data?: any) {
    TestBed.configureTestingModule({ providers: [provideTestRealtime(new TypeRegistry([TestDoc], [], []))] });
    this.realtimeService = TestBed.inject(TestRealtimeService);
    if (data != null) {
      this.realtimeService.addSnapshot(COLLECTION, { id: DOC_ID, data: data, v: 1 });
    }
    this.doc = this.realtimeService.get(COLLECTION, DOC_ID);
  }

  get adapter(): MemoryRealtimeDocAdapter {
    return this.doc.adapter as MemoryRealtimeDocAdapter;
  }

  storeOffline(version: number, data: any, pendingOps: any[] = []): void {
    const offlineData: RealtimeOfflineData = {
      id: DOC_ID,
      v: version,
      data: data,
      type: OTJson0.type.name,
      pendingOps: pendingOps
    };
    (this.realtimeService.offlineStore as MemoryOfflineStore).addData(COLLECTION, offlineData);
  }

  storedOffline(): RealtimeOfflineData | undefined {
    return (this.realtimeService.offlineStore as MemoryOfflineStore).getData<RealtimeOfflineData>(COLLECTION, DOC_ID);
  }

  /** Records from now on what the doc's change streams emit. */
  watchStreams(): WatchedStreams {
    const streams: WatchedStreams = { remoteChangesCount: 0, changesCount: 0, remoteOps: [], ops: [] };
    this.doc.remoteChanges$.subscribe(() => streams.remoteChangesCount++);
    this.doc.changes$.subscribe(() => streams.changesCount++);
    this.doc.remoteOps$.subscribe(op => streams.remoteOps.push(op));
    this.doc.ops$.subscribe(op => streams.ops.push(op));
    return streams;
  }

  /** Runs the pending timers and promises until none are left. */
  wait(): void {
    flush();
  }
}
