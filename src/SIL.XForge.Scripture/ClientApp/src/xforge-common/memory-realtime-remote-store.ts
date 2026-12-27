import { cloneDeep, isEqual } from 'lodash-es';
import * as OTJson0 from 'ot-json0';
import { EMPTY, Subject } from 'rxjs';
import { OTType, types } from 'sharedb/lib/client';
import { Callback, LocalPresence, Op, Presence } from 'sharedb/lib/sharedb';
import { Snapshot } from './models/snapshot';
import { performQuery, QueryParameters } from './query-parameters';
import { RealtimeDocAdapter, RealtimeQueryAdapter, RealtimeRemoteStore } from './realtime-remote-store';

/**
 * This is the memory-based implementation of the real-time remote store. It is useful for testing.
 */
export class MemoryRealtimeRemoteStore extends RealtimeRemoteStore {
  private readonly snapshots = new Map<string, Map<string, Snapshot>>();

  async init(_getAccessToken: () => Promise<string | undefined>): Promise<void> {
    // getAccessToken is not used in this memory implementation
  }

  addSnapshot<T>(collection: string, snapshot: Snapshot<T>): void {
    let collectionSnapshots = this.snapshots.get(collection);
    if (collectionSnapshots == null) {
      collectionSnapshots = new Map<string, Snapshot>();
      this.snapshots.set(collection, collectionSnapshots);
    }
    collectionSnapshots.set(snapshot.id, snapshot);
  }

  getSnapshots(collection: string): IterableIterator<Snapshot> {
    const collectionSnapshots = this.snapshots.get(collection);
    if (collectionSnapshots == null) {
      return [].values();
    }
    return collectionSnapshots.values();
  }

  clear(): void {
    this.snapshots.clear();
  }

  createDocAdapter(collection: string, id: string): RealtimeDocAdapter {
    const collectionSnapshots = this.snapshots.get(collection);
    let snapshot: Snapshot | undefined;
    if (collectionSnapshots != null) {
      snapshot = collectionSnapshots.get(id);
    }
    if (snapshot == null) {
      return new MemoryRealtimeDocAdapter(collection, id);
    }
    return new MemoryRealtimeDocAdapter(collection, id, snapshot.data, types.map[snapshot.type], snapshot.v);
  }

  createQueryAdapter(collection: string, parameters: QueryParameters): RealtimeQueryAdapter {
    return new MemoryRealtimeQueryAdapter(this, collection, parameters);
  }

  subscribeToBeforeSendOp(_listener: (collection: string, docId: string) => Promise<void>): void {}
}

/**
 * This is a memory-based implementation of the real-time document adapter interface. It is useful for unit tests.
 */
export class MemoryRealtimeDocAdapter implements RealtimeDocAdapter {
  readonly pendingOps: any[] = [];
  readonly changes$ = new Subject<any>();
  readonly remoteChanges$ = new Subject<any>();
  readonly create$ = new Subject<void>();
  readonly delete$ = new Subject<void>();
  readonly idle$ = EMPTY;
  readonly channelPresence: Presence = {
    remotePresences: {},
    subscribe: (_callback?: Callback) => {},
    unsubscribe: (_callback?: Callback) => {},
    create: (_id?: string) =>
      ({
        submit: (_value: any, _callback?: Callback) => {}
      }) as LocalPresence,
    destroy: (_callback?: Callback) => {},
    on: (_event: string, _handler: Function) => {},
    off: (_event: string, _handler: Function) => {}
  } as Presence;
  readonly docPresence: Presence = {
    remotePresences: {},
    subscribe: (_callback?: Callback) => {},
    unsubscribe: (_callback?: Callback) => {},
    create: (_id?: string) =>
      ({
        submit: (_value: any, _callback?: Callback) => {}
      }) as LocalPresence,
    destroy: (_callback?: Callback) => {},
    on: (_event: string, _handler: Function) => {},
    off: (_event: string, _handler: Function) => {}
  } as Presence;
  paused: boolean = false;
  submitSource: boolean = false;
  subscribed: boolean = false;
  version: number = -1;
  private _previousSnapshot: Snapshot;
  /** The ops that the next subscribe catches the doc up with, as the server's catch-up ops would. */
  private pendingCatchUpOnSubscribe?: Op[][];
  /** The current snapshot that the next subscribe replaces the doc's data with. */
  private snapshotOnSubscribe?: { version: number; data: any };

  constructor(
    public readonly collection: string,
    public readonly id: string,
    public data?: any,
    public type: OTType | undefined = OTJson0.type,
    version?: number
  ) {
    if (version != null) {
      this.version = version;
    } else if (this.data != null) {
      this.version = 0;
    }
    this._previousSnapshot = cloneDeep(this) as any as Snapshot;
  }

  create(data: any, type: string = OTJson0.type.name): Promise<void> {
    this.data = data;
    this.type = types.map[type];
    this.version = 0;
    this.emitCreate();
    return Promise.resolve();
  }

  fetch(): Promise<void> {
    return Promise.resolve();
  }

  /**
   * Loads a snapshot into a doc that holds no data yet. Note that various ShareDB behaviours are not implemented here in
   * the memory adapter.
   */
  ingestSnapshot(snapshot: Snapshot): Promise<void> {
    if (this.data == null) {
      this.data = snapshot.data;
      this.version = snapshot.v ?? this.version;
      this.type = types.map[snapshot.type] ?? this.type;
    }
    return Promise.resolve();
  }

  pause(): void {
    this.paused = true;
  }

  resume(): void {
    this.paused = false;
  }

