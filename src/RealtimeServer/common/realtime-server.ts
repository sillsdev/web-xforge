import Ajv from 'ajv';
import ajvBsonType from 'ajv-bsontype';
import { Collection, Db, Document } from 'mongodb';
import ShareDB from 'sharedb';
import shareDBAccess from 'sharedb-access';
import type ShareDbMongo from 'sharedb-mongo';
import { Connection, Doc, RawOp } from 'sharedb/lib/client';
import { ActivityLogger } from './activity-logger';
import { CATCH_UP_VERSION_TOO_OLD_ERROR_CODE } from './catch-up-errors';
import { ConnectSession } from './connect-session';
import { Project } from './models/project';
import { SchemaProperties, ValidationSchema } from './models/validation-schema';
import { ResourceMonitor, sizeof } from './resource-monitor';
import { SchemaVersionRepository } from './schema-version-repository';
import { DocService } from './services/doc-service';
import { createFetchQuery, docFetch } from './utils/sharedb-utils';

export const XF_USER_ID_CLAIM = 'http://xforge.org/userid';
export const XF_ROLE_CLAIM = 'http://xforge.org/role';

const DAY_MS: number = 24 * 60 * 60 * 1000;

/** The actions sent by `Connection.fetchSnapshot` (`nf`, by version) and `fetchSnapshotByTimestamp` (`nt`). */
const SNAPSHOT_REQUEST_ACTIONS: string[] = ['nf', 'nt'];

/**
 * The only operators a query may use. The read rules see nothing but the snapshots a query produces, so an
 * operator that answers some other way, as `$distinct` and `$explain` do, bypasses them entirely. Allowing a fixed
 * list rather than refusing a known list means an operator MongoDB or sharedb-mongo adds later is refused until
 * someone decides it is safe. To add one, check that MongoDB answers it with matching documents and nothing more.
 * The list holds only the operators the frontend's queries use, which also cover the backend's.
 */
const CURSOR_QUERY_OPERATORS: Set<string> = new Set(['$sort', '$limit', '$skip', '$count']);
const LOGICAL_QUERY_OPERATORS: Set<string> = new Set(['$or', '$and']);
const FIELD_QUERY_OPERATORS: Set<string> = new Set([
  '$ne',
  '$gt',
  '$gte',
  '$lt',
  '$in',
  '$regex',
  '$options',
  '$not',
  '$elemMatch'
]);

/**
 * Returns the first operator in a query that is not allowed, or undefined when every operator is. Each element
 * of a logical operator is itself a query; a field condition holds field operators, which can nest.
 */
export function findDisallowedQueryOperator(query: unknown): string | undefined {
  if (query == null || typeof query !== 'object' || Array.isArray(query)) {
    return undefined;
  }
  for (const [key, value] of Object.entries(query)) {
    if (!key.startsWith('$')) {
      const disallowed: string | undefined = findDisallowedFieldOperator(value);
      if (disallowed != null) {
        return disallowed;
      }
    } else if (LOGICAL_QUERY_OPERATORS.has(key)) {
      if (!Array.isArray(value)) {
        return key;
      }
      for (const subQuery of value) {
        const disallowed: string | undefined = findDisallowedQueryOperator(subQuery);
        if (disallowed != null) {
          return disallowed;
        }
      }
    } else if (!CURSOR_QUERY_OPERATORS.has(key)) {
      return key;
    }
  }
  return undefined;
}

/** The field-condition half of findDisallowedQueryOperator. */
function findDisallowedFieldOperator(condition: unknown): string | undefined {
  if (condition == null || typeof condition !== 'object') {
    return undefined;
  }
  if (Array.isArray(condition)) {
    for (const element of condition) {
      const disallowed: string | undefined = findDisallowedFieldOperator(element);
      if (disallowed != null) {
        return disallowed;
      }
    }
    return undefined;
  }
  for (const [key, value] of Object.entries(condition)) {
    if (key.startsWith('$') && !FIELD_QUERY_OPERATORS.has(key)) {
      return key;
    }
    const disallowed: string | undefined = findDisallowedFieldOperator(value);
    if (disallowed != null) {
      return disallowed;
    }
  }
  return undefined;
}

/** The keys of a doc ID existence query. See isDocIdExistenceQuery. */
const DOC_ID_EXISTENCE_QUERY_KEYS: Set<string> = new Set(['_id', '$limit', '$count']);

/**
 * Whether a query is the check the frontend sends to find out whether the doc with a given ID exists:
 * `{ _id: <string>, $limit: 1, $count: { applySkipLimit: true } }`, with nothing else. It sends this for a doc loaded
 * from its offline store, to find out whether the doc was deleted while the client was away (RealtimeDoc.checkExists).
 * It answers with a count of 0 or 1 and no snapshots.
 */
export function isDocIdExistenceQuery(query: unknown): boolean {
  if (query == null || typeof query !== 'object' || Array.isArray(query)) {
    return false;
  }
  const keys: string[] = Object.keys(query);
  if (keys.length !== DOC_ID_EXISTENCE_QUERY_KEYS.size || !keys.every(key => DOC_ID_EXISTENCE_QUERY_KEYS.has(key))) {
    return false;
  }
  const { _id: id, $limit: limit, $count: count } = query as Record<string, unknown>;
  if (typeof id !== 'string' || limit !== 1 || count == null || typeof count !== 'object' || Array.isArray(count)) {
    return false;
  }
  const countKeys: string[] = Object.keys(count);
  return (
    countKeys.length === 1 &&
    countKeys[0] === 'applySkipLimit' &&
    (count as Record<string, unknown>).applySkipLimit === true
  );
}

/** Single-doc actions that, given a version, catch the doc up with the ops committed since that version. */
const CATCH_UP_DOC_ACTIONS: string[] = ['s', 'f'];
/** Bulk actions that, given a map of doc id to version, catch each doc up with the ops committed since its version. */
const CATCH_UP_BULK_ACTIONS: string[] = ['bs', 'bf'];

/** A client's request to catch docs up with the ops committed since the versions the client holds. */
interface CatchUpRequest {
  action: string;
  collection: string;
  /** The version each doc is to be caught up from, keyed by doc id. */
  versions: Map<string, number>;
  /** A bulk request's own map of doc id to version. A doc deleted from this map is taken out of the request. */
  bulkVersions?: Record<string, unknown>;
}

