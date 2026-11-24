import { Injectable } from '@angular/core';
import { cloneDeep } from 'lodash-es';
import { CATCH_UP_VERSION_TOO_OLD_ERROR_CODE } from 'realtime-server/lib/esm/common/catch-up-errors';
import ReconnectingWebSocket, { Message } from 'reconnecting-websocket';
import Events from 'reconnecting-websocket/dist/events';
import * as RichText from 'rich-text';
import { firstValueFrom, fromEvent, merge, Observable, Subject } from 'rxjs';
import { filter, map } from 'rxjs/operators';
import { Connection, Doc, OTType, Query, Snapshot, types } from 'sharedb/lib/client';
import { Presence } from 'sharedb/lib/sharedb';
import { Snapshot as DataSnapshot } from 'xforge-common/models/snapshot';
import { environment } from '../environments/environment';
import { hasNumberProp, hasObjectProp, hasProp, hasPropWithValue, hasStringProp } from '../type-utils';
import { FeatureFlagService } from './feature-flags/feature-flag.service';
import { LocationService } from './location.service';
import { OnlineStatusService } from './online-status.service';
import { QueryParameters } from './query-parameters';
import { RealtimeDocAdapter, RealtimeQueryAdapter, RealtimeRemoteStore } from './realtime-remote-store';
import { tryParseJSON } from './utils';

types.register(RichText.type);

/** Checks whether the given string is a message sending an op to the server */
function isMessageSendingOp(data: unknown): boolean {
  return hasPropWithValue(data, 'a', 'op');
}

/**
 * This class was created to work around a problem with ShareDB and offline support. ShareDB is designed to work with a
 * network that drops and then reconnects, but is not designed to persist data anywhere other than in memory.
 *
 * In order to make submitting an op idempotent, two properties are set on the op:
 * - `src` is set to the value of the `id` property of the connection. (In practice this is usually omitted because it
 * would be the same as the connection id; see below)
 * - `seq` is set to a monotonically increasing number that is unique to the connection.
 * If an op has been submitted but not acknowledged, then the op is submitted again, and the server will ignore the op
 * if it already applied it.
 *
 * If the user closes the browser when an op has been sent and not acknowledged, the op needs to be stored in IndexedDB
 * with the same `src` and `seq` properties so that when the user opens the browser again, the op can be submitted again
 * idempotently. The problem is that ShareDB sets the `seq` property immediately before sending the op, so it is not
 * possible to fully store the op in IndexedDB before the `seq` property is set. There is no event that can be
 * subscribed to that will be triggered after the `seq` property is set and before the op is sent, and we cannot set the
 * `seq` property ourselves when submitting the op to ShareDB (or at least no way was found when this route was
 * investigated).
 *
 * ShareDB is even more lackadaisical about setting the `src` property on the op. When the op is first submitted, the
 * `src` value would be set to the `id` property of the connection, which is known by the server, so ShareDB omits the
 * `src` property and lets the server get the value from the connection. Immediately after submitting the op, ShareDB
 * sets the `src` property to the value of the `id` property of the connection, so that if the op is later sent again
 * after a new connection is established, the op can be correctly ignored.
 *
 * The workaround to these problems is to use a custom websocket adapter that will intercept the connection and store
 * the op in IndexedDB before it is sent. When the op is intercepted it already has the `seq` property set, but lacks
 * the `src` property. To work around this, the `src` property is added to a copy of the op just before it is stored in
 * IndexedDB.
 *
 * - NP, 2023-03-07
 *
 * Notes:
 * - This class is implementing a websocket, but only the methods that are used by ShareDB are implemented.
 */
class ShareDBWebsocketAdapter {
  constructor(
    readonly socket: ReconnectingWebSocket,
    readonly remoteStore: SharedbRealtimeRemoteStore,
    readonly featureFlags: FeatureFlagService
  ) {}

  close(): void {
    this.socket.close();
  }

  get readyState(): number {
    return this.socket.readyState;
  }

