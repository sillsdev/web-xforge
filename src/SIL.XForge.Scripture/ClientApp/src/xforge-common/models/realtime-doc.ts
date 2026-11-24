import { map, merge, Observable, Subject, Subscription } from 'rxjs';
import { Presence } from 'sharedb/lib/sharedb';
import { RealtimeService } from 'xforge-common/realtime.service';
import { PresenceData } from '../../app/shared/text/text.component';
import { RealtimeDocAdapter } from '../realtime-remote-store';
import { RealtimeOfflineData } from './realtime-offline-data';
import { Snapshot } from './snapshot';

export interface RealtimeDocConstructor {
  readonly COLLECTION: string;

  // string is the legacy one column index format, the associative array corresponds to MongoDB's IndexSpecification
  readonly INDEX_PATHS: (string | { [x: string]: number | string } | [string, unknown])[];

  new (realtimeService: RealtimeService, adapter: RealtimeDocAdapter): RealtimeDoc;
}

/**
 * This is the base class for all real-time data models. This class manages the interaction between offline storage of
 * the data and access to the real-time backend.
 *
 * @template T The actual data type.
 * @template Ops The operations data type.
 * @template P The presence data type.
 */
export abstract class RealtimeDoc<T = any, Ops = any, P = any> {
  private updateOfflineDataSub: Subscription;
  private onDeleteSub: Subscription;
  private offlineSnapshotVersion?: number;
  private subscribePromise?: Promise<void>;
  /**
   * Resolves once the server has answered the subscribe and the doc counts as subscribed. (For a doc loaded from the
   * offline store, subscribePromise resolves before that.)
   */
  private serverSubscribePromise?: Promise<void>;
  private localDelete$ = new Subject<void>();
  private _delete$: Observable<void>;
  private subscribedState: boolean = false;
  private subscribeQueryCount: number = 0;
  private loadOfflineDataPromise?: Promise<void>;

  constructor(
    protected readonly realtimeService: RealtimeService,
    public readonly adapter: RealtimeDocAdapter
  ) {
    this._delete$ = merge(this.localDelete$, this.adapter.delete$);
    this.updateOfflineDataSub = merge(this.adapter.remoteChanges$, this.adapter.idle$, this.adapter.create$).subscribe(
      async () => {
        // Wait for the server to answer the subscribe, so the doc counts as subscribed.
        if (this.serverSubscribePromise != null) await this.serverSubscribePromise;
        // Wait for RealtimeDoc.subscribe to finish as well, including onSubscribe.
        if (this.subscribePromise != null) await this.subscribePromise;
        void this.updateOfflineData();
      }
    );
    this.onDeleteSub = this.adapter.delete$.subscribe(() => this.onDelete());
  }

  get id(): string {
    return this.adapter.id;
  }

  get data(): Readonly<T | undefined> {
    return this.adapter.data;
  }

  get isLoaded(): boolean {
    return this.adapter.type != null;
  }

  get subscribed(): boolean {
    return this.subscribedState || this.subscribeQueryCount > 0;
  }

  get subscriberCount(): number {
    return this.subscribeQueryCount;
  }

  get collection(): string {
    return this.adapter.collection;
  }

  get channelPresence(): Presence<PresenceData> {
    return this.adapter.channelPresence;
  }

  get docPresence(): Presence<P> {
    return this.adapter.docPresence;
  }

  /**
   * Fires when the underlying data is created or recreated, which happens without an op. (The data is recreated when
   * it is replaced by the doc's current snapshot from the server, as when the server refuses to catch the doc up with
   * ops from a version that is too old.)
   */
  get create$(): Observable<void> {
    return this.adapter.create$;
  }

  get delete$(): Observable<void> {
    return this._delete$;
  }

  /**
   * Fires when the data changes other than by an op from this client: when an op from another client is applied, and
   * when the data is created or recreated (see `create$`). (This includes the data being created by this client,
   * since `create$` does not say which client created the data. Ops from this client do not make it fire.) It emits no
   * value, so a subscriber reads `data` to see the data as changed. To receive the ops themselves, use `remoteOps$`.
   */
  get remoteChanges$(): Observable<void> {
    return merge(this.adapter.remoteChanges$, this.adapter.create$).pipe(map(() => undefined));
  }

  /**
   * Fires when any op is applied (from this client or another), and when the data is created or recreated (see
   * `create$`). It emits no value, so a subscriber reads `data` to see the data as changed. (It does not fire when
   * the doc is deleted, which `delete$` reports, or when the doc's data is first loaded.) To receive the ops
   * themselves, use `ops$`.
   */
  get changes$(): Observable<void> {
    return merge(this.adapter.changes$, this.adapter.create$).pipe(map(() => undefined));
  }

  /**
   * Emits each op from another client as it is applied. Does not emit when the data is created or recreated (see
   * `create$`), so a consumer that keeps state derived from the ops must also handle `create$`.
   */
  get remoteOps$(): Observable<Ops> {
    return this.adapter.remoteChanges$;
  }

  /**
   * Emits each op (from this client or another) as it is applied. Does not emit when the data is created or
   * recreated (see `create$`), so a consumer that keeps state derived from the ops must also handle `create$`.
   */
  get ops$(): Observable<Ops> {
    return this.adapter.changes$;
  }

  /**
   * Subscribes to remote changes for the realtime data.
   * For this record, update the RealtimeDoc cache, if any, from IndexedDB.
   *
   * @returns {Promise<void>} Resolves when successfully subscribed to remote changes.
   */
  async subscribe(): Promise<void> {
    this.subscribePromise ??= this.subscribeToChanges();
    return this.subscribePromise;
  }