/**
 * Returns the docs that a request asks to have caught up with ops, and the version each is to be caught up from.
 * Returns undefined for a request that does not ask for ops, such as a subscribe or fetch without a version, which is
 * answered with the doc's current snapshot.
 */
function parseCatchUpRequest(request: unknown): CatchUpRequest | undefined {
  if (!isRecord(request)) {
    return undefined;
  }
  const { a: action, c: collection, d: id, v: version, b: bulk } = request;
  if (typeof action !== 'string' || typeof collection !== 'string') {
    return undefined;
  }
  // Single-doc request
  if (CATCH_UP_DOC_ACTIONS.includes(action) && typeof id === 'string' && typeof version === 'number') {
    return { action: action, collection: collection, versions: new Map([[id, version]]) };
  }
  if (CATCH_UP_BULK_ACTIONS.includes(action)) {
    return parseBulkCatchUpRequest(action, collection, bulk);
  }
  return undefined;
}

/**
 * Returns the docs that a bulk request asks to have caught up with ops, and the version each is to be caught up from,
 * as parseCatchUpRequest does for any request.
 */
function parseBulkCatchUpRequest(action: string, collection: string, bulk: unknown): CatchUpRequest | undefined {
  // If `bulk` is an Array, the request is wanting snapshots for the doc ids, not caught up with ops.
  if (Array.isArray(bulk)) {
    return undefined;
  }
  // A map of doc id to version asks for each doc to be caught up from its version.
  if (isRecord(bulk)) {
    const versions = new Map<string, number>();
    for (const [docId, version] of Object.entries(bulk)) {
      if (typeof version === 'number') {
        versions.set(docId, version);
      } else if (version == null) {
        // ShareDB server reads a version of null in the map as version 0, which would mean it would need to send every
        // op of the doc. (ShareDB client never sends a null version in a map, but another client could.)
        versions.set(docId, 0);
      }
    }
    return versions.size > 0
      ? { action: action, collection: collection, versions: versions, bulkVersions: bulk }
      : undefined;
  }
  return undefined;
}

function isRecord(value: unknown): value is Record<string, unknown> {
  return value != null && typeof value === 'object' && !Array.isArray(value);
}

/**
 * A database adapter that gives access to the MongoDB collection holding a ShareDB collection's ops, as sharedb-mongo
 * does. The database is recognized by having that method, rather than by being a ShareDbMongo, so that the tests' memory
 * database can stand in for sharedb-mongo (see OpCollectionDB in test-utils).
 */
type OpCollectionSource = Pick<ShareDbMongo, 'getOpCollection'>;

function isOpCollectionSource(db: unknown): db is OpCollectionSource {
  return db != null && typeof db === 'object' && 'getOpCollection' in db && typeof db.getOpCollection === 'function';
}

/**
 * Decides whether a client may run a query. `query` is the query as the client sent it, which the rule may inspect,
 * for example to check which project it is limited to.
 */
export type QueryRule = (query: unknown, session: ConnectSession) => boolean | Promise<boolean>;

export type RealtimeServerConstructor = new (
  siteId: string,
  migrationsDisabled: boolean,
  dataValidationDisabled: boolean,
  db: ShareDB.DB,
  schemaVersions: SchemaVersionRepository,
  milestoneDb?: ShareDB.MilestoneDB
) => RealtimeServer;

/**
 * This class extends the ShareDB connection class to preserve the migration version property in the request.
 */
class MigrationConnection extends Connection {
  sendOp(doc: Doc, op: RawOp): void {
    this._addDoc(doc);
    const message: any = {
      a: 'op',
      c: doc.collection,
      d: doc.id,
      v: doc.version,
      src: op.src,
      seq: op.seq
    };
    if (op.op != null) {
      message.op = op.op;
    }
    if (op.create != null) {
      message.create = op.create;
    }
    if (op.del != null) {
      message.del = op.del;
    }
    if (op.mv != null) {
      message.mv = op.mv;
    }
    if (doc.submitSource && op.source != null) {
      message.x = { source: op.source };
    }
    this.send(message);
  }
}

/**
 * This class extends the ShareDB agent class to preserve the migration version property from the request.
 * Note: Because this overrides behavior of ShareDB.Agent, when there are changes to ShareDB.Agent
 * this class may need to be updated.
 */
class MigrationAgent extends ShareDB.Agent {
  _handleMessage(request: any, callback: any): void {
    if (request.a === 'op') {
      const errMessage = this._checkRequest(request);
      if (errMessage != null) {
        callback({ code: 4000, message: errMessage });
        return;
      }

      // src can be provided if it is not the same as the current agent,
      // such as a resubmission after a reconnect, but it usually isn't needed
      const src = request.src || this._src();
      // c, d, and m arguments are intentionally undefined. These are set later
      const op: any = {
        src,
        seq: request.seq,
        v: request.v,
        mv: request.mv,
        x: request.x,
        c: undefined,
        d: undefined,
        m: undefined
      };
      if (request.op != null) {
        op.op = request.op;
      } else if (request.create != null) {
        op.create = request.create;
      } else if (request.del != null) {
        op.del = request.del;
      } else {
        callback({ code: 4000, message: 'Invalid op message' });
        return;
      }
      this._submit(request.c, request.d, op, callback);
    } else {
      super._handleMessage(request, callback);
    }
  }
}

/**
 * Picks out the identifiers in a request received from a client over the ShareDB protocol.
 *
 * A request carries at most one id in `id` and one sequence number in `seq`, but what each means depends on the kind
 * of request: an op's sequence number, a query's id, the id a reconnecting client is asking to keep, or a presence
 * update's own id and sequence. Reporting them under a single name would mix those together, so each is named for the
 * kind of request it came from. Presence contributes none, its ids identifying nothing outside the presence exchange.
 */
export function identifiersInClientRequest(request: Record<string, any>): {
  opSeq?: number;
  queryId?: string;
  srcClientId?: string;
} {
  switch (request.a) {
    case 'op':
      return { opSeq: request.seq };
    case 'qf':
    case 'qs':
    case 'qu':
      return { queryId: request.id };
    case 'hs':
      // Absent when a client connects for the first time, having no earlier id to keep.
      return { srcClientId: request.id ?? undefined };
    default:
      return {};
  }
}