  get onmessage(): ((event: MessageEvent<any>) => void) | null {
    return this.socket.onmessage;
  }

  /**
   * Handles messages from the server and passes them on to ShareDB on the client. If the message is an op, and the
   * feature flag to disable op acknowledgement is turned on, the message is ignored (not passed on to ShareDB).
   * (Actually all ops are blocked, not just acknowledgements. We might want to consider changing that).
   */
  set onmessage(handler: ((event: MessageEvent) => void) | null) {
    this.socket.onmessage = (event: MessageEvent) => {
      const sendingOp = isMessageSendingOp(tryParseJSON(event.data));
      if (handler == null || (sendingOp && this.featureFlags.preventOpAcknowledgement.enabled)) {
        return;
      }
      handler(event);
    };
  }

  get onerror(): ((event: Events.ErrorEvent) => void) | null {
    return this.socket.onerror;
  }

  set onerror(handler: ((event: Events.ErrorEvent) => void) | null) {
    this.socket.onerror = handler;
  }

  get onopen(): ((event: Events.Event) => void) | null {
    return this.socket.onopen;
  }

  set onopen(handler: ((event: Events.Event) => void) | null) {
    this.socket.onopen = handler;
  }

  get onclose(): ((event: Events.CloseEvent) => void) | null {
    return this.socket.onclose;
  }

  set onclose(handler: ((event: Events.CloseEvent) => void) | null) {
    this.socket.onclose = handler;
  }

  /**
   * Sends messages on through from the ShareDB client to the websocket, but ignores them if the message is an op and
   * the feature flag to disable sending ops is turned on.
   *
   * If the message is an op and sending ops is not disabled, then the remote store is notified that an op is about to
   * be sent, along with the collection and document id of the op, so that it can be stored in IndexedDB before being
   * sent.
   */
  async send(data: Message): Promise<void> {
    const message: unknown = tryParseJSON(data);
    const sendingOp: boolean = isMessageSendingOp(message);
    if (sendingOp && this.featureFlags.preventOpSubmission.enabled) {
      return;
    }
    if (sendingOp && hasStringProp(message, 'c') && hasStringProp(message, 'd')) {
      await this.remoteStore.beforeSendOp(message['c'], message['d']);
    }
    this.socket.send(data);
  }
}

/**
 * This is the ShareDB-based implementation of the real-time remote store.
 */
@Injectable({
  providedIn: 'root'
})
export class SharedbRealtimeRemoteStore extends RealtimeRemoteStore {
  beforeSendOpListeners: ((collection: string, docId: string) => Promise<void>)[] = [];

  private ws?: ReconnectingWebSocket;
  private connection?: Connection;
  private getAccessToken?: () => Promise<string | undefined>;
  private shareDBWebsocketAdapter?: ShareDBWebsocketAdapter;

  constructor(
    private readonly locationService: LocationService,
    private readonly onlineStatusService: OnlineStatusService,
    private readonly featureFlags: FeatureFlagService
  ) {
    super();
  }

  async init(getAccessToken: () => Promise<string | undefined>): Promise<void> {
    if (this.connection != null) {
      return;
    }
    this.getAccessToken = getAccessToken;
    // Wait until we have a valid connection or error before proceeding so we know we're online/offline
    await new Promise<void>(resolve => {
      this.ws = new ReconnectingWebSocket(async () => await this.getUrl(), undefined, { maxEnqueuedMessages: 0 });
      // When the web socket is open we have a valid connection
      this.ws.addEventListener('open', () => {
        this.onlineStatusService.webSocketResponse = true;
        resolve();
      });
      // When the web socket errors a connection is not valid so the app needs to operate offline
      this.ws.addEventListener('error', () => {
        this.onlineStatusService.webSocketResponse = false;
        resolve();
      });
    });
    this.shareDBWebsocketAdapter = new ShareDBWebsocketAdapter(this.ws!, this, this.featureFlags);
    this.connection = new Connection(this.shareDBWebsocketAdapter);
  }