  async subscribe(): Promise<void> {
    const catchUpOps: Op[][] | undefined = this.pendingCatchUpOnSubscribe;
    this.pendingCatchUpOnSubscribe = undefined;
    if (catchUpOps != null) {
      // As with ShareDB, the catch-up ops arrive while the subscribe is in flight, before the subscribe is answered.
      await MemoryRealtimeDocAdapter.nextMacrotask();
      for (const op of catchUpOps) {
        this.applyRemoteOp(op);
      }
      await MemoryRealtimeDocAdapter.nextMacrotask();
    }
    const snapshot: { version: number; data: any } | undefined = this.snapshotOnSubscribe;
    this.snapshotOnSubscribe = undefined;
    if (snapshot != null) {
      // As the ShareDB adapter does when the server refuses to catch the doc up: it gets the current snapshot instead,
      // replaces the doc's data with it, and reports the doc as created again, or as deleted when the snapshot is of a
      // deleted doc.
      await MemoryRealtimeDocAdapter.nextMacrotask();
      this.data = snapshot.data;
      this.version = snapshot.version;
      this.subscribed = true;
      if (snapshot.data == null) {
        this.type = undefined;
        this.emitDelete();
      } else {
        this.emitCreate();
      }
      return;
    }
    this.subscribed = true;
  }

  /**
   * Makes the next subscribe replace the doc's data with the given snapshot, as the ShareDB adapter does when the server
   * refuses to catch the doc up. With data undefined, the snapshot is of a deleted doc.
   */
  replaceWithSnapshotOnNextSubscribe(version: number, data: any): void {
    this.snapshotOnSubscribe = { version: version, data: data };
  }

  /**
   * Makes the next subscribe catch the doc up with the given ops, which are applied one at a time, as the server's
   * catch-up ops would be.
   */
  catchUpOnNextSubscribe(ops: Op[][]): void {
    this.pendingCatchUpOnSubscribe = ops;
  }

  submitOp(op: any, source?: any): Promise<void> {
    if (this.type == null) {
      throw new Error('The doc has not been loaded.');
    }
    this._previousSnapshot = cloneDeep(this) as any as Snapshot;

    if (op != null && this.type.normalize != null) {
      op = this.type.normalize(op);
    }
    this.data = this.type.apply(this.data, op);
    this.version++;
    this.emitChange(op);
    if (!source) {
      this.emitRemoteChange(op);
    }
    return Promise.resolve();
  }

  previousSnapshot(): Promise<Snapshot> {
    return Promise.resolve(this._previousSnapshot);
  }

  exists(): Promise<boolean> {
    return Promise.resolve(true);
  }

  delete(): Promise<void> {
    this.data = undefined;
    this.version = -1;
    this.type = undefined;
    this.emitDelete();
    return Promise.resolve();
  }

  updatePendingOps(ops: any[]): void {
    this.pendingOps.push(...ops);
  }

  destroy(): Promise<void> {
    return Promise.resolve();
  }

  emitChange(op?: any): void {
    this.changes$.next(op);
  }

  emitRemoteChange(op?: any): void {
    this.remoteChanges$.next(op);
  }

  emitCreate(): void {
    this.create$.next();
  }

  /**
   * Recreates the doc's data, as when the data is created by another client: sets the data, moves the version on, and
   * emits create$, without an op.
   */
  recreate(data: any): void {
    this.data = data;
    this.version++;
    this.emitCreate();
  }

  emitDelete(): void {
    this.delete$.next();
  }

  /**
   * Applies an op from the server to the doc, as ShareDB does: the op and the pending ops are transformed against each
   * other (the pending ops are already applied to the data), and then the transformed op is applied.
   */
  private applyRemoteOp(op: any): void {
    if (this.type == null) {
      throw new Error('The doc has not been loaded.');
    }
    for (const pendingOp of this.pendingOps) {
      const transformedPendingOp: any = this.type.transform(pendingOp.op, op, 'left');
      op = this.type.transform(op, pendingOp.op, 'right');
      pendingOp.op = transformedPendingOp;
    }
    this.data = this.type.apply(this.data, op);
    this.version++;
    this.emitChange(op);
    this.emitRemoteChange(op);
  }

  /**
   * Resolves once other timers and promise chains have had a chance to run, as they would during a network round trip.
   */
  private static nextMacrotask(): Promise<void> {
    return new Promise<void>(resolve => setTimeout(resolve));
  }
}

export class MemoryRealtimeQueryAdapter implements RealtimeQueryAdapter {
  subscribed: boolean = false;
  ready: boolean = true;
  unpagedCount: number = 0;
  docIds: string[] = [];
  count: number = 0;

  readonly ready$ = new Subject<void>();
  readonly remoteChanges$ = new Subject<void>();

  constructor(
    private readonly remoteStore: MemoryRealtimeRemoteStore,
    public readonly collection: string,
    public readonly parameters: QueryParameters
  ) {}

  fetch(): Promise<void> {
    this.performQuery();
    this.ready = true;
    this.ready$.next();
    return Promise.resolve();
  }

  subscribe(_initialDocIds?: string[]): void {
    this.performQuery();
    this.subscribed = true;
    this.ready = true;
    this.ready$.next();
  }

  updateResults(): void {
    if (this.performQuery()) {
      this.remoteChanges$.next();
    }
  }

  destroy(): void {}

  private performQuery(): boolean {
    let changed = false;
    const snapshots = Array.from(this.remoteStore.getSnapshots(this.collection));
    const { results, unpagedCount } = performQuery(this.parameters, snapshots);
    let count: number;
    if (results instanceof Array) {
      const before = this.docIds;
      const after = results.map(s => s.id);
      this.docIds = after;
      if (!isEqual(before, after)) {
        changed = true;
      }
      count = results.length;
    } else {
      count = results;
    }
    if (this.count !== count) {
      this.count = count;
      changed = true;
    }
    this.unpagedCount = unpagedCount;
    return changed;
  }
}