/* eslint-disable @typescript-eslint/no-unsafe-declaration-merging */
// We merge these two declarations, as we want to extend two classes
export interface RealtimeServer extends ShareDB, shareDBAccess.AccessControlBackend {}

/**
 * This class represents the real-time server. It extends ShareDB and adds support for migrations and access control. Connections are handled from frontend clients, from the dotnet process, and from itself (defaultConnection). See also an API for dotnet in `RealtimeServer/common/index.ts`.
 */
export class RealtimeServer extends ShareDB {
  /* eslint-enable @typescript-eslint/no-unsafe-declaration-merging */
  private readonly docServices = new Map<string, DocService>();
  /**
   * For each connection, the docs that the connection may catch up once from a version, however old the version, keyed
   * by collection and doc id (see allowCatchUpForResentOp).
   */
  private readonly allowedCatchUpVersions = new WeakMap<ShareDB.Agent, Map<string, number>>();
  /** Keyed by the name a client addresses, which is a collection or a projection. See allowQuery. */
  private readonly queryRules = new Map<string, QueryRule>();
  private defaultConnection?: Connection;

  constructor(
    private readonly siteId: string,
    readonly migrationsDisabled: boolean,
    readonly dataValidationDisabled: boolean,
    docServices: DocService[],
    private readonly projectsCollection: string,
    readonly db: ShareDB.DB,
    private readonly schemaVersions: SchemaVersionRepository,
    milestoneDb?: ShareDB.MilestoneDB
  ) {
    super({
      db,
      milestoneDb,
      presence: true,
      disableDocAction: true,
      disableSpaceDelimitedActions: true,
      doNotForwardSendPresenceErrorsToClient: true
    });
    shareDBAccess(this);

    this.use('connect', (context, done) => {
      context.stream.checkServerAccess = true;
      this.setConnectSession(context)
        .then(() => done())
        .catch(err => {
          ActivityLogger.instance.log('connectionRejected', { errorMessage: `${err}` });
          done(err);
        });
    });

    // Report what a client asks for. Registered before the checks below so that a request they refuse is described
    // here as well: requestRefused says only which collection and why, while this says what was actually asked, such
    // as the doc, query or presence channel named.
    this.use('receive', (context, next) => {
      if (ActivityLogger.instance.enabled) {
        RealtimeServer.logClientRequest(context);
      }
      next();
    });

    // Checks every message that names a collection before ShareDB acts on it.
    this.use('receive', (context, done) => {
      const request: any = context.data;
      const session: ConnectSession | undefined = context.agent?.connectSession;
      const collection: unknown = request?.c;
      if (session == null) {
        // Should not happen. ShareDB only begins reading a connection's messages once the connect middleware has
        // finished, which is where the session is set.
        const reason = '403: Request arrived without a connection session.';
        RealtimeServer.logRequestRefused(
          context.agent,
          typeof collection === 'string' ? collection : undefined,
          reason
        );
        done(reason);
      } else if (typeof collection !== 'string') {
        done();
      } else if (!this.docServices.has(collection) && this.projections[collection] == null) {
        // ShareDB would pass any name on to the database, where the read rules cannot help because they only see the
        // snapshots a request produces. The collections kept out of ShareDB on purpose, such as the secrets, stay out.
        const reason = `403: Unknown collection: ${collection}`;
        RealtimeServer.logRequestRefused(context.agent, collection, reason);
        done(reason);
      } else if (SNAPSHOT_REQUEST_ACTIONS.includes(request.a)) {
        // A snapshot request can read any past version of a doc. For a projection it answers with the whole backing
        // document: ShareDB fetches it without the projection's field list and then skips its own projection step,
        // because sharedb-mongo declares that it projects snapshots itself (Backend.fetchSnapshot and
        // fetchSnapshotByTimestamp). The read rules cannot help with either: they decide whether the user may read the
        // document now, not which versions or properties they may see.
        const isServerRequestForCollection: boolean = session.isServer && this.docServices.has(collection);
        // The translate editor fetches a note thread's previous version when undoing.
        const isNoteThreadVersionRequest: boolean = request.a === 'nf' && collection === 'note_threads';
        if (isServerRequestForCollection || isNoteThreadVersionRequest) {
          done();
        } else {
          const reason = `403: Snapshot request ${request.a} is not allowed for collection: ${collection}`;
          RealtimeServer.logRequestRefused(context.agent, collection, reason);
          done(reason);
        }
      } else {
        done();
      }
    });

    this.use('receive', (context, done) => {
      this.refuseCatchUpsTooOld(context).then(
        error => done(error),
        err => done(err)
      );
    });

    this.use('reply', (context, next) => {
      this.allowCatchUpForResentOp(context);
      next();
    });

    this.use('query', (context, done) => {
      const session: ConnectSession | undefined = context.agent?.connectSession;
      const disallowed: string | undefined = findDisallowedQueryOperator(context.query);
      if (disallowed != null) {
        const reason = `403: Query operator is not allowed: ${disallowed}`;
        RealtimeServer.logRequestRefused(context.agent, context.index, reason);
        done(reason);
      } else if (session == null) {
        // Whether a query is allowed cannot be decided without knowing who is asking, and the rules are given the
        // session to decide with.
        const reason = '403: Query arrived without a connection session.';
        RealtimeServer.logRequestRefused(context.agent, context.index, reason);
        done(reason);
      } else if (session.isServer || isDocIdExistenceQuery(context.query)) {
        // The existence check is not up to the query rules, because the client sends it for a doc of any collection it
        // subscribes to. Clients still in use send it, so refusing it would break them.
        done();
      } else {
        // context.index is the name the client addressed, so a projection is checked by its own rule rather than
        // by the rule of the collection behind it.
        const rule: QueryRule | undefined = this.queryRules.get(context.index);
        Promise.resolve(rule == null ? false : rule(context.query, session))
          .then(allowed => {
            if (allowed) {
              done();
            } else {
              const reason = `403: Query is not allowed for collection: ${context.index}`;
              RealtimeServer.logRequestRefused(context.agent, context.index, reason);
              done(reason);
            }
          })
          .catch(err => done(err));
      }
    });

    // Measure what every read of documents returned. Including frontend client reads, a query's results, and the server's own connection's reads.
    this.use('readSnapshots', (context, next) => {
      if (context.agent == null) {
        next();
        return;
      }
      ResourceMonitor.instance.recordSnapshotRead(
        context.agent.clientId,
        context.collection,
        context.snapshotType,
        context.snapshots,
        context.agent.connectSession?.userId,
        context.agent.connectSession?.isServer
      );
      next();
    });

    // Measure the operations that pass through a connection.
    this.use('op', (context, next) => {
      if (context.agent == null) {
        next();
        return;
      }
      ResourceMonitor.instance.recordOpLoaded(
        context.agent.clientId,
        context.collection,
        context.id,
        context.op,
        context.agent.connectSession?.userId,
        context.agent.connectSession?.isServer
      );
      next();
    });

    // Count the queries a connection asks for. ShareDB triggers this when a query is fetched or subscribed to, and not
    // for the re-polls a subscription then causes, which reach the database without passing through middleware.
    this.use('query', (context, next) => {
      if (context.agent == null) {
        next();
        return;
      }
      ResourceMonitor.instance.recordQueryRun(
        context.agent.clientId,
        context.index,
        context.agent.connectSession?.userId,
        context.agent.connectSession?.isServer
      );
      next();
    });

    // Count the polls of subscribed queries. A subscription is polled again whenever a document that might match it
    // changes, so one subscription on a busy collection can put an unbounded number of queries on the database. Those
    // polls reach the database with no middleware running. But by watching the 'timing' event notices, we can see them
    // happen.
    this.on('timing', (action: string, durationMs: number, context: ShareDB.TimingContext) => {
      if (action !== 'queryEmitter.poll' && action !== 'queryEmitter.pollDoc') {
        return;
      }
      if (context.agent == null || context.index == null) {
        return;
      }
      ResourceMonitor.instance.recordQueryPolled(
        context.agent.clientId,
        context.index,
        action,
        durationMs,
        context.agent.connectSession?.userId,
        context.agent.connectSession?.isServer
      );
    });

    // Configure op, snapshot, or milestone changes to be made just before the op is committed to the database
    this.use('commit', (context, callback) => {
      switch (context.collection) {
        case 'texts':
        case 'text_documents':
          // Save a milestone for texts, every 1000 ops (about 7-10 verses typed live)
          if (context.snapshot != null) {
            context.saveMilestoneSnapshot = context.snapshot.v % 1000 === 0;
          }
          // If a source was specified, and is a string, set this as metadata for the op
          // The source will reach the realtime server if submitSource was set to true for the document on the client
          if (typeof context.extra?.source === 'string') {
            context.op.m.source = context.extra.source;
          }
          break;
        default:
          // Don't save any milestones for collections not named here.
          // IMPORTANT: We have to set this to false to actively disable milestones
          // If left to null, then the default interval will still apply
          context.saveMilestoneSnapshot = false;
      }

      callback();
    });

    // Unlike 'commit', 'afterWrite' fires once the op has actually been persisted, so this is where we log
    // opCommitted rather than in the 'commit' hook above.
    this.use('afterWrite', (context, callback) => {
      ActivityLogger.instance.log('opCommitted', {
        collection: context.index,
        docId: context.id,
        clientId: context.agent?.clientId,
        srcClientId: context.op.src,
        opSeq: context.op.seq,
        version: context.snapshot?.v,
        saveMilestoneSnapshot: context.saveMilestoneSnapshot,
        source: typeof context.extra?.source === 'string' ? context.extra.source : undefined
      });
      callback();
    });

    for (const docService of docServices) {
      docService.init(this);
      this.docServices.set(docService.collection, docService);
    }

    // Setup Ajv
    const ajv = new Ajv({ strict: false, allErrors: true, logger: false });
    ajvBsonType(ajv);

    this.use('submit', (context, done) => {
      context.op.c = context.collection;
      if (context.op.mv != null) {
        context.op.m.migration = context.op.mv;
        delete context.op.mv;
      }

      const failValidation = (message: string): void => {
        ActivityLogger.instance.log('opValidationFailed', {
          collection: context.index,
          docId: context.id,
          // Needed here as well as on opSubmitted: a failed op never reaches the opSubmitted entry below, so this
          // entry has nothing else to be attributed by.
          clientId: context.agent?.clientId,
          srcClientId: context.op.src,
          opSeq: context.op.seq,
          errorMessage: message
        });
        done(message);
      };

      // Perform data validation, if enabled. It will be disabled during migration.
      // Also, do not validate if the connection is from the backend server - we can trust it
      const validationSchema: ValidationSchema | undefined = this.docServices.get(context.collection)?.validationSchema;
      if (
        !this.dataValidationDisabled &&
        validationSchema != null &&
        context.op.op != null &&
        !context.agent?.connectSession?.isServer
      ) {
        let ops;
        if (Array.isArray(context.op.op)) {
          ops = context.op.op;
        } else {
          ops = [context.op.op];
        }
        // Iterate over every operation
        for (const op of ops) {
          // Skip operations with a null path as they will not be applied
          if (op.p == null) {
            continue;
          }
          let properties: SchemaProperties | undefined = validationSchema.properties;
          let patternProperties = false;
          // For each property name in the path array
          for (let i = 0; i < op.p.length; i++) {
            const propertyName: string | number | symbol = op.p[i];
            let propertySchema: ValidationSchema | undefined;
            // If we have a valid property in our schema matching the current path
            if (typeof propertyName === 'string' && properties != undefined) {
              if (properties[propertyName] !== undefined) {
                // If this property has more properties, set the properties to use with the next property in the path
                if (properties[propertyName].properties !== undefined) {
                  patternProperties = false;

                  // If we are not at the end of the path, iterate over the next path property name
                  if (i < op.p.length - 1) {
                    properties = properties[propertyName].properties;
                    continue;
                  } else {
                    // Use the schema for the items, as we are at the end of the path
                    propertySchema = properties[propertyName];
                  }
                } else if (properties[propertyName].items !== undefined) {
                  // This is an array - skip the indexer
                  i++;
                  patternProperties = false;

                  // If we are not at the end of the path, iterate over the next path property name
                  if (i < op.p.length - 1) {
                    properties = properties[propertyName].items?.properties;
                    continue;
                  } else if (i == op.p.length) {
                    // i is past the end of the array (i.e. there is no indexer), so we are replacing the array
                    propertySchema = properties[propertyName];
                  } else if (properties[propertyName].items !== undefined) {
                    // Use the schema for the items, as we are at the end of the path
                    propertySchema = properties[propertyName].items;
                  }
                } else if (properties[propertyName].patternProperties !== undefined && i < op.p.length - 1) {
                  // This is a map - check that the next property name matches the pattern
                  properties = properties[propertyName].patternProperties!;
                  patternProperties = true;
                  continue;
                }
              }

              // Get the schema, by checking for the property name by pattern
              if (patternProperties) {
                for (const [key, value] of Object.entries(properties)) {
                  if (new RegExp(key).test(propertyName)) {
                    propertySchema = value;
                  }
                }
              }

              // No pattern matched, retrieve the schema by property name
              if (propertySchema === undefined) {
                propertySchema = properties[propertyName];
              }

              // If we still have no property schema, this is an invalid path
              if (propertySchema === undefined) {
                failValidation(`Invalid path for operation: ${JSON.stringify(op.p)}`);
                return;
              }

              let newValue: any;
              if ('li' in op) {
                newValue = op.li;
              } else if ('oi' in op) {
                newValue = op.oi;
              } else if ('na' in op) {
                newValue = op.na;
              } else {
                // Op does not require checking, continue with the next op
                continue;
              }

              // Check type via bsonType
              let validData = false;
              let bsonTypes: string[];
              if (Array.isArray(propertySchema.bsonType)) {
                bsonTypes = propertySchema.bsonType;
              } else if (typeof propertySchema.bsonType === 'string') {
                bsonTypes = [propertySchema.bsonType];
              } else {
                // No bson type, is valid
                bsonTypes = [];
                validData = true;
              }

              for (const bsonType of bsonTypes) {
                switch (bsonType) {
                  case 'number':
                  case 'int':
                  case 'double':
                  case 'long':
                  case 'decimal':
                    validData = typeof newValue === 'number';
                    break;
                  case 'bool':
                    validData = typeof newValue === 'boolean';
                    break;
                  case 'null':
                    validData = newValue == null;
                    break;
                  case 'string':
                    validData = typeof newValue === 'string';
                    // Check value for pattern
                    if (propertySchema.pattern != null) {
                      validData = new RegExp(propertySchema.pattern).test(newValue);
                    }
                    // Check for enum values
                    if (propertySchema.enum != null) {
                      validData = propertySchema.enum.includes(newValue);
                    }
                    break;
                  case 'object': {
                    const validate = ajv.compile(propertySchema);
                    validData = validate(newValue);
                    break;
                  }
                  default:
                    // This is a type we cannot check, so we assume the data is valid
                    validData = true;
                    break;
                }

                // We iterate over the bsonTypes until a valid value is found
                if (validData) {
                  break;
                }
              }

              if (!validData) {
                failValidation(`Invalid operation data with path: ${JSON.stringify(op.p)}`);
                return;
              }
            } else {
              failValidation(`Invalid path for operation: ${JSON.stringify(op.p)}`);
              return;
            }
          }
        }
      }

      let opType: 'create' | 'del' | 'op';
      if (context.op.create != null) {
        opType = 'create';
      } else if (context.op.del != null) {
        opType = 'del';
      } else {
        opType = 'op';
      }
      let opsCount: number;
      if (Array.isArray(context.op.op)) {
        opsCount = context.op.op.length;
      } else if (context.op.op != null) {
        opsCount = 1;
      } else {
        opsCount = 0;
      }
      ActivityLogger.instance.log('opSubmitted', {
        collection: context.index,
        docId: context.id,
        // Which connection the op arrived on, matching the clientId that connectionEstablished reported.
        //
        // srcClientId is not a substitute for this, because the two are not always the same id. ShareDB gives each
        // agent a clientId when it is created, but agent.src stays null until the client's handshake message supplies
        // an id, which is after the 'connect' middleware has run - so the source is not even known at the point
        // connectionEstablished is logged. A client connecting for the first time has no id to supply, so its ops fall
        // back to the agent's clientId and the two agree. But a browser that reconnects does supply one: it keeps the
        // id from its previous session as the source of its ops. From then on its ops carry a srcClientId that no
        // connectionEstablished entry ever reported, and reporting both is what still ties them to a connection.
        clientId: context.agent?.clientId,
        // Together these identify the op, so that this entry can be matched up with the opCommitted or
        // opValidationFailed entry for the same op.
        srcClientId: context.op.src,
        opSeq: context.op.seq,
        // The version the op was submitted against. A commit of this op lands at the next version.
        version: context.op.v,
        userId: context.agent?.connectSession?.userId,
        isServer: context.agent?.connectSession?.isServer,
        opType: opType,
        opsCount: opsCount,
        migrationVersion: context.op.m.migration
      });
      done();
    });

    const origTransform = ShareDB.ot.transform;
    ShareDB.ot.transform = (type: string, op: ShareDB.RawOp, appliedOp: ShareDB.RawOp) => {
      if (op.c != null && op.v != null && appliedOp.m.migration != null) {
        const docService = this.docServices.get(op.c);
        const migration = docService!.getMigration(appliedOp.m.migration);
        try {
          migration.migrateOp(op);
          op.v++;
        } catch (err) {
          return err;
        }
      } else {
        return origTransform(type, op, appliedOp);
      }
    };
    this.use('apply', (context, done) => {
      delete context.op.c;
      done();
    });

    this.defaultConnection = this.connectAsServer();

    if (!this.dataValidationDisabled) {
      ResourceMonitor.instance.setPubSub((this as any).pubsub);
      ResourceMonitor.instance.startMonitoringConnection(this.defaultConnection, {
        kind: 'default',
        owner: 'RealtimeServer.defaultConnection'
      });
    }
  }