  createDocAdapter(collection: string, id: string): RealtimeDocAdapter {
    if (this.connection == null) {
      throw new Error('The store has not been initialized.');
    }
    const doc = this.connection.get(collection, id);
    return new SharedbRealtimeDocAdapter(doc);
  }

  createQueryAdapter(collection: string, parameters: QueryParameters): RealtimeQueryAdapter {
    if (this.connection == null) {
      throw new Error('The store has not been initialized.');
    }
    return new SharedbRealtimeQueryAdapter(this.connection, collection, parameters);
  }

  private async getUrl(): Promise<string> {
    const isSecure: boolean = this.locationService.protocol === 'https:';
    const protocol = isSecure ? 'wss:' : 'ws:';
    let url = `${protocol}//${this.locationService.hostname}`;
    if (isSecure && environment.realtimeSecurePort !== 0) {
      url += `:${environment.realtimeSecurePort}`;
    } else if (environment.realtimePort !== 0) {
      url += `:${environment.realtimePort}`;
    }
    url += environment.realtimeUrl;
    if (this.getAccessToken != null) {
      const accessToken = await this.getAccessToken();
      if (accessToken != null) {
        url += '?access_token=' + accessToken;
      }
    }
    return url;
  }

  /**
   * Adds a listener that will be called before an op is sent to the server. This allows the op to be stored in
   * IndexedDB before being sent.
   */
  subscribeToBeforeSendOp(listener: (collection: string, docId: string) => Promise<void>): void {
    this.beforeSendOpListeners.push(listener);
  }

  /** Calls all listeners that have been added to be notified before an op is sent to the server. */
  async beforeSendOp(collection: string, docId: string): Promise<void> {
    for (const listener of this.beforeSendOpListeners) {
      await listener(collection, docId);
    }
  }
}

/** The actions of the server's replies to a fetch or subscribe of a single doc. A reply's data is the doc's snapshot. */
const SNAPSHOT_REPLY_ACTIONS: string[] = ['f', 's'];
/** The actions of the server's replies to a bulk fetch or subscribe. A reply's data maps doc ids to snapshots. */
const BULK_SNAPSHOT_REPLY_ACTIONS: string[] = ['bf', 'bs'];

/**
 * The fields of a ShareDB Doc that hold the doc's loaded state. The Doc typings declare them read-only. Assigning a Doc
 * to this type makes them writable without a type assertion, because TypeScript does not check read-only fields when
 * assigning.
 */
interface DocLoadedState {
  type: OTType | null;
  data: unknown;
  version: number | null;
}

/**
 * This is a ShareDB implementation of the real-time document adapter interface.
 */
export class SharedbRealtimeDocAdapter implements RealtimeDocAdapter {
  readonly idle$: Observable<void>;
  readonly create$: Observable<void>;
  readonly delete$: Observable<void>;
  readonly changes$: Observable<any>;
  readonly remoteChanges$: Observable<any>;

  /**
   * Emits when the doc's data has been replaced by the current snapshot from the server, and the snapshot is of an
   * existing (not deleted) doc.
   */
  private readonly reloaded$ = new Subject<void>();
  /**
   * Emits when the doc's data has been replaced by the current snapshot from the server, and the snapshot is of a deleted
   * doc. ShareDB client emits 'del' only when it applies a delete op, not when it loads the snapshot of a deleted doc.
   */
  private readonly reloadedAsDeleted$ = new Subject<void>();
  private reloadPromise?: Promise<void>;

  constructor(private readonly doc: Doc) {
    this.idle$ = fromEvent(this.doc, 'no write pending').pipe(map(() => undefined));
    this.create$ = merge(fromEvent(this.doc, 'create'), this.reloaded$).pipe(map(() => undefined));
    this.delete$ = merge(fromEvent(this.doc, 'del'), this.reloadedAsDeleted$).pipe(map(() => undefined));
    this.changes$ = fromEvent<[any, any]>(this.doc, 'op').pipe(map(([ops]) => ops));
    this.remoteChanges$ = fromEvent<[any, any]>(this.doc, 'op').pipe(
      filter(([, source]) => !source),
      map(([ops]) => ops)
    );
    // ShareDB emits an error from the doc when no callback is waiting for the request that failed, as when it
    // resubscribes the doc after reconnecting. Without a listener, ShareDB's emitter throws the error instead.
    this.doc.on('error', (err: unknown) => {
      if (!SharedbRealtimeDocAdapter.isCatchUpVersionTooOldError(err)) {
        throw err;
      }
      void this.handleRefusedCatchUp();
    });
  }

