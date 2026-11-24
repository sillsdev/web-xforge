import { EventEmitter } from 'events';
import WS from 'ws';
import { ClientRequest, Op, RawOp, Snapshot } from './common';

export {
  AddNumOp,
  ListDeleteOp,
  ListInsertOp,
  ListMoveOp,
  ListReplaceOp,
  ObjectDeleteOp,
  ObjectInsertOp,
  ObjectReplaceOp,
  Op,
  Path,
  RawOp,
  StringDeleteOp,
  StringInsertOp,
  SubtypeOp
} from './common';

export class Connection extends EventEmitter {
  state: 'connecting' | 'connected' | 'disconnected' | 'closed' | 'stopped';
  constructor(ws: WebSocket | WS);
  close(): void;
  get(collectionName: string, documentID: string): Doc;
  createFetchQuery(
    collectionName: string,
    query: any,
    options: { results?: Query[] },
    callback: (err: Error, results: any) => any
  ): Query;
  createSubscribeQuery(
    collectionName: string,
    query: any,
    options: { results?: Query[] },
    callback: (err: Error, results: any) => any
  ): Query;
  fetchSnapshot(
    collectionName: string,
    documentID: string,
    version: number | null,
    callback: (err: Error, snapshot: Snapshot) => void
  ): void;
  fetchSnapshotByTimestamp(
    collectionName: string,
    documentID: string,
    timestamp: number | null,
    callback: (err: Error, snapshot: Snapshot) => void
  ): void;

  /**
   * Holds back the fetch, subscribe and unsubscribe requests of docs until endBulk, which sends each kind of request
   * for a collection as one bulk request (or as a single request when only one doc is in it).
   */
  startBulk(): void;
  endBulk(): void;
  sendOp(doc: Doc, op: RawOp): void;
  _addDoc(doc: Doc): void;
  send(message: ClientRequest): void;
}

export type OTType = 'ot-text' | 'ot-json0' | 'ot-text-tp2' | 'rich-text';
export interface Error {
  code: number;
  message: string;
}

export interface ShareDBSourceOptions {
  source?: boolean | any;
}

export class Doc extends EventEmitter {
  type: any;
  id: string;
  data: any;
  version: number;
  collection: string;
  submitSource: boolean;
  /** Whether the server has confirmed a subscription to the doc. Set false again on disconnection. */
  subscribed: boolean;
  fetch: (callback: (err: Error) => void) => void;
  subscribe: (callback: (err: Error) => void) => void;

  on(event: 'load' | 'no write pending' | 'nothing pending', callback: () => void): this;
  on(event: 'create', callback: (source: boolean | any) => void): this;
  on(event: 'op' | 'before op', callback: (ops: Op[], source: boolean | any) => void): this;
  on(event: 'del', callback: (data: any, source: boolean | any) => void): this;
  on(event: 'error', callback: (err: Error) => void): this;

  addListener(event: 'load' | 'no write pending' | 'nothing pending', callback: () => void): this;
  addListener(event: 'create', callback: (source: boolean | any) => void): this;
  addListener(event: 'op' | 'before op', callback: (ops: Op[], source: boolean | any) => void): this;
  addListener(event: 'del', callback: (data: any, source: boolean | any) => void): this;
  addListener(event: 'error', callback: (err: Error) => void): this;

  ingestSnapshot(snapshot: Snapshot, callback: (err: Error) => void): void;
  destroy(): void;
  create(data: any, callback?: (err: Error) => void): void;
  create(data: any, type?: OTType, callback?: (err: Error) => void): void;
  create(data: any, type?: OTType, options?: ShareDBSourceOptions, callback?: (err: Error) => void): void;
  submitOp(data: ReadonlyArray<Op>, options?: ShareDBSourceOptions, callback?: (err: Error) => void): void;
  del(options: ShareDBSourceOptions, callback: (err: Error) => void): void;
  whenNothingPending(callback: (err: Error) => void): void;

  _submit(op: RawOp, source: any, callback: (err: Error) => void): void;
}

export type QueryEvent = 'ready' | 'error' | 'changed' | 'insert' | 'move' | 'remove' | 'extra';
export class Query extends EventEmitter {
  ready: boolean;
  results: Doc[];
  extra: any;
  on(event: QueryEvent, callback: (...args: any[]) => any): this;
  addListener(event: QueryEvent, callback: (...args: any[]) => any): this;
  removeListener(event: QueryEvent, listener: (...args: any[]) => any): this;
  destroy(): void;
}