  /**
   * Lets clients query a collection or projection when the rule returns true. Clients cannot query a name that has no
   * rule; the server can query any name. Unlike the read rules, which check each doc a query returns, this decides
   * whether the client may run a query there at all. It limits what a client can reach, so a rule should allow only
   * the sessions whose client code sends such queries.
   */
  allowQuery(collection: string, rule: QueryRule): void {
    this.queryRules.set(collection, rule);
  }

  async addValidationSchema(db: Db): Promise<void> {
    for (const docService of this.docServices.values()) {
      await docService.addValidationSchema(db);
    }
  }

  async createIndexes(db: Db): Promise<void> {
    await this.schemaVersions.createIndex();
    for (const docService of this.docServices.values()) {
      await docService.createIndexes(db);
    }
  }

  /**
   * Creates a connection, described by `req`. `req` is later examined by `setConnectSession`, to produce a trusted
   * server session with or without user ID, or a user session limited by JWT claims (for unit tests).
   */
  connect(connection?: Connection, req?: any): Connection {
    if (connection != null) {
      // Our application does not make any calls to this method with a defined Connection.
      console.log(`Warning: realtime-server.ts RealtimeServer.connect unexpectedly received a connection argument.`);
      return super.connect(connection, req);
    }

    // Temporary socket that is used in constructing the Connection, but quickly replaced with a new socket in ShareDB
    // backend.js connect().
    const tmpSocket = {
      close: () => {
        // do nothing
      }
    } as WebSocket;
    const migrationConnection = new MigrationConnection(tmpSocket);
    return super.connect(migrationConnection, req);
  }