  get id(): string {
    return this.doc.id;
  }

  get data(): any {
    return this.doc.data;
  }

  get version(): number {
    return this.doc.version;
  }

  get type(): OTType {
    return this.doc.type;
  }

  get subscribed(): boolean {
    return this.doc.subscribed;
  }

  get collection(): string {
    return this.doc.collection;
  }

  get channelPresence(): Presence {
    return this.doc.connection.getPresence(`${this.collection}:${this.id}`);
  }

  get docPresence(): Presence {
    return this.doc.connection.getDocPresence(this.collection, this.id);
  }

  /**
   * Returns the pending ops for the document. This includes the inflight op if it exists. This is used to save the
   * pending ops to IndexedDB so they can be sent to the server when the connection is restored.
   */
  get pendingOps(): any[] {
    let pendingOps: any[] = [];
    if (this.doc.hasWritePending()) {
      pendingOps = this.doc.pendingOps.slice();

      if (this.doc.inflightOp != null && this.doc.inflightOp.op != null) {
        // If the inflight op does not already have the src set, provide the connection id as the src.
        // This doesn't modify ShareDB's copy of the op, but it ensures that when the pending ops are saved to IndexedDB
        // the src is set, even though ShareDB hasn't set it yet at this point. See documentation for
        // ShareDBWebsocketAdapter for more details.
        pendingOps.unshift({ src: this.doc.connection.id, ...this.doc.inflightOp });
      }
    }
    return pendingOps;
  }

  get submitSource(): boolean {
    return this.doc.submitSource;
  }

  set submitSource(value: boolean) {
    this.doc.submitSource = value;
  }

  create(data: any, type?: string): Promise<void> {
    return new Promise((resolve, reject) => {
      this.doc.create(data, type, undefined, err => {
        if (err != null) {
          reject(err);
        } else {
          resolve();
        }
      });
    });
  }

  async fetch(): Promise<void> {
    try {
      await this.requestFetch();
    } catch (err) {
      if (!SharedbRealtimeDocAdapter.isCatchUpVersionTooOldError(err)) {
        throw err;
      }
      await this.handleRefusedCatchUp();
    }
  }

  ingestSnapshot(snapshot: Snapshot): Promise<void> {
    return new Promise((resolve, reject) => {
      this.doc.ingestSnapshot(snapshot, err => {
        if (err != null) {
          reject(err);
        } else {
          resolve();
        }
      });
    });
  }

  async subscribe(): Promise<void> {
    try {
      await this.requestSubscribe();
    } catch (err) {
      if (!SharedbRealtimeDocAdapter.isCatchUpVersionTooOldError(err)) {
        throw err;
      }
      await this.handleRefusedCatchUp();
    }
  }

  submitOp(op: any, source?: any): Promise<void> {
    return new Promise((resolve, reject) => {
      const options: any = {};
      if (source != null) {
        options.source = source;
      }
      this.doc.submitOp(op, options, err => {
        if (err != null) {
          reject(err);
        } else {
          resolve();
        }
      });
    });
  }

  exists(): Promise<boolean> {
    return new Promise((resolve, reject) => {
      const query = this.doc.connection.createFetchQuery(
        this.doc.collection,
        { _id: this.id, $limit: 1, $count: { applySkipLimit: true } },
        {},
        err => {
          if (err != null) {
            reject(err);
          } else {
            resolve(query.extra === 1);
          }
        }
      );
    });
  }

