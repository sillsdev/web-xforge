import { fakeAsync, flush, TestBed } from '@angular/core/testing';
import { MemoryRealtimeDocAdapter } from '../memory-realtime-remote-store';
import { provideTestRealtime } from '../test-realtime-providers';
import { TestRealtimeService } from '../test-realtime.service';
import { TypeRegistry } from '../type-registry';
import { RealtimeDoc } from './realtime-doc';

const COLLECTION = 'test_docs';
const DOC_ID = 'doc01';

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