  /**
   * Creates a connection that is trusted as the server, optionally acting for a user (but not limited by their
   * permissions).
   *
   * Dotnet requests, this.defaultConnection, and other places in RealtimeServer reach this.
   *
   * @param interopHandle Identifies a dotnet caller's handle on this connection, so that logged activity can be
   * matched with the connection it was performed on.
   */
  connectAsServer(onBehalfOfUserId?: string, interopHandle?: number): Connection {
    if (onBehalfOfUserId == null && interopHandle == null) return this.connect();
    else return this.connect(undefined, { userId: onBehalfOfUserId, interopHandle: interopHandle });
  }

  listen(stream: any, req?: any): ShareDB.Agent {
    // Streams of types WebSocketJSONStream and ServerStream are received by this method.
    const agent = new MigrationAgent(this, stream);
    if (!this.dataValidationDisabled) {
      ResourceMonitor.instance.monitorAgent(agent, stream);
    }
    let disconnectReported = false;
    const reportDisconnect = (): void => {
      if (disconnectReported) {
        return;
      }
      disconnectReported = true;
      // The stream can close before the 'connect' middleware finishes (e.g. the client disconnects mid-handshake,
      // or authentication fails), so connectSession may not be set yet.
      ActivityLogger.instance.log('agentDisconnected', {
        clientId: agent.clientId,
        userId: agent.connectSession?.userId,
        isServer: agent.connectSession?.isServer,
        // What the connection was still holding as it went. These are counted rather than measured to be faster.
        subscribedCollectionsCount: Object.keys(agent.subscribedDocs).length,
        subscribedDocsCount: Object.values(agent.subscribedDocs).reduce(
          (total: number, docs: Record<string, unknown>) => total + Object.keys(docs).length,
          0
        ),
        subscribedQueriesCount: Object.keys(agent.subscribedQueries).length,
        subscribedPresencesCount: Object.keys(agent.subscribedPresences).length
      });
    };
    // A stream signals that it is finished with 'end' (the readable side reached its end) and 'close' (the stream was
    // destroyed), or with only one of them, and sometimes more than once.
    stream.once('end', reportDisconnect);
    stream.once('close', reportDisconnect);
    this.trigger('connect', agent, { stream, req }, err => {
      if (err) {
        return agent.close(err);
      }
      agent._open();
    });
    return agent;
  }