  delete(): Promise<void> {
    return new Promise((resolve, reject) => {
      this.doc.del({}, err => {
        if (err != null) {
          reject(err);
        } else {
          resolve();
        }
      });
    });
  }

  updatePendingOps(ops: any[]): void {
    this.doc.pendingOps.push(
      ...ops.map(component => {
        const data = { op: component.op, type: this.doc.type, callbacks: [] };
        if (component.hasOwnProperty('src')) data['src'] = component.src;
        if (component.hasOwnProperty('seq')) data['seq'] = component.seq;
        if (component.hasOwnProperty('source')) data['source'] = component.source;
        return data;
      })
    );
    this.doc.flush();
  }

  pause(): void {
    this.doc.pause();
  }

  resume(): void {
    this.doc.resume();
  }

  previousSnapshot(): Promise<DataSnapshot> {
    return new Promise((resolve, reject) => {
      this.doc.connection.fetchSnapshot(
        this.doc.collection,
        this.doc.id,
        Math.max(0, this.doc.version - 1),
        (err, snapshot) => {
          if (err) {
            reject();
          } else {
            resolve(snapshot as DataSnapshot);
          }
        }
      );
    });
  }

  destroy(): Promise<void> {
    return new Promise((resolve, reject) => {
      this.doc.destroy(err => {
        if (err != null) {
          reject(err);
        } else {
          resolve();
        }
      });
    });
  }

  private static isCatchUpVersionTooOldError(err: unknown): boolean {
    return hasPropWithValue(err, 'code', CATCH_UP_VERSION_TOO_OLD_ERROR_CODE);
  }

  /**
   * Brings the doc up to date after the server refused to catch it up with ops from the version the doc holds, because
   * that version is too old.
   */
  private handleRefusedCatchUp(): Promise<void> {
    this.reloadPromise ??= this.bringUpToDate().finally(() => (this.reloadPromise = undefined));
    return this.reloadPromise;
  }

  /**
   * Brings the doc up to date in one of two ways, and subscribes to or fetches the doc as the refused request did:
   * - When the doc has no pending ops, gets the doc's current snapshot and replaces the doc's data with the snapshot.
   *   The doc keeps its data until the snapshot arrives, so if getting the snapshot fails, the doc is left as it was.
   *   When the snapshot is of a deleted doc, reports the doc deleted rather than recreated.
   * - When the doc has pending ops (such as offline edits), waits for the server to send catch-up ops and acknowledge
   *   the pending ops.
   */
  private async bringUpToDate(): Promise<void> {
    const wantSubscribe: boolean = this.doc.wantSubscribe;
    while (!this.doc.hasWritePending()) {
      try {
        if (await this.requestCurrentSnapshot(wantSubscribe)) {
          if (this.doc.type == null) {
            // The doc was deleted on the server.
            this.reloadedAsDeleted$.next();
          } else {
            this.reloaded$.next();
          }
        }
        return;
      } catch (err) {
        if (!SharedbRealtimeDocAdapter.isCatchUpVersionTooOldError(err)) {
          throw err;
        }
        // The ShareDB server refused again, because ShareDB client sent a request naming the doc's version rather than
        // naming no version. ShareDB client does that in three cases:
        // - A subscribe or fetch of the doc was already in flight. (ShareDB does not send a second identical request,
        //   and gives it the first request's answer.)
        // - The connection dropped, and ShareDB client resent the request after reconnecting.
        // - The user edited the doc while waiting for the snapshot, so ShareDB fetched the ops since the doc's version
        //   rather than ingesting the snapshot.
        // So ask again, unless the doc now has pending ops (then the loop ends, and the code below waits for them).
      }
    }

    // Wait for the pending ops to be acknowledged by ShareDB server.
    await firstValueFrom(this.idle$);
    // ShareDB server sent catch-up ops and acknowledged the pending ops we sent, at which point the doc is caught up or
    // recent enough to be caught up. A fetch here is retained for symmetry, but is likely not necessary at this point.
    await (wantSubscribe ? this.requestSubscribe() : this.requestFetch());
  }