  onlineFetch(): Promise<void> {
    return this.adapter.fetch();
  }

  /**
   * Submits the specified mutation operations. The operations are applied to the actual data and then submitted to the
   * realtime server. Data can only be updated using operations and should not be updated directly.
   *
   * @param {Ops} ops The operations to submit.
   * @param {*} [source] The source. In practice, `true` (the default) specifies that the op should be
   * to considered to have originated locally, rather than `false` to specify remotely.
   * This can also be set to a value that is passed to the server if `adapter.submitSource` is `true`.
   * @returns {Promise<void>} Resolves when the operations have been successfully submitted.
   */
  async submit(ops: Ops, source?: any): Promise<void> {
    // update offline data when the op has been acknowledged
    void this.adapter.submitOp(ops, source).then(() => this.updateOfflineData());
    // update offline data when the op is first submitted
    // we force the offline update, so if the client is offline, the pending ops will be stored in IndexedDB
    await this.updateOfflineData(true);
    await this.realtimeService.onLocalDocUpdate(this);
  }

  async create(data: T, type?: string): Promise<void> {
    void this.adapter.create(data, type).then(() => this.updateOfflineData(true));
    this.loadOfflineDataPromise = Promise.resolve();
    await this.updateOfflineData(true);
    await this.realtimeService.onLocalDocUpdate(this);
  }

  async delete(): Promise<void> {
    this.adapter.delete();
    await this.updateOfflineData();
    await this.realtimeService.onLocalDocUpdate(this);
  }

  async onAddedToSubscribeQuery(): Promise<void> {
    this.subscribeQueryCount++;
    await this.loadOfflineData();
    void this.updateOfflineData();
    await this.onSubscribe();
  }

  onRemovedFromSubscribeQuery(): void {
    void this.updateOfflineData();
    this.subscribeQueryCount--;
    if (this.isLoaded) {
      void this.checkExists();
    }
  }

  previousSnapshot(): Promise<Snapshot<T>> {
    return this.adapter.previousSnapshot();
  }

  /**
   * Unsubscribes and destroys this realtime data model.
   *
   * @returns {Promise<void>} Resolves when the data has been successfully disposed.
   */
  async dispose(): Promise<void> {
    if (this.subscribePromise != null) {
      await this.subscribePromise;
    }
    this.updateOfflineDataSub.unsubscribe();
    this.onDeleteSub.unsubscribe();
    await this.adapter.destroy();
    this.subscribedState = false;
    await this.realtimeService.onLocalDocDispose(this);
  }

  protected prepareDataForStore(data: T): any {
    return data;
  }

  protected async onDelete(): Promise<void> {
    await this.realtimeService.offlineStore.delete(this.collection, this.id);
    this.loadOfflineDataPromise = undefined;
  }

  /**
   * This method is called when the doc is subscribed. It can be overridden to provide custom behavior on subscription.
   */
  protected onSubscribe(): Promise<void> {
    return Promise.resolve();
  }

  /**
   * Updates offline storage with the current state of the realtime data.
   *
   * @param {boolean} [force=false] Indicates whether force the update to occur even if not subscribed.
   */
  async updateOfflineData(force: boolean = false): Promise<void> {
    if (this.adapter.type == null) {
      return;
    }

    if (!force && !this.subscribed) {
      return;
    }

    // if the snapshot hasn't changed, then don't bother to update
    if (this.adapter.pendingOps.length === 0 && this.adapter.version === this.offlineSnapshotVersion) {
      return;
    }

    const pendingOps = this.adapter.pendingOps
      .filter(opInfo => opInfo.op != null)
      .map(opInfo => {
        const data = { op: this.prepareDataForStore(opInfo.op) };
        if (opInfo.hasOwnProperty('src')) data['src'] = opInfo.src;
        if (opInfo.hasOwnProperty('seq')) data['seq'] = opInfo.seq;
        if (opInfo.hasOwnProperty('source')) data['source'] = opInfo.source;
        return data;
      });

    this.offlineSnapshotVersion = this.adapter.version;
    const offlineData: RealtimeOfflineData = {
      id: this.id,
      v: this.adapter.version,
      data: this.prepareDataForStore(this.adapter.data),
      type: this.adapter.type.name,
      pendingOps
    };
    await this.realtimeService.offlineStore.put(this.collection, offlineData);
  }

  private async loadOfflineData(): Promise<void> {
    this.loadOfflineDataPromise ??= this.loadFromOfflineStore();
    return this.loadOfflineDataPromise;
  }

  private async loadFromOfflineStore(): Promise<void> {
    const offlineData = await this.realtimeService.offlineStore.get<RealtimeOfflineData>(this.collection, this.id);
    if (offlineData != null) {
      if (offlineData.v == null) {
        void this.adapter.create(offlineData.data, offlineData.type).then(() => this.updateOfflineData(true));
      } else {
        await this.adapter.ingestSnapshot(offlineData);
        this.offlineSnapshotVersion = this.adapter.version;
        this.adapter.updatePendingOps(offlineData.pendingOps);
      }
    }
  }

  private async subscribeToChanges(): Promise<void> {
    await this.loadOfflineData();
    const promise = this.adapter.subscribe().then(() => {
      this.subscribedState = this.adapter.subscribed;
    });
    this.serverSubscribePromise = promise;
    if (this.isLoaded) {
      void this.checkExists();
    } else {
      await promise;
    }
    await this.onSubscribe();
  }

  private async checkExists(): Promise<void> {
    if (!(await this.adapter.exists())) {
      void this.onDelete();
      this.localDelete$.next();
    }
  }
}