  /**
   * Override to measure, log, and pass on a request to rebuild a document at a past version or timestamp by replaying operations onto a milestone snapshot.
   *
   * Measured here as these ops do not pass through the 'op' middleware.
   */
  _buildSnapshotFromOps(
    id: string,
    startingSnapshot: ShareDB.Snapshot | undefined,
    ops: ShareDB.Op[],
    callback: (err: Error, snapshot: ShareDB.Snapshot) => void
  ): void {
    if (ActivityLogger.instance.enabled) {
      ActivityLogger.instance.log('snapshotRebuiltFromOps', {
        docId: id,
        fromVersion: startingSnapshot?.v ?? 0,
        opsCount: ops.length,
        opsBytes: sizeof(ops)
      });
    }
    super._buildSnapshotFromOps(id, startingSnapshot, ops, callback);
  }

  async getProject(projectId: string): Promise<Project | undefined> {
    const projectDoc = this.defaultConnection!.get(this.projectsCollection, projectId);
    await docFetch(projectDoc);
    return projectDoc.data as Project | undefined;
  }

  async migrateIfNecessary(): Promise<void> {
    if (this.migrationsDisabled) {
      return;
    }
    const versionMap = new Map<string, number>();
    for (const schemaVersion of await this.schemaVersions.getAll()) {
      versionMap.set(schemaVersion.collection, schemaVersion.version);
    }
    for (const docService of this.docServices.values()) {
      let curVersion = versionMap.get(docService.collection);
      curVersion ??= 0;
      const version = docService.schemaVersion;
      if (curVersion === version) {
        continue;
      }
      ActivityLogger.instance.log('migrationCollectionStarted', {
        collection: docService.collection,
        fromVersion: curVersion,
        toVersion: version
      });
      const limit = 10000;
      let skip = 0;
      let query = await createFetchQuery(this.defaultConnection!, docService.collection, {
        $sort: { _id: 1 },
        $skip: skip,
        $limit: limit
      });
      while (query.results.length > 0) {
        console.log(`Migrating ${docService.collection}: ${skip + 1} to ${skip + query.results.length}`);
        let docVersion = curVersion;
        while (docVersion < version) {
          docVersion++;
          const promises: Promise<void>[] = [];
          const migration = docService.getMigration(docVersion);
          for (const doc of query.results) {
            promises.push(migration.migrateDoc(doc));
          }
          await Promise.all(promises);
        }

        skip += limit;
        query = await createFetchQuery(this.defaultConnection!, docService.collection, {
          $sort: { _id: 1 },
          $skip: skip,
          $limit: limit
        });
      }

      await this.schemaVersions.set(docService.collection, version);
      ActivityLogger.instance.log('migrationCollectionCompleted', {
        collection: docService.collection,
        version: version
      });
    }
  }