  /**
   * Subscribes to or fetches the doc, asking the server for the doc's current snapshot (rather than for the ops since
   * the version the doc holds). Returns whether the doc's data was replaced.
   *
   * The doc keeps its data until the snapshot arrives, so the data can still be read and edited meanwhile. The doc's
   * data is not replaced if the user edited the doc while waiting for the snapshot.
   */
  private async requestCurrentSnapshot(wantSubscribe: boolean): Promise<boolean> {
    // Whether the doc's data was replaced by the snapshot.
    let replaced: boolean = false;

    // Prepare to process responses from ShareDB server once we make our request.
    const onReceive = (received: { data: unknown }): void => {
      // ShareDB client is about to handle a message.

      const snapshotVersion: number | undefined = this.snapshotVersionInReply(received.data);
      if (snapshotVersion == null) {
        // The message is not a snapshot of this doc.
        return;
      }
      if (this.doc.hasWritePending()) {
        // The user edited the doc while waiting. Rather than ingesting the snapshot, ShareDB client will
        // ask the server for the ops since the doc's version.
        return;
      }
      if (this.doc.version != null && snapshotVersion <= this.doc.version) {
        // The doc is already at the snapshot's version or newer. ShareDB client will ignore the snapshot.
        return;
      }

      // The received message contains a snapshot, and we have no writes pending. Make ShareDB client ingest the
      // snapshot in the message it is about to handle, by clearing the doc's loaded state.
      const loadedState: DocLoadedState = this.doc;
      loadedState.type = null;
      loadedState.data = undefined;
      loadedState.version = null;
      // The doc's data will be replaced by the snapshot data.
      replaced = true;
    };

    const connection: Connection = this.doc.connection;
    // The connection emits 'receive' with each message from ShareDB server, just before ShareDB client handles the
    // message. Start listening.
    connection.on('receive', onReceive);

    try {
      const loadedState: DocLoadedState = this.doc;
      const docVersion: number | null = loadedState.version;
      // Temporarily clear the doc version to cause ShareDB server to answer with a snapshot rather than catch-up ops.
      loadedState.version = null;
      // Request the snapshot.
      // Note that if the frontend is not connected or there is another subscribe or fetch of the doc in flight, ShareDB
      // client will send this request later. By then it will likely include the doc version, the server may refuse
      // again if too old, and we will get back to this point.
      const request: Promise<void> = wantSubscribe ? this.requestSubscribe() : this.requestFetch();
      loadedState.version = docVersion;
      await request;
    } finally {
      connection.off('receive', onReceive);
    }
    return replaced;
  }

  /** Returns the version of the snapshot of this doc in a message from the server, if the message has one. */
  private snapshotVersionInReply(message: unknown): number | undefined {
    if (!hasPropWithValue(message, 'c', this.collection) || !hasObjectProp(message, 'data')) {
      return undefined;
    }
    let snapshot: unknown;
    if (SNAPSHOT_REPLY_ACTIONS.some(action => hasPropWithValue(message, 'a', action))) {
      snapshot = hasPropWithValue(message, 'd', this.id) ? message.data : undefined;
    } else if (BULK_SNAPSHOT_REPLY_ACTIONS.some(action => hasPropWithValue(message, 'a', action))) {
      snapshot = hasProp(message.data, this.id) ? message.data[this.id] : undefined;
    }
    return hasNumberProp(snapshot, 'v') ? snapshot.v : undefined;
  }

  private requestFetch(): Promise<void> {
    return new Promise((resolve, reject) => {
      this.doc.fetch(err => {
        if (err != null) {
          reject(err);
        } else {
          resolve();
        }
      });
    });
  }

  private requestSubscribe(): Promise<void> {
    return new Promise((resolve, reject) => {
      this.doc.subscribe(err => {
        if (err != null) {
          reject(err);
        } else {
          resolve();
        }
      });
    });
  }
}