  /**
   * Refuses to catch a client's doc up with ops from a version older than the catch-up limit of the doc's collection
   * (DocService.catchUpMaxAgeDays). Loading many old ops can use up memory. The client gets the doc's current snapshot
   * instead. A bulk request is refused only for its docs that are too old: they are answered with an error of their own
   * and taken out of the request, and the request goes on for the rest. Returns the error to answer the whole request
   * with, when the request is refused as a whole.
   */
  private async refuseCatchUpsTooOld(
    context: ShareDB.middleware.ReceiveContext
  ): Promise<string | { code: string; message: string } | undefined> {
    const catchUpRequest: CatchUpRequest | undefined = parseCatchUpRequest(context.data);
    if (catchUpRequest == null) {
      return undefined;
    }
    const agent: ShareDB.Agent | undefined = context.agent;
    if (agent?.connectSession == null) {
      const reason = '403: Catch-up request arrived without a connection session.';
      RealtimeServer.logRequestRefused(agent, catchUpRequest.collection, reason);
      return reason;
    }
    if (agent.connectSession.isServer) {
      return undefined;
    }
    const { action, collection, versions, bulkVersions } = catchUpRequest;
    // A projection's ops are those of the collection behind it.
    const opsCollection: string = this.projections[collection]?.target ?? collection;
    const docService: DocService | undefined = this.docServices.get(opsCollection);
    if (docService == null) {
      // Not expected: an unknown collection is refused before this point, and each projection is added by the doc
      // service of the collection behind it.
      throw new Error(`No doc service for collection: ${opsCollection}`);
    }
    const maxAgeDays: number = docService.catchUpMaxAgeDays;
    const versionsToCheck: Map<string, number> = this.withoutAllowedCatchUps(agent, collection, versions);
    const tooOldVersions: Map<string, number> = await this.findDocsTooOldToCatchUp(
      opsCollection,
      versionsToCheck,
      maxAgeDays
    );
    if (tooOldVersions.size === 0) {
      return undefined;
    }
    const error: { code: string; message: string } = {
      code: CATCH_UP_VERSION_TOO_OLD_ERROR_CODE,
      message: `Cannot catch up from old version. Get the current snapshot instead.`
    };
    const tooOldDocs: string = Array.from(tooOldVersions, ([id, version]) => `${id} v${version}`).join(', ');
    RealtimeServer.logRequestRefused(agent, collection, `${error.code}: ${tooOldDocs}`);
    // A single-doc request, or a bulk request whose docs are all too old, is refused as a whole.
    if (bulkVersions == null || tooOldVersions.size === versions.size) {
      return error;
    }
    for (const id of tooOldVersions.keys()) {
      // Remove document from bulk request
      delete bulkVersions[id];
    }
    // Tell client that some docs won't be caught up this way, and allow processing the rest.
    agent.send({ a: action, c: collection, b: Object.fromEntries(tooOldVersions), error: error });
    return undefined;
  }

  /**
   * Allows the connection to catch up a doc once from the version the client submitted an op at, when the server
   * acknowledges the op at a later version.
   *
   * A client resends an op that it never received the acknowledgement for, as when the op was pending in its offline
   * store. If the server had already committed the op, the server acknowledges the op at the version it was committed
   * at, without first sending the client the ops committed before it. The client then asks for those ops, by catching
   * the doc up from the version it submitted the op at. Until the client has those ops, the op stays unacknowledged and
   * the client sends none of its later ops.
   *
   * After an op that the server commits normally, the server sends those ops itself, so the client does not ask.
   *
   * Without this exemption, a client gets stuck after this series of events:
   * 1. Client1's edit is committed.
   * 2. Client2 sends an edit to the same doc, from the version before Client1's edit. The server commits Client2's edit,
   *    but Client2 loses their network connection or closes the page before receiving Client1's edit or the
   *    acknowledgement of their own edit.
   * 3. More than the catch-up limit after Client1's edit, Client2 next accesses the doc, and resends their edit from the
   *    offline store.
   * The result:
   * Client2 can't send edits to the doc until they logout, clearing their offline store and discarding their stuck
   * edits.
   */
  private allowCatchUpForResentOp(context: ShareDB.middleware.ReplyContext): void {
    const { agent, request, reply } = context;
    if (agent == null || request.a !== 'op' || typeof request.c !== 'string' || typeof request.d !== 'string') {
      return;
    }
    if (typeof request.v !== 'number' || typeof reply.v !== 'number' || reply.v <= request.v) {
      return;
    }
    let allowed: Map<string, number> | undefined = this.allowedCatchUpVersions.get(agent);
    if (allowed == null) {
      allowed = new Map<string, number>();
      this.allowedCatchUpVersions.set(agent, allowed);
    }
    allowed.set(`${request.c}/${request.d}`, request.v);
  }

  /**
   * Returns the versions of the docs to judge by age: those given, less any doc that the connection may catch up from
   * the given version (see allowCatchUpForResentOp). Each such exemption from the age check is used up, and logged as
   * resentOpCatchUpExempted (whether or not the version is too old), which counts how often clients resend ops that were
   * already committed after ops they were missing.
   */
  private withoutAllowedCatchUps(
    agent: ShareDB.Agent,
    collection: string,
    versions: Map<string, number>
  ): Map<string, number> {
    const allowed: Map<string, number> | undefined = this.allowedCatchUpVersions.get(agent);
    if (allowed == null) {
      return versions;
    }
    const versionsToCheck = new Map<string, number>();
    for (const [id, version] of versions) {
      const key: string = `${collection}/${id}`;
      if (allowed.get(key) === version) {
        allowed.delete(key);
        ActivityLogger.instance.log('resentOpCatchUpExempted', {
          clientId: agent.clientId,
          userId: agent.connectSession?.userId,
          collection: collection,
          docId: id,
          version: version
        });
      } else {
        versionsToCheck.set(id, version);
      }
    }
    return versionsToCheck;
  }

  /**
   * Returns the docs that are too old to catch up with ops from the given versions, with the version of each, keyed by
   * doc id: those whose first op the client is missing (the op at the version the client holds) was committed more
   * than maxAgeDays ago.
   */
  private async findDocsTooOldToCatchUp(
    opsCollection: string,
    versions: Map<string, number>,
    maxAgeDays: number
  ): Promise<Map<string, number>> {
    const opTimes: Map<string, number> = await this.getOpCommitTimes(opsCollection, versions);
    const oldestAllowedTime: number = Date.now() - maxAgeDays * DAY_MS;
    const tooOldVersions = new Map<string, number>();
    for (const [id, version] of versions) {
      const opTime: number | undefined = opTimes.get(id);
      if (opTime != null && opTime < oldestAllowedTime) {
        tooOldVersions.set(id, version);
      }
    }
    return tooOldVersions;
  }

  /**
   * Returns when each doc's op at the given version was committed, keyed by doc id. A doc with no op at that version is
   * left out. An op with no commit time (m.ts) is given the time -Infinity, so that it is judged too old.
   */
  private async getOpCommitTimes(collection: string, versions: Map<string, number>): Promise<Map<string, number>> {
    if (versions.size === 0) {
      // MongoDB refuses a $or with no conditions.
      return new Map<string, number>();
    }
    const db: unknown = this.db;
    if (!isOpCollectionSource(db)) {
      throw new Error('The database gives no access to op collections, as sharedb-mongo does.');
    }
    const opCollection: Collection = await RealtimeServer.getOpCollection(db, collection);
    const conditions: { d: string; v: number }[] = Array.from(versions, ([id, version]) => ({ d: id, v: version }));
    const ops: Document[] = await opCollection
      .find({ $or: conditions })
      .project({ _id: 0, d: 1, v: 1, 'm.ts': 1 })
      .toArray();
    const opTimes = new Map<string, number>();
    for (const op of ops) {
      if (typeof op.d !== 'string' || op.v !== versions.get(op.d)) {
        continue;
      }
      const recordedTime: unknown = op.m?.ts;
      const opTime: number = typeof recordedTime === 'number' ? recordedTime : -Infinity;
      // Several ops can share a version, when a commit fails after its op was written, and which of them was committed
      // is not known here. The latest is taken, so that a doc is refused only when every op at the version is too old.
      opTimes.set(op.d, Math.max(opTime, opTimes.get(op.d) ?? opTime));
    }
    return opTimes;
  }

  /** Returns the MongoDB collection that holds a ShareDB collection's ops. */
  private static getOpCollection(db: OpCollectionSource, collection: string): Promise<Collection> {
    return new Promise<Collection>((resolve, reject) =>
      db.getOpCollection(collection, (err, result) => {
        if (err != null) {
          reject(err);
        } else if (result == null) {
          reject(new Error(`The database gave no op collection for ${collection}.`));
        } else {
          resolve(result);
        }
      })
    );
  }

  /**
   * Reports a request the server decided to refuse. A client request is reported when it arrives rather than when it
   * is answered, so without this the log would not say which requests were turned away.
   */
  private static logRequestRefused(
    agent: ShareDB.Agent | undefined,
    collection: string | undefined,
    reason: string
  ): void {
    ActivityLogger.instance.log('requestRefused', {
      clientId: agent?.clientId,
      userId: agent?.connectSession?.userId,
      isServer: agent?.connectSession?.isServer,
      collection: collection,
      reason: reason
    });
  }

  /**
   * Reports one request received over the ShareDB protocol.
   *
   * Every connection speaks this protocol, not only frontend clients, so entries carry isServer to tell them apart. A dotnet process's connection uses interop methods which drive an ordinary client underneath, and will come through here.
   *
   * An op is reported here as well as by opSubmitted and opCommitted. This is the only one of the three made before the
   * agent and ot.checkOp can turn the op away, so an op malformed enough to be rejected by either is reported here and
   * nowhere else.
   */
  private static logClientRequest(context: ShareDB.middleware.ReceiveContext): void {
    const request: Record<string, any> = context.data;
    const action: string = request.a;
    const agent: ShareDB.Agent | undefined = context.agent;
    const bulkIds: unknown = request.b;
    ActivityLogger.instance.log('clientRequest', {
      // The ShareDB message type.
      action: action,
      clientId: agent?.clientId,
      userId: agent?.connectSession?.userId,
      isServer: agent?.connectSession?.isServer,
      collection: request.c,
      docId: request.d,
      // A bulk request names several docs at once, as a map of doc id to version, or a list of doc ids.
      docsCount: bulkIds == null ? undefined : Array.isArray(bulkIds) ? bulkIds.length : Object.keys(bulkIds).length,
      ...identifiersInClientRequest(request),
      presenceChannel: request.ch
    });
  }

  private async setConnectSession(context: ShareDB.middleware.ConnectContext): Promise<void> {
    let session: ConnectSession;
    if (context.req != null && context.req.user != null) {
      const userId: string = context.req.user[XF_USER_ID_CLAIM];
      const role: string | string[] | undefined = context.req.user[XF_ROLE_CLAIM];
      const roles: string[] = typeof role === 'string' ? [role] : role || [];
      session = {
        userId,
        roles,
        isServer: false
      };
    } else {
      let userId = '';
      if (context.req != null && context.req.userId != null) {
        userId = context.req.userId;
      }
      session = { isServer: true, userId, roles: [] };
    }
    const agent: ShareDB.Agent | undefined = context.agent;
    if (agent == null) {
      throw new Error('Cannot establish a connection session without an agent.');
    }
    agent.connectSession = session;
    ActivityLogger.instance.log('connectionEstablished', {
      // The op source (agent.src) is not reported here: it is not set until the client's handshake message, which
      // arrives after this runs. See the opSubmitted entry, which reports both ids.
      clientId: agent.clientId,
      interopHandle: context.req?.interopHandle,
      userId: session.userId,
      roles: session.roles,
      isServer: session.isServer
    });
  }
}