export class SharedbRealtimeQueryAdapter implements RealtimeQueryAdapter {
  private _ready$ = new Subject<void>();
  private _remoteChanges$ = new Subject<void>();
  private resultsQuery?: Query;
  private unpagedCountQuery?: Query;
  private _ready: boolean = false;

  constructor(
    private readonly conn: Connection,
    public readonly collection: string,
    public readonly parameters: QueryParameters
  ) {}

  get subscribed(): boolean {
    return this.resultsQuery != null && this.resultsQuery.action === 'qs';
  }

  get ready(): boolean {
    return this._ready;
  }

  get ready$(): Observable<void> {
    return this._ready$;
  }

  get remoteChanges$(): Observable<void> {
    return this._remoteChanges$;
  }

  get docIds(): string[] {
    return this.resultsQuery != null ? this.resultsQuery.results.map(d => d.id) : [];
  }

  get count(): number {
    if (this.resultsQuery == null) {
      return 0;
    }
    if (this.resultsQuery.extra != null) {
      return this.resultsQuery.extra;
    }
    return this.resultsQuery.results.length;
  }

  get unpagedCount(): number {
    if (this.resultsQuery == null) {
      return 0;
    }
    if (this.unpagedCountQuery != null && this.unpagedCountQuery.extra != null) {
      return this.unpagedCountQuery.extra;
    }
    return this.resultsQuery.results.length;
  }

  async fetch(): Promise<void> {
    const resultsQueryPromise = new Promise<void>((resolve, reject) => {
      this.resultsQuery = this.conn.createFetchQuery(this.collection, this.parameters, {}, err => {
        if (err != null) {
          reject(err);
        } else {
          resolve();
        }
      });
    });
    if (this.parameters.$skip != null || this.parameters.$limit != null) {
      const unpagedCountParameters = cloneDeep(this.parameters) as any;
      unpagedCountParameters.$count = { applySkipLimit: false };
      unpagedCountParameters.$limit = undefined;
      unpagedCountParameters.$skip = undefined;
      const unpagedCountQueryPromise = new Promise<void>((resolve, reject) => {
        this.unpagedCountQuery = this.conn.createFetchQuery(this.collection, unpagedCountParameters, {}, err => {
          if (err != null) {
            reject(err);
          } else {
            resolve();
          }
        });
      });
      this.setupListeners();
      await Promise.all([resultsQueryPromise, unpagedCountQueryPromise]);
    } else {
      this.setupListeners();
      await resultsQueryPromise;
    }
  }

  subscribe(initialDocIds: string[] = []): void {
    const results = initialDocIds.map(docId => this.conn.get(this.collection, docId));
    this.resultsQuery = this.conn.createSubscribeQuery(this.collection, this.parameters, { results });
    if (this.parameters.$skip != null || this.parameters.$limit != null) {
      const unpagedCountParameters = cloneDeep(this.parameters) as any;
      unpagedCountParameters.$count = { applySkipLimit: false };
      this.unpagedCountQuery = this.conn.createSubscribeQuery(this.collection, unpagedCountParameters);
    }
    this.setupListeners();
  }

  destroy(): void {
    if (this.resultsQuery != null) {
      this.resultsQuery.destroy();
    }
    if (this.unpagedCountQuery != null) {
      this.unpagedCountQuery.destroy();
    }
  }

  private setupListeners(): void {
    if (this.resultsQuery == null) {
      return;
    }

    this.resultsQuery.on('ready', () => {
      if (this.unpagedCountQuery == null || this.unpagedCountQuery.ready) {
        this._ready = true;
        this._ready$.next();
      }
    });
    this.resultsQuery.on('changed', () => {
      if (this._ready) {
        this._remoteChanges$.next();
      }
    });
    this.resultsQuery.on('extra', () => {
      if (this._ready) {
        this._remoteChanges$.next();
      }
    });
    if (this.unpagedCountQuery != null) {
      this.unpagedCountQuery.on('ready', () => {
        if (this.resultsQuery != null && this.resultsQuery.ready) {
          this._ready = true;
          this._ready$.next();
        }
      });
    }
  }
}
