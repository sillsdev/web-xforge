import { Db } from 'mongodb';
import ShareDB from 'sharedb';
import ShareDBMingo from 'sharedb-mingo-memory';
import { Connection, Doc, Op } from 'sharedb/lib/client';
import { anything, instance, mock, verify, when } from 'ts-mockito';
import { ActivityLogger } from './activity-logger';
import { CATCH_UP_VERSION_TOO_OLD_ERROR_CODE } from './catch-up-errors';
import { ConnectSession } from './connect-session';
import { MetadataDB } from './metadata-db';
import { DocMigration, Migration } from './migration';
import { Project } from './models/project';
import { SystemRole } from './models/system-role';
import { User, USERS_COLLECTION } from './models/user';
import { createTestUser } from './models/user-test-data';
import { identifiersInClientRequest, RealtimeServer } from './realtime-server';
import { ConnectionInternal, ResourceMonitor, sizeof } from './resource-monitor';
import { SchemaVersionRepository } from './schema-version-repository';
import { ProjectService } from './services/project-service';
import { UserService } from './services/user-service';
import { Json0OpBuilder } from './utils/json0-op-builder';
import { createFetchQuery, docFetch, docSubmitOp } from './utils/sharedb-utils';
import {
  allowAll,
  clientConnect,
  createDoc,
  fetchDoc,
  fetchQuery,
  fetchSnapshot,
  fetchSnapshotByTimestamp,
  flushPromises,
  OpCollectionDB,
  submitJson0Op,
  submitOp
} from './utils/test-utils';

const PROJECTS_COLLECTION = 'projects';
/** A projection of the projects collection that leaves out the roles, registered by the test environment. */
const PROJECT_PROFILES_COLLECTION = 'project_profiles';

/** An arbitrary catch-up limit, in days, that the test environment's mocked project service gives the projects collection. */
const ARBITRARY_PROJECTS_CATCH_UP_MAX_AGE_DAYS = 234;
/** An arbitrary catch-up limit, in days, that the test environment's mocked user service gives the users collection. */
const ARBITRARY_USERS_CATCH_UP_MAX_AGE_DAYS = 123;

const DAY_MS: number = 24 * 60 * 60 * 1000;
/** A time just past the catch-up limit of the projects collection. */
const TOO_OLD_TIME: number = Date.now() - (ARBITRARY_PROJECTS_CATCH_UP_MAX_AGE_DAYS + 1) * DAY_MS;
/** A time just inside the catch-up limit of the projects collection. */
const RECENT_TIME: number = Date.now() - (ARBITRARY_PROJECTS_CATCH_UP_MAX_AGE_DAYS - 1) * DAY_MS;
/** A time just past the catch-up limit of the users collection. */
const TOO_OLD_FOR_USERS_TIME: number = Date.now() - (ARBITRARY_USERS_CATCH_UP_MAX_AGE_DAYS + 1) * DAY_MS;

/** An ActivityLogger.log call captured by TestEnvironment.captureActivityLog. */
interface LoggedActivity {
  event: string;
  details: Record<string, unknown>;
}

afterEach(() => {
  jest.restoreAllMocks();
});

/** Submits ops to the doc as a migration with the specified version would. */
function submitTestMigrationOp(version: number, doc: Doc, ops: Op[]): Promise<void> {
  class TestMigration extends DocMigration {
    static readonly VERSION = version;

    async migrateDoc(_doc: Doc): Promise<void> {}

    submit(): Promise<void> {
      return this.submitMigrationOp(doc, ops);
    }
  }
  return new TestMigration().submit();
}

describe('RealtimeServer', () => {
  it('migrates docs when schema version does not exist', async () => {
    const env = new TestEnvironment(false, true);
    await env.createData();
    when(env.mockedUserService.schemaVersion).thenReturn(1);
    const mockedMigration = mock<Migration>();
    when(env.mockedUserService.getMigration(1)).thenReturn(instance(mockedMigration));
    when(mockedMigration.migrateDoc(anything())).thenCall((doc: Doc) =>
      submitTestMigrationOp(1, doc, [{ p: ['test'], oi: 'test_op' }])
    );

    await env.server.migrateIfNecessary();

    verify(mockedMigration.migrateDoc(anything())).once();
    verify(env.mockedSchemaVersionRepository.set(USERS_COLLECTION, 1)).once();
    const ops = env.db.ops[USERS_COLLECTION]['user01'];
    expect(ops[1].m.migration).toEqual(1);
  });

  it('migrates docs when schema version exists', async () => {
    const env = new TestEnvironment(false, true);
    await env.createData();
    when(env.mockedProjectService.schemaVersion).thenReturn(2);
    const mockedMigration = mock<Migration>();
    when(env.mockedProjectService.getMigration(2)).thenReturn(instance(mockedMigration));
    when(mockedMigration.migrateDoc(anything())).thenCall((doc: Doc) =>
      submitTestMigrationOp(2, doc, [{ p: ['test'], oi: 'test_op' }])
    );

    await env.server.migrateIfNecessary();

    verify(mockedMigration.migrateDoc(anything())).once();
    verify(env.mockedSchemaVersionRepository.set(PROJECTS_COLLECTION, 2)).once();
    const ops = env.db.ops[PROJECTS_COLLECTION]['project01'];
    expect(ops[1].m.migration).toEqual(2);
  });

  it('does not migrate docs when migrations are disabled', async () => {
    const env = new TestEnvironment(true);
    await env.createData();
    when(env.mockedProjectService.schemaVersion).thenReturn(2);
    const mockedMigration = mock<Migration>();
    when(env.mockedProjectService.getMigration(2)).thenReturn(instance(mockedMigration));
    when(mockedMigration.migrateDoc(anything())).thenCall((doc: Doc) => submitTestMigrationOp(2, doc, []));

    await env.server.migrateIfNecessary();

    verify(mockedMigration.migrateDoc(anything())).never();
    verify(env.mockedSchemaVersionRepository.set(PROJECTS_COLLECTION, 2)).never();
    const ops = env.db.ops[PROJECTS_COLLECTION]['project01'];
    expect(ops[1]).toBeUndefined();
  });

  it('does not migrate empty ops', async () => {
    const env = new TestEnvironment();
    await env.createData();
    const userConn = clientConnect(env.server, 'user01');
    const userDoc = await fetchDoc(userConn, USERS_COLLECTION, 'user01');
    await env.migrateDoc(USERS_COLLECTION, 'user01', 1, []);
    const mockedMigration = mock<Migration>();
    when(env.mockedUserService.getMigration(1)).thenReturn(instance(mockedMigration));

    await docSubmitOp(userDoc, []);

    verify(mockedMigration.migrateOp(anything())).never();
    const ops = env.db.ops[USERS_COLLECTION]['user01'];
    expect(ops.length).toEqual(2);
  });

  it('migrates op', async () => {
    const env = new TestEnvironment(false, true);
    await env.createData();
    const userConn = clientConnect(env.server, 'user01');
    const userDoc = await fetchDoc(userConn, USERS_COLLECTION, 'user01');
    await env.migrateDoc(USERS_COLLECTION, 'user01', 1, [{ p: ['test'], oi: 'test_op' }]);
    const mockedMigration = mock<Migration>();
    when(env.mockedUserService.getMigration(1)).thenReturn(instance(mockedMigration));

    await docSubmitOp(userDoc, []);

    verify(mockedMigration.migrateOp(anything())).once();
    const ops = env.db.ops[USERS_COLLECTION]['user01'];
    expect(ops.length).toEqual(3);
  });

  it('gets correct project', async () => {
    const env = new TestEnvironment();
    await env.createData();
    let session: ConnectSession;
    env.server.use('submit', (context, callback) => {
      session = context.agent?.connectSession as ConnectSession;
      callback();
    });

    const userConn = clientConnect(env.server, 'user01');
    await submitOp(userConn, PROJECTS_COLLECTION, 'project01', []);
    expect(session!.userId).toEqual('user01');
    const project = await env.server.getProject('project01');
    expect(project?.name).toEqual('Project 01');
  });

  it('gets correct project when new project added', async () => {
    const env = new TestEnvironment();
    await env.createData();
    let session: ConnectSession | undefined;
    env.server.use('submit', (context, callback) => {
      session = context.agent?.connectSession;
      callback();
    });

    const userConn = clientConnect(env.server, 'user01');
    await env.createDoc<Project>(PROJECTS_COLLECTION, 'project02', {
      name: 'Project 02',
      userRoles: {
        user01: 'user'
      },
      rolePermissions: {},
      userPermissions: {}
    });
    await submitOp(userConn, PROJECTS_COLLECTION, 'project02', []);
    expect(session!.userId).toEqual('user01');
    const project = await env.server.getProject('project02');
    expect(project?.name).toEqual('Project 02');
  });

  it('data validation allows key value pairs', async () => {
    const env = new TestEnvironment();
    await env.createData();

    const userConn = clientConnect(env.server, 'user01');
    await submitOp(userConn, PROJECTS_COLLECTION, 'project01', [
      {
        p: ['userPermissions', 'abc123'],
        oi: 'admin'
      }
    ]);
  });

  it('data validation stops invalid key value pairs', async () => {
    const env = new TestEnvironment();
    await env.createData();

    const userConn = clientConnect(env.server, 'user01');
    await expect(
      submitOp(userConn, PROJECTS_COLLECTION, 'project01', [
        {
          p: ['userPermissions', 'USER01'],
          oi: 'admin'
        }
      ])
    ).rejects.toThrow('Invalid path for operation');
  });

  it('data validation stops invalid ops', async () => {
    const env = new TestEnvironment();
    await env.createData();

    const userConn = clientConnect(env.server, 'user01');
    await expect(
      submitOp(userConn, USERS_COLLECTION, 'user01', [
        {
          p: ['this_property_does_not_exist'],
          oi: 'invalid data'
        }
      ])
    ).rejects.toThrow('Invalid path for operation');
  });

  it('data validation stops ops that have invalid paths', async () => {
    const env = new TestEnvironment();
    await env.createData();

    const userConn = clientConnect(env.server, 'user01');
    await expect(
      submitOp(userConn, USERS_COLLECTION, 'user01', [
        {
          p: [0],
          oi: 'invalid data'
        }
      ])
    ).rejects.toThrow('Invalid path for operation');
  });

  it('reports the path of an op it rejects, and not what the op was writing', async () => {
    const env = new TestEnvironment();
    await env.createData();
    const userConn = clientConnect(env.server, 'user01');
    const payload = 'a value from the user document';
    // SUT
    const submitting: Promise<void> = submitOp(userConn, USERS_COLLECTION, 'user01', [{ p: [0], oi: payload }]);
    await expect(submitting).rejects.toThrow('Invalid path for operation');
    await expect(submitting).rejects.not.toThrow(payload);
  });

  it('data validation allows valid boolean values', async () => {
    const env = new TestEnvironment();
    await env.createData();

    const userConn = clientConnect(env.server, 'user01');
    await submitOp(userConn, USERS_COLLECTION, 'user01', [
      {
        p: ['isDisplayNameConfirmed'],
        oi: true
      }
    ]);
  });

  it('data validation blocks invalid boolean values', async () => {
    const env = new TestEnvironment();
    await env.createData();

    const userConn = clientConnect(env.server, 'user01');
    await expect(
      submitOp(userConn, USERS_COLLECTION, 'user01', [
        {
          p: ['isDisplayNameConfirmed'],
          oi: 'true'
        }
      ])
    ).rejects.toThrow('Invalid operation data');
  });

  it('data validation allows valid null values', async () => {
    const env = new TestEnvironment();
    await env.createData();

    const userConn = clientConnect(env.server, 'user01');
    await submitOp(userConn, USERS_COLLECTION, 'user01', [
      {
        p: ['_type'],
        oi: null
      }
    ]);
  });

  it('data validation allows valid number values', async () => {
    const env = new TestEnvironment();
    await env.createData();

    const userConn = clientConnect(env.server, 'user01');
    await submitOp(userConn, USERS_COLLECTION, 'user01', [
      {
        p: ['_v'],
        oi: 1
      }
    ]);
  });

  it('data validation blocks invalid number values', async () => {
    const env = new TestEnvironment();
    await env.createData();

    const userConn = clientConnect(env.server, 'user01');
    await expect(
      submitOp(userConn, USERS_COLLECTION, 'user01', [
        {
          p: ['_v'],
          oi: '1'
        }
      ])
    ).rejects.toThrow('Invalid operation data');
  });

  it('data validation allows string values', async () => {
    const env = new TestEnvironment();
    await env.createData();

    const userConn = clientConnect(env.server, 'user01');
    await submitOp(userConn, USERS_COLLECTION, 'user01', [
      {
        p: ['displayName'],
        oi: 'string value'
      }
    ]);
  });

  it('data validation blocks invalid string values', async () => {
    const env = new TestEnvironment();
    await env.createData();

    const userConn = clientConnect(env.server, 'user01');
    await expect(
      submitOp(userConn, USERS_COLLECTION, 'user01', [
        {
          p: ['displayName'],
          oi: 1
        }
      ])
    ).rejects.toThrow('Invalid operation data');
  });

  it('data validation allows string values matching a pattern', async () => {
    const env = new TestEnvironment();
    await env.createData();

    const userConn = clientConnect(env.server, 'user01');
    await submitOp(userConn, USERS_COLLECTION, 'user01', [
      {
        p: ['_id'],
        oi: 'abc123'
      }
    ]);
  });

  it('data validation blocks string values not matching a pattern', async () => {
    const env = new TestEnvironment();
    await env.createData();

    const userConn = clientConnect(env.server, 'user01');
    await expect(
      submitOp(userConn, USERS_COLLECTION, 'user01', [
        {
          p: ['_id'],
          oi: 'INVALID_ID'
        }
      ])
    ).rejects.toThrow('Invalid operation data');
  });

  it('data validation allows string values matching an enum', async () => {
    const env = new TestEnvironment();
    await env.createData();

    const userConn = clientConnect(env.server, 'user01');
    await submitOp(userConn, PROJECTS_COLLECTION, 'project01', [
      {
        p: ['enumExample'],
        oi: 'first'
      }
    ]);
  });

  it('data validation blocks string values not matching an enum', async () => {
    const env = new TestEnvironment();
    await env.createData();

    const userConn = clientConnect(env.server, 'user01');
    await expect(
      submitOp(userConn, PROJECTS_COLLECTION, 'project01', [
        {
          p: ['enumExample'],
          oi: 'third'
        }
      ])
    ).rejects.toThrow('Invalid operation data');
  });

  it('data validation allows adding of items to arrays', async () => {
    const env = new TestEnvironment();
    await env.createData();

    const userConn = clientConnect(env.server, 'user01');
    await submitOp(userConn, USERS_COLLECTION, 'user01', [
      {
        p: ['sites', 'sf', 'projects', 0],
        li: 'project02'
      }
    ]);
  });

  it('data validation blocks adding of items with invalid values to arrays', async () => {
    const env = new TestEnvironment();
    await env.createData();

    const userConn = clientConnect(env.server, 'user01');
    await expect(
      submitOp(userConn, USERS_COLLECTION, 'user01', [
        {
          p: ['sites', 'sf', 'projects', 0],
          li: 1
        }
      ])
    ).rejects.toThrow('Invalid operation data');
  });

  it('data validation allows replacing arrays', async () => {
    const env = new TestEnvironment();
    await env.createData();

    const userConn = clientConnect(env.server, 'user01');
    await submitOp(userConn, USERS_COLLECTION, 'user01', [
      {
        p: ['sites', 'sf', 'projects'],
        oi: ['project02', 'project02']
      }
    ]);
  });

  it('data validation allows adding of objects', async () => {
    const env = new TestEnvironment();
    await env.createData();

    const userConn = clientConnect(env.server, 'user01');
    await submitOp(userConn, PROJECTS_COLLECTION, 'project01', [
      {
        p: ['objectExample'],
        oi: {
          aNumber: 1,
          aBool: true
        }
      }
    ]);
  });

  it('data validation blocks adding of objects with invalid values', async () => {
    const env = new TestEnvironment();
    await env.createData();

    const userConn = clientConnect(env.server, 'user01');
    await expect(
      submitOp(userConn, PROJECTS_COLLECTION, 'project01', [
        {
          p: ['objectExample'],
          oi: {
            aNumber: 1,
            aBool: 'invalid_value'
          }
        }
      ])
    ).rejects.toThrow('Invalid operation data');
  });

  it('data validation blocks adding of objects with invalid properties', async () => {
    const env = new TestEnvironment();
    await env.createData();

    const userConn = clientConnect(env.server, 'user01');
    await expect(
      submitOp(userConn, PROJECTS_COLLECTION, 'project01', [
        {
          p: ['objectExample'],
          oi: {
            aNumber: 1,
            invalidProperty: 'invalid_value'
          }
        }
      ])
    ).rejects.toThrow('Invalid operation data');
  });

  it('data validation blocks adding of objects with invalid properties to key value pairs', async () => {
    const env = new TestEnvironment();
    await env.createData();

    const userConn = clientConnect(env.server, 'user01');
    await submitOp(userConn, PROJECTS_COLLECTION, 'project01', [
      {
        p: ['kvpExample'],
        oi: { test01: { aNumber: 1 } }
      }
    ]);

    // SUT
    await expect(
      submitOp(userConn, PROJECTS_COLLECTION, 'project01', [
        {
          p: ['kvpExample', 'test01'],
          oi: {
            aNumber: 1,
            invalidProperty: 'invalid_value'
          }
        }
      ])
    ).rejects.toThrow('Invalid operation data');
  });

  it('data validation allows number operations', async () => {
    const env = new TestEnvironment();
    await env.createData();

    const userConn = clientConnect(env.server, 'user01');
    await submitOp(userConn, PROJECTS_COLLECTION, 'project01', [
      {
        p: ['numberExample'],
        oi: 1
      }
    ]);

    // SUT
    await submitOp(userConn, PROJECTS_COLLECTION, 'project01', [
      {
        p: ['numberExample'],
        na: 1
      }
    ]);
  });

  it('data validation allows operations on property with no data validation configured', async () => {
    const env = new TestEnvironment();
    await env.createData();

    const userConn = clientConnect(env.server, 'user01');
    await submitOp(userConn, PROJECTS_COLLECTION, 'project01', [
      {
        p: ['noDataValidationExample'],
        oi: 'test data'
      }
    ]);
  });

  it('disabling data validation does not stop invalid ops', async () => {
    const env = new TestEnvironment(false, true);
    await env.createData();

    const userConn = clientConnect(env.server, 'user01');
    await submitOp(userConn, USERS_COLLECTION, 'user01', [
      {
        p: ['this_property_does_not_exist'],
        oi: 'invalid data'
      }
    ]);
  });

  it('connection from the backend server does not validate data', async () => {
    const env = new TestEnvironment();
    await env.createData();

    const userConn = env.server.connectAsServer('user01');
    await submitOp(userConn, USERS_COLLECTION, 'user01', [
      {
        p: ['this_property_does_not_exist'],
        oi: 'invalid data'
      }
    ]);
  });

  it('validation schemas are loaded for every doc service', async () => {
    const env = new TestEnvironment();
    await env.server.addValidationSchema(env.mongo);
    verify(env.mockedProjectService.addValidationSchema(env.mongo)).once();
    verify(env.mockedUserService.addValidationSchema(env.mongo)).once();
  });

  it('indexes are created for every doc service', async () => {
    const env = new TestEnvironment();
    await env.server.createIndexes(env.mongo);
    verify(env.mockedSchemaVersionRepository.createIndex()).once();
    verify(env.mockedProjectService.createIndexes(env.mongo)).once();
    verify(env.mockedUserService.createIndexes(env.mongo)).once();
  });

  describe('collections a client may address', () => {
    it('refuses a fetch, subscribe and query of a collection that is not registered', async () => {
      const env = new TestEnvironment();
      await env.createData();
      const conn = clientConnect(env.server, 'user01');

      await expect(fetchDoc(conn, 'user_secrets', 'user01')).rejects.toThrow('Unknown collection: user_secrets');
      await expect(
        new Promise<void>((resolve, reject) =>
          conn.get('user_secrets', 'user01').subscribe(err => (err ? reject(err) : resolve()))
        )
      ).rejects.toThrow('Unknown collection: user_secrets');
      await expect(fetchQuery(conn, 'user_secrets', {})).rejects.toThrow('Unknown collection: user_secrets');
    });

    it('serves registered collections and their projections to a client', async () => {
      const env = new TestEnvironment();
      await env.createData();
      const conn = clientConnect(env.server, 'user01');

      const project = await fetchDoc(conn, PROJECTS_COLLECTION, 'project01');
      expect(project.data.name).toBe('Project 01');
      const profile = await fetchDoc(conn, PROJECT_PROFILES_COLLECTION, 'project01');
      expect(profile.data).toEqual({ name: 'Project 01' });
      const results = await fetchQuery(conn, PROJECT_PROFILES_COLLECTION, { name: 'Project 01' });
      expect(results.map(d => d.id)).toEqual(['project01']);
    });

    it('refuses the server a collection that is not registered', async () => {
      const env = new TestEnvironment();
      await env.createData();
      const conn = env.server.connect();

      await expect(fetchDoc(conn, 'user_secrets', 'user01')).rejects.toThrow('Unknown collection: user_secrets');
    });
  });

  describe('query operators', () => {
    it('refuses an operator that answers without producing snapshots', async () => {
      const env = new TestEnvironment();
      await env.createData();
      const conn = clientConnect(env.server, 'user01');

      await expect(fetchQuery(conn, PROJECTS_COLLECTION, { $distinct: { field: 'name' } })).rejects.toThrow(
        'Query operator is not allowed: $distinct'
      );
      await expect(fetchQuery(conn, PROJECTS_COLLECTION, { $explain: true })).rejects.toThrow(
        'Query operator is not allowed: $explain'
      );
      await expect(
        fetchQuery(conn, PROJECTS_COLLECTION, { $aggregate: [{ $match: { name: 'Project 01' } }] })
      ).rejects.toThrow('Query operator is not allowed: $aggregate');
    });

    it('refuses an operator that runs code or is not on the allowed list, wherever it sits', async () => {
      const env = new TestEnvironment();
      await env.createData();
      const conn = clientConnect(env.server, 'user01');

      await expect(fetchQuery(conn, PROJECTS_COLLECTION, { $where: 'true' })).rejects.toThrow(
        'Query operator is not allowed: $where'
      );
      await expect(fetchQuery(conn, PROJECTS_COLLECTION, { $or: [{ name: 'x' }, { $where: 'true' }] })).rejects.toThrow(
        'Query operator is not allowed: $where'
      );
      await expect(fetchQuery(conn, PROJECTS_COLLECTION, { name: { $mod: [2, 0] } })).rejects.toThrow(
        'Query operator is not allowed: $mod'
      );
      await expect(
        fetchQuery(conn, PROJECTS_COLLECTION, { userRoles: { $elemMatch: { $expr: { $eq: [1, 1] } } } })
      ).rejects.toThrow('Query operator is not allowed: $expr');
      await expect(fetchQuery(conn, PROJECTS_COLLECTION, { $or: { name: 'x' } })).rejects.toThrow(
        'Query operator is not allowed: $or'
      );
    });

    it('answers a paged query and the count the client pairs it with', async () => {
      const env = new TestEnvironment();
      await env.createData();
      const conn = clientConnect(env.server, 'user01');

      const page = await fetchQuery(conn, PROJECTS_COLLECTION, { $sort: { name: 1 }, $skip: 0, $limit: 1 });
      expect(page.map(d => d.id)).toEqual(['project01']);
      const countQuery = await createFetchQuery(conn, PROJECTS_COLLECTION, { $count: { applySkipLimit: false } });
      expect(countQuery.extra).toBe(1);
    });

    it('answers a query built from the allowed operators', async () => {
      const env = new TestEnvironment();
      await env.createData();
      const conn = clientConnect(env.server, 'user01');

      const results = await fetchQuery(conn, PROJECTS_COLLECTION, {
        $or: [{ name: { $regex: '^Project', $options: 'i' } }, { tags: { $elemMatch: { $in: ['none'] } } }],
        $and: [{ name: { $ne: 'other' } }, { name: { $gte: 'A', $lt: 'Z' } }],
        name: { $gt: '', $not: { $regex: 'other' } },
        $sort: { name: 1 },
        $skip: 0,
        $limit: 5
      });
      expect(results.map(d => d.id)).toEqual(['project01']);
    });

    it('refuses the server an operator that is not allowed', async () => {
      const env = new TestEnvironment();
      await env.createData();
      const conn = env.server.connect();

      await expect(fetchQuery(conn, PROJECTS_COLLECTION, { name: { $type: 'string' } })).rejects.toThrow(
        'Query operator is not allowed: $type'
      );
    });
  });

  describe('query rules', () => {
    it('refuses a client a query of a collection whose rule does not allow it', async () => {
      const env = new TestEnvironment();
      await env.createData();
      env.server.allowQuery(PROJECTS_COLLECTION, (_query, session) => session.roles.includes(SystemRole.SystemAdmin));

      const userConn = clientConnect(env.server, 'user01');
      await expect(fetchQuery(userConn, PROJECTS_COLLECTION, {})).rejects.toThrow(
        'Query is not allowed for collection: projects'
      );
      const adminConn = clientConnect(env.server, 'user01', SystemRole.SystemAdmin);
      expect((await fetchQuery(adminConn, PROJECTS_COLLECTION, {})).map(d => d.id)).toEqual(['project01']);
    });

    it('checks a query of a projection against the rule of the projection', async () => {
      const env = new TestEnvironment();
      await env.createData();
      env.server.allowQuery(PROJECT_PROFILES_COLLECTION, () => false);
      const conn = clientConnect(env.server, 'user01');

      await expect(fetchQuery(conn, PROJECT_PROFILES_COLLECTION, {})).rejects.toThrow(
        'Query is not allowed for collection: project_profiles'
      );
      expect((await fetchQuery(conn, PROJECTS_COLLECTION, {})).map(d => d.id)).toEqual(['project01']);
    });

    it('refuses a client a query of a projection that has no rule', async () => {
      const env = new TestEnvironment();
      await env.createData();
      env.server.addProjection('project_names', PROJECTS_COLLECTION, { name: true });
      const conn = clientConnect(env.server, 'user01', SystemRole.SystemAdmin);

      await expect(fetchQuery(conn, 'project_names', {})).rejects.toThrow(
        'Query is not allowed for collection: project_names'
      );
    });

    it('lets a client check whether a doc exists in a collection whose rule refuses it', async () => {
      const env = new TestEnvironment();
      await env.createData();
      env.server.allowQuery(PROJECTS_COLLECTION, () => false);
      const conn = clientConnect(env.server, 'user01');

      const existing = await createFetchQuery(conn, PROJECTS_COLLECTION, {
        _id: 'project01',
        $limit: 1,
        $count: { applySkipLimit: true }
      });
      expect(existing.extra).toBe(1);
      const missing = await createFetchQuery(conn, PROJECTS_COLLECTION, {
        _id: 'project02',
        $limit: 1,
        $count: { applySkipLimit: true }
      });
      expect(missing.extra).toBe(0);
    });

    it('checks a query that only resembles the existence check against the query rules', async () => {
      const env = new TestEnvironment();
      await env.createData();
      env.server.allowQuery(PROJECTS_COLLECTION, () => false);
      const conn = clientConnect(env.server, 'user01');

      for (const query of [
        { _id: 'project01', $limit: 1, $count: { applySkipLimit: true }, name: 'Project 01' },
        { _id: { $ne: 'none' }, $limit: 1, $count: { applySkipLimit: true } },
        { $limit: 1, $count: { applySkipLimit: true } },
        { _id: 'project01', $limit: 2, $count: { applySkipLimit: true } },
        { _id: 'project01', $limit: 1, $count: { applySkipLimit: false } },
        { _id: 'project01', $limit: 1, $count: { applySkipLimit: true, other: true } },
        { _id: 'project01', $limit: 1 },
        { _id: 'project01', $limit: 1, $count: { applySkipLimit: true }, $sort: { name: 1 } }
      ]) {
        await expect(fetchQuery(conn, PROJECTS_COLLECTION, query)).rejects.toThrow(
          'Query is not allowed for collection: projects'
        );
      }
    });

    it('lets the server query a collection whose rule refuses every client', async () => {
      const env = new TestEnvironment();
      await env.createData();
      env.server.allowQuery(PROJECTS_COLLECTION, () => false);
      const conn = env.server.connect();

      expect((await fetchQuery(conn, PROJECTS_COLLECTION, {})).map(d => d.id)).toEqual(['project01']);
    });
  });

  describe('snapshot requests', () => {
    it('refuses a snapshot request that names a projection', async () => {
      const env = new TestEnvironment();
      await env.createData();
      const conn = clientConnect(env.server, 'user01');

      await expect(fetchSnapshot(conn, PROJECT_PROFILES_COLLECTION, 'project01', null)).rejects.toThrow(
        'Snapshot request nf is not allowed for collection: project_profiles'
      );
      await expect(fetchSnapshot(conn, PROJECT_PROFILES_COLLECTION, 'project01', 1)).rejects.toThrow(
        'Snapshot request nf is not allowed for collection: project_profiles'
      );
      await expect(
        fetchSnapshotByTimestamp(conn, PROJECT_PROFILES_COLLECTION, 'project01', Date.now())
      ).rejects.toThrow('Snapshot request nt is not allowed for collection: project_profiles');
    });

    it('refuses the server a snapshot request that names a projection', async () => {
      const env = new TestEnvironment();
      await env.createData();
      const conn = env.server.connect();

      await expect(fetchSnapshot(conn, PROJECT_PROFILES_COLLECTION, 'project01', null)).rejects.toThrow(
        'Snapshot request nf is not allowed for collection: project_profiles'
      );
    });

    it('refuses a client a snapshot request of a collection other than note threads', async () => {
      const env = new TestEnvironment();
      await env.createData();
      const conn = clientConnect(env.server, 'user01');

      await expect(fetchSnapshot(conn, PROJECTS_COLLECTION, 'project01', 1)).rejects.toThrow(
        'Snapshot request nf is not allowed for collection: projects'
      );
      await expect(fetchSnapshotByTimestamp(conn, PROJECTS_COLLECTION, 'project01', Date.now())).rejects.toThrow(
        'Snapshot request nt is not allowed for collection: projects'
      );
    });

    it('serves the server a snapshot request that names a collection', async () => {
      const env = new TestEnvironment();
      await env.createData();
      const conn = env.server.connect();
      await submitJson0Op<Project>(conn, PROJECTS_COLLECTION, 'project01', op =>
        op.set<string>(p => p.name, 'Renamed')
      );

      const earlier = await fetchSnapshot(conn, PROJECTS_COLLECTION, 'project01', 1);
      expect(earlier.data.name).toBe('Project 01');
      const byTimestamp = await fetchSnapshotByTimestamp(conn, PROJECTS_COLLECTION, 'project01', Date.now());
      expect(byTimestamp.data.name).toBe('Renamed');
    });
  });

  describe('catching up from an old version', () => {
    it('refuses a client a subscribe or fetch from a version whose next op is older than the catch-up limit', async () => {
      const env = new TestEnvironment();
      await env.atTime(TOO_OLD_TIME, () => env.createData());
      await env.atTime(TOO_OLD_TIME, () => env.renameProject('project01', 'Old name'));
      await env.renameProject('project01', 'New name');
      const conn = clientConnect(env.server, 'user01');
      const logged: LoggedActivity[] = env.captureActivityLog();

      await expect(env.subscribeDoc(env.ingestDoc(conn, PROJECTS_COLLECTION, 'project01', 1))).rejects.toMatchObject({
        code: CATCH_UP_VERSION_TOO_OLD_ERROR_CODE
      });
      await expect(
        docFetch(env.ingestDoc(clientConnect(env.server, 'user01'), PROJECTS_COLLECTION, 'project01', 1))
      ).rejects.toMatchObject({ code: CATCH_UP_VERSION_TOO_OLD_ERROR_CODE });
      const refused: LoggedActivity[] = logged.filter(item => item.event === 'requestRefused');
      expect(refused.length).toBe(2);
      expect(refused[0].details['collection']).toBe(PROJECTS_COLLECTION);
    });

    it('catches a client up from a version whose next op is within the catch-up limit', async () => {
      const env = new TestEnvironment();
      await env.atTime(TOO_OLD_TIME, () => env.createData());
      await env.atTime(RECENT_TIME, () => env.renameProject('project01', 'Renamed'));
      const conn = clientConnect(env.server, 'user01');
      const doc: Doc = env.ingestDoc(conn, PROJECTS_COLLECTION, 'project01', 1);

      await env.subscribeDoc(doc);
      expect(doc.version).toBe(2);
      expect(doc.data.name).toBe('Renamed');
    });

    it('catches up a client whose resent op the server had already committed after ops the client is missing', async () => {
      const env = new TestEnvironment();
      await env.atTime(TOO_OLD_TIME, () => env.createData());
      // Other users' ops at versions 1 and 2, which the client does not receive.
      await env.atTime(TOO_OLD_TIME, () => env.renameProject('project01', 'Other name 1'));
      await env.atTime(TOO_OLD_TIME, () => env.renameProject('project01', 'Other name 2'));
      // The client edits the doc at version 1. The server commits the edit at version 3, but the client closes before
      // it receives the acknowledgement, so the client still holds version 1 with the edit pending.
      const edit: Op[] = [{ p: ['name'], oi: 'Client edit' }];
      await env.atTime(TOO_OLD_TIME, () =>
        docSubmitOp(env.ingestDoc(clientConnect(env.server, 'user01'), PROJECTS_COLLECTION, 'project01', 1), edit)
      );
      const committedEdit = env.db.ops[PROJECTS_COLLECTION]['project01'][3] as { src: string; seq: number };
      await env.renameProject('project01', 'Other name 3');
      // The client holds version 1 with its edit already applied, as a client's offline store does.
      const doc: Doc = env.ingestDoc(clientConnect(env.server, 'user01'), PROJECTS_COLLECTION, 'project01', 1, {
        name: 'Client edit'
      });
      const docErrors: unknown[] = env.watchDocErrors(doc);
      const logged: LoggedActivity[] = env.captureActivityLog();

      // SUT
      env.resendOp(doc, edit, committedEdit.src, committedEdit.seq);

      expect(await env.waitForNoWritePending(doc)).toBe(true);
      expect(docErrors).toEqual([]);
      const exempted: LoggedActivity[] = logged.filter(item => item.event === 'resentOpCatchUpExempted');
      expect(exempted.map(item => item.details)).toEqual([
        expect.objectContaining({ userId: 'user01', collection: PROJECTS_COLLECTION, docId: 'project01', version: 1 })
      ]);
      // The doc is at the current version, 5. (A doc's version is the number of ops committed to it, and the op at
      // version n moves the doc from version n to version n + 1.) Its 5 ops are the create (op version 0), the other
      // users' ops (versions 1 and 2), the client's edit (version 3), and another op (version 4). So the client received
      // the ops it was missing, and its edit was acknowledged.
      expect(doc.version).toBe(5);
      expect(doc.data.name).toBe('Other name 3');
      // The client's later edits are no longer held up: a later edit is sent and acknowledged.
      await docSubmitOp(doc, [{ p: ['name'], od: 'Other name 3', oi: 'Later edit' }]);
      expect(doc.version).toBe(6);
    });

    it('still refuses a later catch-up from the version a resent op was acknowledged from', async () => {
      // The server lets a connection catch a doc up once from the version that a resent op was sent at (version 1
      // here), because the client needs the ops it is missing to finish the resent op. Unlike in the test above, the
      // catch-ups here ask again from that same version 1, after that one catch-up. We check that version 1 is not let
      // through again by mistake.
      const env = new TestEnvironment();
      await env.atTime(TOO_OLD_TIME, () => env.createData());
      await env.atTime(TOO_OLD_TIME, () => env.renameProject('project01', 'Other name 1'));
      const edit: Op[] = [{ p: ['name'], oi: 'Client edit' }];
      await env.atTime(TOO_OLD_TIME, () =>
        docSubmitOp(env.ingestDoc(clientConnect(env.server, 'user01'), PROJECTS_COLLECTION, 'project01', 1), edit)
      );
      const committedEdit = env.db.ops[PROJECTS_COLLECTION]['project01'][2] as { src: string; seq: number };
      const conn: Connection = clientConnect(env.server, 'user01');
      const doc: Doc = env.ingestDoc(conn, PROJECTS_COLLECTION, 'project01', 1, { name: 'Client edit' });
      const docErrors: unknown[] = env.watchDocErrors(doc);
      const logged: LoggedActivity[] = env.captureActivityLog();
      env.resendOp(doc, edit, committedEdit.src, committedEdit.seq);
      expect(await env.waitForNoWritePending(doc)).toBe(true);
      expect(docErrors).toEqual([]);

      // SUT
      // Another connection was never let through, so its catch-up from version 1, whose next op is too old, is refused.
      await expect(
        env.subscribeDoc(env.ingestDoc(clientConnect(env.server, 'user01'), PROJECTS_COLLECTION, 'project01', 1))
      ).rejects.toMatchObject({ code: CATCH_UP_VERSION_TOO_OLD_ERROR_CODE });
      // The same connection was let through once already, when ShareDB client caught its doc up from version 1 to finish
      // the resent op. That doc is now at the current version, and a connection holds one doc per id, so replace the doc
      // with a new one that holds version 1, and ask again. Ask with a fetch, as ShareDB client did to finish the resent
      // op.
      await env.destroyDoc(doc);
      await expect(
        env.catchUpDoc(env.ingestDoc(conn, PROJECTS_COLLECTION, 'project01', 1), 'fetch')
      ).rejects.toMatchObject({
        code: CATCH_UP_VERSION_TOO_OLD_ERROR_CODE
      });
      // Only the first catch-up was let through.
      expect(logged.filter(item => item.event === 'resentOpCatchUpExempted').length).toBe(1);
    });

    it('catches up a client that resubscribes a doc while resending an op the server already committed', async () => {
      const env = new TestEnvironment();
      await env.atTime(TOO_OLD_TIME, () => env.createData());
      await env.atTime(TOO_OLD_TIME, () => env.renameProject('project01', 'Other name 1'));
      await env.atTime(TOO_OLD_TIME, () => env.renameProject('project01', 'Other name 2'));
      const edit: Op[] = [{ p: ['name'], oi: 'Client edit' }];
      await env.atTime(TOO_OLD_TIME, () =>
        docSubmitOp(env.ingestDoc(clientConnect(env.server, 'user01'), PROJECTS_COLLECTION, 'project01', 1), edit)
      );
      const committedEdit = env.db.ops[PROJECTS_COLLECTION]['project01'][3] as { src: string; seq: number };
      // The client holds version 1 with its edit already applied, as a client's offline store does.
      const doc: Doc = env.ingestDoc(clientConnect(env.server, 'user01'), PROJECTS_COLLECTION, 'project01', 1, {
        name: 'Client edit'
      });
      const docErrors: unknown[] = env.watchDocErrors(doc);

      // SUT
      // As after reconnecting: ShareDB client resends the op, then resubscribes from the version the doc holds. The
      // resubscribe arrives before the acknowledgement, so it is refused, and the exemption is left for the fetch that
      // ShareDB client makes after the acknowledgement.
      env.resendOp(doc, edit, committedEdit.src, committedEdit.seq);
      await expect(env.subscribeDoc(doc)).rejects.toMatchObject({ code: CATCH_UP_VERSION_TOO_OLD_ERROR_CODE });

      expect(await env.waitForNoWritePending(doc)).toBe(true);
      expect(docErrors).toEqual([]);
      // The doc was caught up to the current version, 4. (A doc's version is the number of ops committed to it.) Its 4
      // ops are the create (op version 0), the other users' ops (versions 1 and 2), and the client's edit (version 3).
      expect(doc.version).toBe(4);
      // The client's edit, committed after the other users' ops, is the doc's current value.
      expect(doc.data.name).toBe('Client edit');
    });

    it("exempts only the resent op's doc in a bulk catch-up, and refuses the other docs that are too old", async () => {
      const env = new TestEnvironment();
      await env.atTime(TOO_OLD_TIME, () => env.createData());
      await env.atTime(TOO_OLD_TIME, () => env.createProject('project02'));
      await env.atTime(TOO_OLD_TIME, () => env.renameProject('project01', 'Other name 1'));
      await env.atTime(TOO_OLD_TIME, () => env.renameProject('project02', 'Old name 02'));
      const edit: Op[] = [{ p: ['name'], oi: 'Client edit' }];
      await env.atTime(TOO_OLD_TIME, () =>
        docSubmitOp(env.ingestDoc(clientConnect(env.server, 'user01'), PROJECTS_COLLECTION, 'project01', 1), edit)
      );
      const committedEdit = env.db.ops[PROJECTS_COLLECTION]['project01'][2] as { src: string; seq: number };
      const conn: Connection = clientConnect(env.server, 'user01');
      // The client holds version 1 of project01 with its edit already applied, as a client's offline store does.
      const doc1: Doc = env.ingestDoc(conn, PROJECTS_COLLECTION, 'project01', 1, { name: 'Client edit' });
      const doc2: Doc = env.ingestDoc(conn, PROJECTS_COLLECTION, 'project02', 1);
      const doc1Errors: unknown[] = env.watchDocErrors(doc1);

      // SUT
      // Hold back fetches until the acknowledgement arrives, so that ShareDB client's fetch of doc1 after the
      // acknowledgement goes in one bulk fetch with the fetch of doc2.
      conn.startBulk();
      const doc2Fetched: Promise<void> = env.catchUpDoc(doc2, 'fetch');
      const acknowledged: Promise<void> = new Promise<void>(resolve =>
        conn.on('receive', request => {
          if (request.data?.a === 'op' && request.data.d === 'project01' && request.data.seq === committedEdit.seq) {
            resolve();
          }
        })
      );
      env.resendOp(doc1, edit, committedEdit.src, committedEdit.seq);
      await acknowledged;
      conn.endBulk();

      await expect(doc2Fetched).rejects.toMatchObject({ code: CATCH_UP_VERSION_TOO_OLD_ERROR_CODE });
      expect(await env.waitForNoWritePending(doc1)).toBe(true);
      expect(doc1Errors).toEqual([]);
      // doc1 was caught up. doc1 was held at version 1, and catching up from version 1 is normally refused, because the
      // op at version 1 is too old. But the server acknowledged doc1's resent op at a later version (2), so it let this
      // connection catch doc1 up once from version 1, the version the op was sent at. That catch-up went in the bulk
      // fetch, with doc2's, and only doc2 was refused.
      // doc1 is at the current version, 3. (A doc's version is the number of ops committed to it.) Its 3 ops are the
      // create (op version 0), another user's op (version 1), and the client's edit (version 2).
      expect(doc1.version).toBe(3);
      expect(doc1.data.name).toBe('Client edit');
    });

    it('refuses to catch a client up from a version whose next op has no commit time', async () => {
      const env = new TestEnvironment();
      await env.createData();
      await env.renameProject('project01', 'Renamed');
      delete env.db.ops[PROJECTS_COLLECTION]['project01'][1].m.ts;
      const conn = clientConnect(env.server, 'user01');

      await expect(env.subscribeDoc(env.ingestDoc(conn, PROJECTS_COLLECTION, 'project01', 1))).rejects.toMatchObject({
        code: CATCH_UP_VERSION_TOO_OLD_ERROR_CODE
      });
    });

    it('catches a client up from the current version of a doc unchanged for longer than the catch-up limit', async () => {
      const env = new TestEnvironment();
      await env.atTime(TOO_OLD_TIME, () => env.createData());
      const conn = clientConnect(env.server, 'user01');
      const doc: Doc = env.ingestDoc(conn, PROJECTS_COLLECTION, 'project01', 1);

      await env.subscribeDoc(doc);
      expect(doc.version).toBe(1);
      expect(doc.subscribed).toBe(true);
    });

    it('refuses only the docs of a bulk subscribe or fetch that are too old to catch up', async () => {
      const env = new TestEnvironment();
      await env.atTime(TOO_OLD_TIME, () => env.createData());
      await env.atTime(TOO_OLD_TIME, () => env.createProject('project02'));
      await env.renameProject('project01', 'Renamed 01');
      await env.atTime(TOO_OLD_TIME, () => env.renameProject('project02', 'Old name 02'));
      await env.atTime(TOO_OLD_TIME, () => env.createProject('project03'));
      await env.renameProject('project03', 'Renamed 03');

      for (const action of ['subscribe', 'fetch'] as const) {
        const conn = clientConnect(env.server, 'user01');
        const recentDoc: Doc = env.ingestDoc(conn, PROJECTS_COLLECTION, 'project01', 1);
        const staleDoc: Doc = env.ingestDoc(conn, PROJECTS_COLLECTION, 'project02', 1);
        const otherRecentDoc: Doc = env.ingestDoc(conn, PROJECTS_COLLECTION, 'project03', 1);
        await env.whenConnected(conn);
        const sent: any[] = env.watchSentMessages(conn);
        conn.startBulk();
        const recentDone: Promise<void> = env.catchUpDoc(recentDoc, action);
        const staleDone: Promise<void> = env.catchUpDoc(staleDoc, action);
        const otherRecentDone: Promise<void> = env.catchUpDoc(otherRecentDoc, action);
        // SUT
        conn.endBulk();

        expect(sent.map(message => message.a)).toEqual([action === 'subscribe' ? 'bs' : 'bf']);
        await expect(staleDone).rejects.toMatchObject({ code: CATCH_UP_VERSION_TOO_OLD_ERROR_CODE });
        await recentDone;
        await otherRecentDone;
        expect(recentDoc.version).toBe(2);
        expect(recentDoc.data.name).toBe('Renamed 01');
        expect(otherRecentDoc.version).toBe(2);
        expect(otherRecentDoc.data.name).toBe('Renamed 03');
        // The stale doc keeps the version and the (empty) data that ingestDoc gave it.
        expect(staleDoc.version).toBe(1);
        expect(staleDoc.data.name).toBeUndefined();
      }
    });

    it('catches up a bulk subscribe that includes a doc held at its current version, however long unchanged', async () => {
      const env = new TestEnvironment();
      await env.atTime(TOO_OLD_TIME, () => env.createData());
      await env.atTime(TOO_OLD_TIME, () => env.createProject('project02'));
      await env.renameProject('project02', 'Renamed 02');
      const conn = clientConnect(env.server, 'user01');
      const unchangedDoc: Doc = env.ingestDoc(conn, PROJECTS_COLLECTION, 'project01', 1);
      const recentDoc: Doc = env.ingestDoc(conn, PROJECTS_COLLECTION, 'project02', 1);
      await env.whenConnected(conn);
      const sent: any[] = env.watchSentMessages(conn);

      // SUT
      conn.startBulk();
      const unchangedSubscribed: Promise<void> = env.subscribeDoc(unchangedDoc);
      const recentSubscribed: Promise<void> = env.subscribeDoc(recentDoc);
      conn.endBulk();
      await unchangedSubscribed;
      await recentSubscribed;

      expect(sent.map(message => message.a)).toEqual(['bs']);
      expect(unchangedDoc.subscribed).toBe(true);
      expect(recentDoc.subscribed).toBe(true);
      expect(recentDoc.data.name).toBe('Renamed 02');
    });

    it('refuses a bulk subscribe whose docs are all too old to catch up', async () => {
      const env = new TestEnvironment();
      await env.atTime(TOO_OLD_TIME, () => env.createData());
      await env.atTime(TOO_OLD_TIME, () => env.createProject('project02'));
      await env.atTime(TOO_OLD_TIME, () => env.renameProject('project01', 'Old name 01'));
      await env.atTime(TOO_OLD_TIME, () => env.renameProject('project02', 'Old name 02'));
      const conn = clientConnect(env.server, 'user01');
      const doc1: Doc = env.ingestDoc(conn, PROJECTS_COLLECTION, 'project01', 1);
      const doc2: Doc = env.ingestDoc(conn, PROJECTS_COLLECTION, 'project02', 1);

      conn.startBulk();
      const doc1Subscribed: Promise<void> = env.subscribeDoc(doc1);
      const doc2Subscribed: Promise<void> = env.subscribeDoc(doc2);
      conn.endBulk();
      await expect(doc1Subscribed).rejects.toMatchObject({ code: CATCH_UP_VERSION_TOO_OLD_ERROR_CODE });
      await expect(doc2Subscribed).rejects.toMatchObject({ code: CATCH_UP_VERSION_TOO_OLD_ERROR_CODE });
    });

    for (const [tooOldCount, recentCount] of [
      [1, 9],
      [2, 8],
      [8, 2],
      [9, 1],
      [10, 0]
    ]) {
      for (const action of ['subscribe', 'fetch'] as const) {
        it(`refuses the ${tooOldCount} too-old docs of a bulk ${action} of ${tooOldCount + recentCount} and catches up the rest`, async () => {
          const env = new TestEnvironment();
          await env.atTime(TOO_OLD_TIME, () => env.createData());
          const ids: string[] = await env.createBulkProjects(tooOldCount, recentCount);
          const conn = clientConnect(env.server, 'user01');
          const docs: Doc[] = ids.map(id => env.ingestDoc(conn, PROJECTS_COLLECTION, id, 1));

          // SUT
          const { sentActions, outcomes } = await env.catchUpInBulk(conn, docs, action);

          expect(sentActions).toEqual([action === 'subscribe' ? 'bs' : 'bf']);
          for (const [index, doc] of docs.entries()) {
            if (index < tooOldCount) {
              expect(outcomes[index]).toMatchObject({
                status: 'rejected',
                reason: { code: CATCH_UP_VERSION_TOO_OLD_ERROR_CODE }
              });
              expect(doc.version).toBe(1);
            } else {
              expect(outcomes[index].status).toBe('fulfilled');
              expect(doc.version).toBe(2);
              expect(doc.data.name).toBe(`Renamed ${doc.id}`);
            }
          }
        });
      }
    }

    it('serves a bulk subscribe or fetch of docs held at no version, however old their ops', async () => {
      const env = new TestEnvironment();
      await env.atTime(TOO_OLD_TIME, () => env.createData());
      const ids: string[] = await env.createBulkProjects(3, 0);

      for (const action of ['subscribe', 'fetch'] as const) {
        const conn = clientConnect(env.server, 'user01');
        const docs: Doc[] = ids.map(id => conn.get(PROJECTS_COLLECTION, id));
        await env.whenConnected(conn);
        const sent: any[] = env.watchSentMessages(conn);

        // SUT
        const { outcomes } = await env.catchUpInBulk(conn, docs, action);

        // A bulk request for docs the client holds no version of names them in a list, which asks for snapshots.
        expect(sent.map(message => Array.isArray(message.b))).toEqual([true]);
        expect(outcomes.map(outcome => outcome.status)).toEqual(['fulfilled', 'fulfilled', 'fulfilled']);
        expect(docs.map(doc => doc.data.name)).toEqual(ids.map(id => `Old name ${id}`));
      }
    });

    it('serves a bulk subscribe or fetch of docs held at no version and of docs held at a version', async () => {
      const env = new TestEnvironment();
      await env.atTime(TOO_OLD_TIME, () => env.createData());
      // bulk01 to bulk03 were last changed too long ago to catch up, and bulk04 was renamed recently.
      const ids: string[] = await env.createBulkProjects(3, 1);

      for (const action of ['subscribe', 'fetch'] as const) {
        const conn = clientConnect(env.server, 'user01');
        // The client holds no copy of bulk01 or bulk02: conn.get gives an empty doc, with no version, so a subscribe or
        // fetch asks for the doc's snapshot. The client holds bulk03 and bulk04 at version 1: ingestDoc loads a snapshot
        // at that version, so a subscribe or fetch asks for the ops since.
        const docs: Doc[] = [
          conn.get(PROJECTS_COLLECTION, ids[0]),
          conn.get(PROJECTS_COLLECTION, ids[1]),
          env.ingestDoc(conn, PROJECTS_COLLECTION, ids[2], 1),
          env.ingestDoc(conn, PROJECTS_COLLECTION, ids[3], 1)
        ];
        await env.whenConnected(conn);
        const sent: any[] = env.watchSentMessages(conn);

        // SUT
        const { outcomes } = await env.catchUpInBulk(conn, docs, action);

        // ShareDB client never mixes the two kinds of doc in one message. It names the docs held at no version in a
        // message with a list (asking for snapshots), and the docs held at a version in a message with a map of id to
        // version (asking for ops).
        const bulkAction: string = action === 'subscribe' ? 'bs' : 'bf';
        expect(sent).toEqual([
          { a: bulkAction, c: PROJECTS_COLLECTION, b: [ids[0], ids[1]] },
          { a: bulkAction, c: PROJECTS_COLLECTION, b: { [ids[2]]: 1, [ids[3]]: 1 } }
        ]);
        // The docs held at no version get their snapshots, however old their ops.
        expect(outcomes[0].status).toBe('fulfilled');
        expect(outcomes[1].status).toBe('fulfilled');
        expect(docs[0].version).toBe(2);
        expect(docs[0].data.name).toBe(`Old name ${ids[0]}`);
        expect(docs[1].version).toBe(2);
        expect(docs[1].data.name).toBe(`Old name ${ids[1]}`);
        // Of the docs held at a version, the one too old to catch up is refused, and the other is caught up.
        expect(outcomes[2]).toMatchObject({
          status: 'rejected',
          reason: { code: CATCH_UP_VERSION_TOO_OLD_ERROR_CODE }
        });
        expect(docs[2].version).toBe(1);
        expect(outcomes[3].status).toBe('fulfilled');
        expect(docs[3].version).toBe(2);
        expect(docs[3].data.name).toBe(`Renamed ${ids[3]}`);
      }
    });

    it('judges a doc that a bulk version map names with no version as caught up from version 0', async () => {
      const env = new TestEnvironment();
      await env.atTime(TOO_OLD_TIME, () => env.createData());
      const ids: string[] = await env.createBulkProjects(1, 0);

      const getOps = jest.spyOn(env.db, 'getOps');
      const getOpsBulk = jest.spyOn(env.db, 'getOpsBulk');
      const getOpsToSnapshot = jest.spyOn(env.db, 'getOpsToSnapshot');

      for (const action of ['bs', 'bf']) {
        const conn = clientConnect(env.server, 'user01');
        await env.whenConnected(conn);
        // The messages the server sends this connection.
        const received: any[] = [];
        // Keep a copy of each message, because ShareDB client removes the error from a message as it handles it.
        conn.on('receive', (request: { data: any }) => received.push(structuredClone(request.data)));

        // SUT
        // ShareDB client never sends this, but a client could. ShareDB server reads a version of null in the map as
        // version 0, which would mean it needs to send every op of the doc.
        (conn as any).send({ a: action, c: PROJECTS_COLLECTION, b: { [ids[0]]: null } });
        await new Promise<void>(resolve => setTimeout(resolve, 100));

        // The server loaded no ops, sent none, and refused the request.
        expect(getOps).not.toHaveBeenCalled();
        expect(getOpsBulk).not.toHaveBeenCalled();
        expect(getOpsToSnapshot).not.toHaveBeenCalled();
        expect(received.filter(message => message.a === 'op')).toEqual([]);
        expect(received).toContainEqual(
          expect.objectContaining({
            a: action,
            error: expect.objectContaining({ code: CATCH_UP_VERSION_TOO_OLD_ERROR_CODE })
          })
        );
      }
    });

    it('judges the docs of a bulk catch-up of a projection by the ops of the collection behind it', async () => {
      const env = new TestEnvironment();
      await env.atTime(TOO_OLD_TIME, () => env.createData());
      const ids: string[] = await env.createBulkProjects(1, 1);

      for (const action of ['subscribe', 'fetch'] as const) {
        const conn = clientConnect(env.server, 'user01');
        const docs: Doc[] = ids.map(id => env.ingestDoc(conn, PROJECT_PROFILES_COLLECTION, id, 1));

        // SUT
        const { sentActions, outcomes } = await env.catchUpInBulk(conn, docs, action);

        expect(sentActions).toEqual([action === 'subscribe' ? 'bs' : 'bf']);
        expect(outcomes[0]).toMatchObject({
          status: 'rejected',
          reason: { code: CATCH_UP_VERSION_TOO_OLD_ERROR_CODE }
        });
        expect(outcomes[1].status).toBe('fulfilled');
        expect(docs[1].data).toEqual({ name: `Renamed ${ids[1]}` });
      }
    });

    it('reads the times of the ops of every doc of a bulk catch-up in one query of the op collection', async () => {
      const env = new TestEnvironment();
      await env.createData();
      const ids: string[] = await env.createBulkProjects(3, 7);
      const queries: { collectionName: string; filter: unknown }[] = [];
      (env.db as any).getOpCollection = (collectionName: string, callback: (err: any, collection: any) => void) => {
        callback(null, {
          find: (filter: unknown) => ({
            project: () => {
              queries.push({ collectionName: collectionName, filter: filter });
              return {
                toArray: async () =>
                  ids.map((id, index) => ({ d: id, v: 1, m: { ts: index < 3 ? TOO_OLD_TIME : RECENT_TIME } }))
              };
            }
          })
        });
      };
      const conn = clientConnect(env.server, 'user01');
      const docs: Doc[] = ids.map(id => env.ingestDoc(conn, PROJECTS_COLLECTION, id, 1));

      // SUT
      const { outcomes } = await env.catchUpInBulk(conn, docs, 'subscribe');

      expect(queries).toEqual([
        { collectionName: PROJECTS_COLLECTION, filter: { $or: ids.map(id => ({ d: id, v: 1 })) } }
      ]);
      expect(outcomes.map(outcome => outcome.status)).toEqual([
        ...Array(3).fill('rejected'),
        ...Array(7).fill('fulfilled')
      ]);
    });

    it('judges a catch-up of a projection by the ops of the collection behind it', async () => {
      const env = new TestEnvironment();
      await env.atTime(TOO_OLD_TIME, () => env.createData());
      await env.atTime(TOO_OLD_TIME, () => env.renameProject('project01', 'Old name'));
      const conn = clientConnect(env.server, 'user01');

      await expect(
        env.subscribeDoc(env.ingestDoc(conn, PROJECT_PROFILES_COLLECTION, 'project01', 1))
      ).rejects.toMatchObject({ code: CATCH_UP_VERSION_TOO_OLD_ERROR_CODE });
    });

    it('refuses a catch-up request that has no connection session', async () => {
      const env = new TestEnvironment();
      const request = { a: 's', c: PROJECTS_COLLECTION, d: 'project01', v: 1 };

      // SUT
      // An earlier middleware refuses a request without a session first, so the method is called directly.
      await expect((env.server as any).refuseCatchUpsTooOld({ agent: undefined, data: request })).resolves.toBe(
        '403: Catch-up request arrived without a connection session.'
      );
      await expect((env.server as any).refuseCatchUpsTooOld({ agent: {}, data: request })).resolves.toBe(
        '403: Catch-up request arrived without a connection session.'
      );
    });

    it('catches the server up from a version of any age', async () => {
      const env = new TestEnvironment();
      await env.atTime(TOO_OLD_TIME, () => env.createData());
      await env.atTime(TOO_OLD_TIME, () => env.renameProject('project01', 'Renamed'));
      const doc: Doc = env.ingestDoc(env.server.connect(), PROJECTS_COLLECTION, 'project01', 1);

      await env.subscribeDoc(doc);
      expect(doc.data.name).toBe('Renamed');
    });

    it('fails a catch-up when the database gives no op collection', async () => {
      const env = new TestEnvironment();
      await env.atTime(TOO_OLD_TIME, () => env.createData());
      await env.atTime(TOO_OLD_TIME, () => env.renameProject('project01', 'Old name'));
      (env.db as any).getOpCollection = (_collectionName: string, callback: (err: any, collection: any) => void) =>
        callback(null, undefined);
      const conn = clientConnect(env.server, 'user01');

      // SUT
      await expect(env.subscribeDoc(env.ingestDoc(conn, PROJECTS_COLLECTION, 'project01', 1))).rejects.toThrow(
        'gave no op collection'
      );
    });

    it('reads the time of an op from the op collection, rather than loading the ops since', async () => {
      const env = new TestEnvironment();
      await env.createData();
      await env.renameProject('project01', 'Renamed');
      const queries: { collectionName: string; filter: unknown; projection: unknown }[] = [];
      (env.db as any).getOpCollection = (collectionName: string, callback: (err: any, collection: any) => void) => {
        callback(null, {
          find: (filter: unknown) => ({
            project: (projection: unknown) => {
              queries.push({ collectionName: collectionName, filter: filter, projection: projection });
              return { toArray: async () => [{ d: 'project01', v: 1, m: { ts: TOO_OLD_TIME } }] };
            }
          })
        });
      };
      const getOps = jest.spyOn(env.db, 'getOps');
      const getOpsBulk = jest.spyOn(env.db, 'getOpsBulk');
      const getOpsToSnapshot = jest.spyOn(env.db, 'getOpsToSnapshot');
      const conn = clientConnect(env.server, 'user01');

      // SUT
      await expect(
        env.subscribeDoc(env.ingestDoc(conn, PROJECT_PROFILES_COLLECTION, 'project01', 1))
      ).rejects.toMatchObject({ code: CATCH_UP_VERSION_TOO_OLD_ERROR_CODE });
      // No ops were loaded: the database's methods that load ops were not called.
      expect(getOps).not.toHaveBeenCalled();
      expect(getOpsBulk).not.toHaveBeenCalled();
      expect(getOpsToSnapshot).not.toHaveBeenCalled();
      // The one lookup was for the time of the op at the version held: only the fields d, v and m.ts of that one op.
      expect(queries).toEqual([
        {
          collectionName: PROJECTS_COLLECTION,
          filter: { $or: [{ d: 'project01', v: 1 }] },
          projection: { _id: 0, d: 1, v: 1, 'm.ts': 1 }
        }
      ]);
    });

    it("applies each collection's own catch-up limit to the docs of that collection", async () => {
      const env = new TestEnvironment();
      await env.atTime(TOO_OLD_TIME, () => env.createData());
      // These ops are older than the users collection limit, but within the projects collection limit.
      await env.atTime(TOO_OLD_FOR_USERS_TIME, () => env.renameProject('project01', 'Renamed'));
      // The user doc's op at version 1 is older than the users collection limit.
      await env.atTime(TOO_OLD_FOR_USERS_TIME, () => env.renameUser('user01', 'Old name'));
      await env.renameUser('user01', 'Renamed');
      const projectDoc: Doc = env.ingestDoc(clientConnect(env.server, 'user01'), PROJECTS_COLLECTION, 'project01', 1);
      // Two clients hold the same user doc at different versions. The first holds version 1, so the next op it is
      // missing is the old op at version 1. The second holds version 2, so the next op it is missing is the recent op.
      const userDocFromV1: Doc = env.ingestDoc(clientConnect(env.server, 'user01'), USERS_COLLECTION, 'user01', 1);
      const userDocFromV2: Doc = env.ingestDoc(clientConnect(env.server, 'user01'), USERS_COLLECTION, 'user01', 2);

      // SUT
      await env.subscribeDoc(projectDoc);
      // The server refuses the catch-up, so the subscribe fails. (These test clients are plain ShareDB clients, which
      // only report the refusal. The frontend responds to the refusal by getting the doc's current snapshot.)
      await expect(env.subscribeDoc(userDocFromV1)).rejects.toMatchObject({
        code: CATCH_UP_VERSION_TOO_OLD_ERROR_CODE
      });
      await env.subscribeDoc(userDocFromV2);

      expect(projectDoc.version).toBe(2);
      expect(projectDoc.data.name).toBe('Renamed');
      expect(userDocFromV1.subscribed).toBe(false);
      // The refused client keeps the version and data it held. (ingestDoc gave it no data.)
      expect(userDocFromV1.version).toBe(1);
      expect(userDocFromV1.data.displayName).toBeUndefined();
      expect(userDocFromV2.version).toBe(3);
      expect(userDocFromV2.data.displayName).toBe('Renamed');
    });

    it('fails a catch-up of a projection whose collection has no doc service', async () => {
      const env = new TestEnvironment();
      env.server.addProjection('someother_profiles', 'someothers', { name: true });
      const conn = clientConnect(env.server, 'user01');

      // SUT
      await expect(env.subscribeDoc(env.ingestDoc(conn, 'someother_profiles', 'someother01', 1))).rejects.toThrow(
        'No doc service for collection: someothers'
      );
    });
  });

  describe('activity logging', () => {
    it('reports the interop handle that a connection was made for', () => {
      const env = new TestEnvironment();
      const logged: LoggedActivity[] = env.captureActivityLog();
      // SUT
      env.server.connectAsServer('user01', 7);
      const entry: LoggedActivity | undefined = logged.find(item => item.event === 'connectionEstablished');
      expect(entry!.details['interopHandle']).toBe(7);
    });

    it('identifies an op the same way when it is submitted and when it is committed', async () => {
      const env = new TestEnvironment();
      await env.createData();
      const logged: LoggedActivity[] = env.captureActivityLog();
      const userConn = clientConnect(env.server, 'user01');
      // SUT
      await submitOp(userConn, PROJECTS_COLLECTION, 'project01', [
        {
          p: ['userPermissions', 'abc123'],
          oi: 'admin'
        }
      ]);
      const connectionId: string = (userConn as unknown as ConnectionInternal).id;
      const submitted: LoggedActivity | undefined = logged.find(item => item.event === 'opSubmitted');
      const committed: LoggedActivity | undefined = logged.find(item => item.event === 'opCommitted');
      expect(submitted!.details['srcClientId']).toBe(connectionId);
      expect(typeof submitted!.details['opSeq']).toBe('number');
      expect(committed!.details['srcClientId']).toBe(submitted!.details['srcClientId']);
      expect(committed!.details['opSeq']).toBe(submitted!.details['opSeq']);
    });

    it('reports which connection submitted an op, so that ops join to connectionEstablished', async () => {
      const env = new TestEnvironment();
      await env.createData();
      const logged: LoggedActivity[] = env.captureActivityLog();
      const userConn = clientConnect(env.server, 'user01');
      // SUT
      await submitOp(userConn, PROJECTS_COLLECTION, 'project01', [
        {
          p: ['userPermissions', 'abc123'],
          oi: 'admin'
        }
      ]);
      // srcClientId cannot be relied on for this: it is the op's source, which for a client that reconnected is the
      // id from its previous session rather than the id this connection was logged as.
      const established: LoggedActivity | undefined = logged.find(item => item.event === 'connectionEstablished');
      const submitted: LoggedActivity | undefined = logged.find(item => item.event === 'opSubmitted');
      expect(submitted!.details['clientId']).toBe(established!.details['clientId']);
    });

    it('reports the version an op was submitted against, and the version it committed as', async () => {
      const env = new TestEnvironment();
      await env.createData();
      const logged: LoggedActivity[] = env.captureActivityLog();
      const userConn = clientConnect(env.server, 'user01');
      // SUT
      await submitOp(userConn, PROJECTS_COLLECTION, 'project01', [
        {
          p: ['userPermissions', 'abc123'],
          oi: 'admin'
        }
      ]);
      const submitted: LoggedActivity | undefined = logged.find(item => item.event === 'opSubmitted');
      const committed: LoggedActivity | undefined = logged.find(item => item.event === 'opCommitted');
      expect(committed!.details['version']).toBe((submitted!.details['version'] as number) + 1);
    });

    it('identifies an op that fails validation', async () => {
      const env = new TestEnvironment();
      await env.createData();
      const logged: LoggedActivity[] = env.captureActivityLog();
      const userConn = clientConnect(env.server, 'user01');
      // SUT
      await expect(
        submitOp(userConn, PROJECTS_COLLECTION, 'project01', [
          {
            p: ['this_property_does_not_exist'],
            oi: 'invalid data'
          }
        ])
      ).rejects.toThrow();
      const connectionId: string = (userConn as unknown as ConnectionInternal).id;
      const failed: LoggedActivity | undefined = logged.find(item => item.event === 'opValidationFailed');
      expect(failed!.details['srcClientId']).toBe(connectionId);
      expect(typeof failed!.details['opSeq']).toBe('number');
    });

    it('reports the op source for a collection that does not record it on the op', async () => {
      const env = new TestEnvironment();
      await env.createData();
      const logged: LoggedActivity[] = env.captureActivityLog();
      const userConn = clientConnect(env.server, 'user01');
      // Only text collections keep the source in op metadata, but the source describes where any op came from. A
      // Paratext sync attributes its note thread and biblical term ops this way, and those are worth attributing
      // because a sync creates them in bulk.
      await submitOp(
        userConn,
        PROJECTS_COLLECTION,
        'project01',
        [
          {
            p: ['userPermissions', 'abc123'],
            oi: 'admin'
          }
        ],
        'someSource'
      );
      const committed: LoggedActivity | undefined = logged.find(item => item.event === 'opCommitted');
      expect(committed!.details['source']).toBe('someSource');
    });

    it('does not report an op source when none was submitted', async () => {
      const env = new TestEnvironment();
      await env.createData();
      const logged: LoggedActivity[] = env.captureActivityLog();
      const userConn = clientConnect(env.server, 'user01');
      // SUT
      await submitOp(userConn, PROJECTS_COLLECTION, 'project01', [
        {
          p: ['userPermissions', 'abc123'],
          oi: 'admin'
        }
      ]);
      const committed: LoggedActivity | undefined = logged.find(item => item.event === 'opCommitted');
      expect(committed!.details['source']).toBeUndefined();
    });

    it('does not report an interop handle for a connection made without one', () => {
      const env = new TestEnvironment();
      const logged: LoggedActivity[] = env.captureActivityLog();
      // SUT
      env.server.connectAsServer('user01');
      const entry: LoggedActivity | undefined = logged.find(item => item.event === 'connectionEstablished');
      expect(entry!.details['interopHandle']).toBeUndefined();
    });

    it('reports a doc request a client makes, naming the connection it came in on', async () => {
      const env = new TestEnvironment();
      await env.createData();
      const logged: LoggedActivity[] = env.captureActivityLog();
      const userConn = clientConnect(env.server, 'user01');
      // SUT
      await fetchDoc(userConn, USERS_COLLECTION, 'user01');
      const request: LoggedActivity | undefined = logged.find(
        item => item.event === 'clientRequest' && item.details['action'] === 'f'
      );
      const established: LoggedActivity | undefined = logged.find(item => item.event === 'connectionEstablished');
      expect(request!.details['collection']).toBe(USERS_COLLECTION);
      expect(request!.details['docId']).toBe('user01');
      expect(request!.details['clientId']).toBe(established!.details['clientId']);
    });

    it('reports a query a client makes', async () => {
      const env = new TestEnvironment();
      await env.createData();
      const logged: LoggedActivity[] = env.captureActivityLog();
      const userConn = clientConnect(env.server, 'user01');
      // SUT
      await createFetchQuery(userConn, PROJECTS_COLLECTION, {});
      const request: LoggedActivity | undefined = logged.find(
        item => item.event === 'clientRequest' && item.details['action'] === 'qf'
      );
      expect(request!.details['collection']).toBe(PROJECTS_COLLECTION);
      // The query itself is not reported, only that one was made, since a query can name arbitrary values.
      expect(request!.details['query']).toBeUndefined();
    });

    it('names a request identifier according to what the request is', () => {
      // SUT
      expect(identifiersInClientRequest({ a: 'op', seq: 7 })).toEqual({ opSeq: 7 });
      expect(identifiersInClientRequest({ a: 'qf', id: 'query1' })).toEqual({ queryId: 'query1' });
      expect(identifiersInClientRequest({ a: 'hs', id: 'earlierId' })).toEqual({ srcClientId: 'earlierId' });
      expect(identifiersInClientRequest({ a: 'hs', id: null })).toEqual({ srcClientId: undefined });
      // A presence update has an id and a sequence number of its own, which mean neither of the above. Don't
      // incorrectly report them as an op sequence or a query id.
      expect(identifiersInClientRequest({ a: 'p', id: 'presence1', ch: 'texts:abc' })).toEqual({});
      expect(identifiersInClientRequest({ a: 'ps', seq: 1, ch: 'texts:abc' })).toEqual({});
      expect(identifiersInClientRequest({ a: 'pu', seq: 2, ch: 'texts:abc' })).toEqual({});
    });

    it('reports what a connection was holding when it goes away', async () => {
      const env = new TestEnvironment();
      await env.createData();
      const logged: LoggedActivity[] = env.captureActivityLog();
      const userConn = clientConnect(env.server, 'user01');
      const doc: Doc = userConn.get(USERS_COLLECTION, 'user01');
      await new Promise<void>((resolve, reject) => doc.subscribe(err => (err == null ? resolve() : reject(err))));
      // SUT
      userConn.close();
      await flushPromises();
      const entry: LoggedActivity | undefined = logged.find(item => item.event === 'agentDisconnected');
      expect(entry!.details['subscribedDocsCount']).toBe(1);
      expect(entry!.details['subscribedCollectionsCount']).toBe(1);
      expect(entry!.details['subscribedQueriesCount']).toBe(0);
      expect(entry!.details['subscribedPresencesCount']).toBe(0);
    });

    it('measures what a read returned, for reads the interop fetch tracking does not cover', async () => {
      const env = new TestEnvironment();
      await env.createData();
      const reads: { collection: string; docsCount: number; docsBytes: number }[] = [];
      jest
        .spyOn(ResourceMonitor.instance, 'recordSnapshotRead')
        .mockImplementation((_clientId, collection, _snapshotType, snapshots) => {
          reads.push({
            collection: collection,
            docsCount: snapshots.length,
            docsBytes: snapshots.reduce((sum: number, snapshot: { data?: unknown }) => sum + sizeof(snapshot.data), 0)
          });
        });
      const userConn = clientConnect(env.server, 'user01');
      // SUT
      await fetchDoc(userConn, USERS_COLLECTION, 'user01');
      const read = reads.find(entry => entry.collection === USERS_COLLECTION);
      expect(read!.docsCount).toBe(1);
      expect(read!.docsBytes).toBeGreaterThan(0);
    });

    it('measures the ops loaded from the database and sent to a client', async () => {
      const env = new TestEnvironment();
      await env.createData();
      const loaded: { collection: string; docId: string; op: unknown }[] = [];
      jest.spyOn(ResourceMonitor.instance, 'recordOpLoaded').mockImplementation((_clientId, collection, docId, op) => {
        loaded.push({ collection: collection, docId: docId, op: op });
      });
      const watcher = clientConnect(env.server, 'user01');
      const watched: Doc = watcher.get(PROJECTS_COLLECTION, 'project01');
      await new Promise<void>((resolve, reject) => watched.subscribe(err => (err == null ? resolve() : reject(err))));
      const editor = clientConnect(env.server, 'user01');
      // SUT. The op is loaded and sent on to the connection watching the doc.
      await submitOp(editor, PROJECTS_COLLECTION, 'project01', [{ p: ['userPermissions', 'abc123'], oi: 'admin' }]);
      await flushPromises();
      expect(loaded.length).toBeGreaterThan(0);
      expect(loaded[0].collection).toBe(PROJECTS_COLLECTION);
      // Which document the ops came from, so that a connection loading a great deal from one document can be told
      // from one loading a little from many.
      expect(loaded[0].docId).toBe('project01');
      expect(loaded[0].op).toBeDefined();
    });

    it('reports the ops consumed to rebuild a document at an earlier version', async () => {
      const env = new TestEnvironment();
      await env.createData();
      const userConn = clientConnect(env.server, 'user01');
      await submitOp(userConn, PROJECTS_COLLECTION, 'project01', [{ p: ['userPermissions', 'abc123'], oi: 'admin' }]);
      const logged: LoggedActivity[] = env.captureActivityLog();
      // Snapshot requests for a doc collection are only allowed on the server's own connection, which is what makes
      // them in production: the dotnet backend fetching a past version of a doc.
      const serverConn = env.server.connectAsServer('user01');
      // SUT
      await new Promise<void>((resolve, reject) =>
        serverConn.fetchSnapshot(PROJECTS_COLLECTION, 'project01', 1, err => (err == null ? resolve() : reject(err)))
      );
      const rebuilds: LoggedActivity[] = logged.filter(item => item.event === 'snapshotRebuiltFromOps');
      expect(rebuilds.length).toBe(1);
      expect(rebuilds[0].details['docId']).toBe('project01');
      expect(rebuilds[0].details['opsCount']).toBe(1);
      expect(rebuilds[0].details['opsBytes']).toBeGreaterThan(0);
    });

    it('reports a subscribed query being re-polled, which the query middleware never sees', async () => {
      const env = new TestEnvironment();
      await env.createData();
      const polled: { collection: string; pollType: string }[] = [];
      jest
        .spyOn(ResourceMonitor.instance, 'recordQueryPolled')
        .mockImplementation((_clientId, collection, pollType) => {
          polled.push({ collection: collection, pollType: pollType });
        });
      const watcher = clientConnect(env.server, 'user01');
      await new Promise<void>((resolve, reject) =>
        watcher.createSubscribeQuery(PROJECTS_COLLECTION, {}, {}, err => (err == null ? resolve() : reject(err)))
      );
      const editor = clientConnect(env.server, 'user01');
      // SUT. Changing a document the query might match makes ShareDB poll the subscription again.
      await submitOp(editor, PROJECTS_COLLECTION, 'project01', [{ p: ['userPermissions', 'abc123'], oi: 'admin' }]);
      await flushPromises();
      expect(polled.length).toBeGreaterThan(0);
      expect(polled[0].collection).toBe(PROJECTS_COLLECTION);
    });

    it('reports a re-polled query of a projection against the projection, not the collection behind it', async () => {
      const env = new TestEnvironment();
      await env.createData();
      const polled: string[] = [];
      jest.spyOn(ResourceMonitor.instance, 'recordQueryPolled').mockImplementation((_clientId, collection) => {
        polled.push(collection);
      });
      const watcher = clientConnect(env.server, 'user01');
      await new Promise<void>((resolve, reject) =>
        watcher.createSubscribeQuery(PROJECT_PROFILES_COLLECTION, {}, {}, err =>
          err == null ? resolve() : reject(err)
        )
      );
      const editor = clientConnect(env.server, 'user01');
      // SUT. Changing a document the query might match makes ShareDB poll the subscription again.
      await submitOp(editor, PROJECTS_COLLECTION, 'project01', [{ p: ['userPermissions', 'abc123'], oi: 'admin' }]);
      await flushPromises();
      expect(polled.length).toBeGreaterThan(0);
      expect(polled).toContain(PROJECT_PROFILES_COLLECTION);
      expect(polled).not.toContain(PROJECTS_COLLECTION);
    });

    it('reports an op submitted through a projection against the projection', async () => {
      const env = new TestEnvironment();
      await env.createData();
      allowAll(env.server, PROJECT_PROFILES_COLLECTION);
      const conn = clientConnect(env.server, 'user01');
      await flushPromises();
      const logged: LoggedActivity[] = env.captureActivityLog();
      // SUT
      await submitOp(conn, PROJECT_PROFILES_COLLECTION, 'project01', [
        { p: ['name'], od: 'Project 01', oi: 'Renamed' }
      ]);
      await flushPromises();
      const submitted: LoggedActivity[] = logged.filter(item => item.event === 'opSubmitted');
      const committed: LoggedActivity[] = logged.filter(item => item.event === 'opCommitted');
      expect(submitted.length).toBe(1);
      expect(committed.length).toBe(1);
      expect(submitted[0].details['collection']).toBe(PROJECT_PROFILES_COLLECTION);
      expect(committed[0].details['collection']).toBe(PROJECT_PROFILES_COLLECTION);
    });

    it('measures a query being run against the database', async () => {
      const env = new TestEnvironment();
      await env.createData();
      const queries: string[] = [];
      jest.spyOn(ResourceMonitor.instance, 'recordQueryRun').mockImplementation((_clientId, collection) => {
        queries.push(collection);
      });
      const userConn = clientConnect(env.server, 'user01');
      // SUT
      await createFetchQuery(userConn, PROJECTS_COLLECTION, {});
      expect(queries).toContain(PROJECTS_COLLECTION);
    });

    it('measures a query of a projection against the projection, not the collection behind it', async () => {
      const env = new TestEnvironment();
      await env.createData();
      const queries: string[] = [];
      jest.spyOn(ResourceMonitor.instance, 'recordQueryRun').mockImplementation((_clientId, collection) => {
        queries.push(collection);
      });
      const userConn = clientConnect(env.server, 'user01');
      // SUT
      await createFetchQuery(userConn, PROJECT_PROFILES_COLLECTION, {});
      expect(queries).toContain(PROJECT_PROFILES_COLLECTION);
      expect(queries).not.toContain(PROJECTS_COLLECTION);
    });

    it('reports a handshake', async () => {
      const env = new TestEnvironment();
      await env.createData();
      const logged: LoggedActivity[] = env.captureActivityLog();
      // SUT
      clientConnect(env.server, 'user01');
      // The handshake is sent over the stream rather than as part of connecting, so it has not arrived yet.
      await flushPromises();
      const handshakes: LoggedActivity[] = logged.filter(
        item => item.event === 'clientRequest' && item.details['action'] === 'hs'
      );
      // A connection sends this more than once, so the count is not asserted, only that it is reported.
      expect(handshakes.length).toBeGreaterThan(0);
      // Absent because this connection is new and so has no earlier id it is asking to keep.
      expect(handshakes[0].details['srcClientId']).toBeUndefined();
    });

    it('reports a request refused for naming a collection the server does not serve', async () => {
      const env = new TestEnvironment();
      await env.createData();
      const conn = clientConnect(env.server, 'user01');
      await flushPromises();
      const logged: LoggedActivity[] = env.captureActivityLog();
      // SUT
      await expect(fetchDoc(conn, 'user_secrets', 'user01')).rejects.toThrow();
      await flushPromises();
      const refusals: LoggedActivity[] = logged.filter(item => item.event === 'requestRefused');
      expect(refusals.length).toBe(1);
      expect(refusals[0].details['reason']).toContain('Unknown collection: user_secrets');
      expect(refusals[0].details['collection']).toBe('user_secrets');
      expect(refusals[0].details['userId']).toBe('user01');
      // The refusal ends the receive middleware chain, so what was asked for is only reported if the reporting runs
      // before the check that refuses it.
      const fetches: LoggedActivity[] = logged.filter(
        item => item.event === 'clientRequest' && item.details['collection'] === 'user_secrets'
      );
      expect(fetches.length).toBeGreaterThan(0);
    });

    it('reports a query refused for using an operator that is not allowed', async () => {
      const env = new TestEnvironment();
      await env.createData();
      const conn = clientConnect(env.server, 'user01');
      await flushPromises();
      const logged: LoggedActivity[] = env.captureActivityLog();
      // SUT
      await expect(fetchQuery(conn, PROJECTS_COLLECTION, { $distinct: { field: 'name' } })).rejects.toThrow();
      await flushPromises();
      const refusals: LoggedActivity[] = logged.filter(item => item.event === 'requestRefused');
      expect(refusals.length).toBe(1);
      expect(refusals[0].details['reason']).toContain('Query operator is not allowed: $distinct');
      expect(refusals[0].details['collection']).toBe(PROJECTS_COLLECTION);
    });

    it('reports a query refused because the query rule for that collection did not allow it', async () => {
      const env = new TestEnvironment();
      await env.createData();
      env.server.allowQuery(PROJECTS_COLLECTION, () => false);
      const conn = clientConnect(env.server, 'user01');
      await flushPromises();
      const logged: LoggedActivity[] = env.captureActivityLog();
      // SUT
      await expect(fetchQuery(conn, PROJECTS_COLLECTION, {})).rejects.toThrow();
      await flushPromises();
      const refusals: LoggedActivity[] = logged.filter(item => item.event === 'requestRefused');
      expect(refusals.length).toBe(1);
      expect(refusals[0].details['reason']).toContain('Query is not allowed');
      expect(refusals[0].details['collection']).toBe(PROJECTS_COLLECTION);
    });

    it('reports an op as received, as well as when it is submitted and committed', async () => {
      const env = new TestEnvironment();
      await env.createData();
      const logged: LoggedActivity[] = env.captureActivityLog();
      const userConn = clientConnect(env.server, 'user01');
      // SUT
      await submitOp(userConn, PROJECTS_COLLECTION, 'project01', [{ p: ['userPermissions', 'abc123'], oi: 'admin' }]);
      const received: LoggedActivity | undefined = logged.find(
        item => item.event === 'clientRequest' && item.details['action'] === 'op'
      );
      const submitted: LoggedActivity | undefined = logged.find(item => item.event === 'opSubmitted');
      const committed: LoggedActivity | undefined = logged.find(item => item.event === 'opCommitted');
      expect(received!.details['collection']).toBe(PROJECTS_COLLECTION);
      expect(received!.details['docId']).toBe('project01');
      // The three entries for one op are lined up by the connection and the op's sequence number.
      expect(received!.details['clientId']).toBe(submitted!.details['clientId']);
      expect(received!.details['opSeq']).toBe(submitted!.details['opSeq']);
      expect(received!.details['clientId']).toBe(committed!.details['clientId']);
      expect(received!.details['opSeq']).toBe(committed!.details['opSeq']);
    });
  });
});

class TestEnvironment {
  readonly mockedUserService = mock(UserService);
  readonly mockedProjectService = mock(ProjectService);
  readonly db: ShareDBMingo;
  readonly mockedSchemaVersionRepository = mock(SchemaVersionRepository);
  readonly mongo = mock(Db);
  readonly server: RealtimeServer;

  constructor(migrationsDisabled = false, dataValidationDisabled = false) {
    const ShareDBMingoType = OpCollectionDB(MetadataDB(ShareDBMingo.extendMemoryDB(ShareDB.MemoryDB)));
    this.db = new ShareDBMingoType();
    when(this.mockedSchemaVersionRepository.getAll()).thenResolve([
      { _id: PROJECTS_COLLECTION, collection: PROJECTS_COLLECTION, version: 1 }
    ]);
    when(this.mockedUserService.collection).thenReturn(USERS_COLLECTION);
    const userService = new UserService();
    when(this.mockedUserService.validationSchema).thenReturn(userService.validationSchema);
    when(this.mockedUserService.catchUpMaxAgeDays).thenReturn(ARBITRARY_USERS_CATCH_UP_MAX_AGE_DAYS);
    when(this.mockedProjectService.catchUpMaxAgeDays).thenReturn(ARBITRARY_PROJECTS_CATCH_UP_MAX_AGE_DAYS);

    // Add some extra values to the project schema for testing uncommon validation cases
    when(this.mockedProjectService.validationSchema).thenReturn({
      bsonType: ProjectService.validationSchema.bsonType,
      required: ProjectService.validationSchema.required,
      properties: {
        ...ProjectService.validationSchema.properties,
        enumExample: {
          bsonType: 'string',
          enum: ['first', 'second']
        },
        noDataValidationExample: {},
        numberExample: {
          bsonType: 'number'
        },
        objectExample: {
          bsonType: 'object',
          properties: {
            aNumber: {
              bsonType: 'int'
            },
            aBool: {
              bsonType: 'bool'
            },
            childArray: {
              bsonType: 'array',
              items: {
                bsonType: 'object',
                properties: {
                  aNumber: {
                    bsonType: 'int'
                  },
                  aString: {
                    bsonType: 'string'
                  }
                }
              },
              additionalProperties: false
            }
          },
          additionalProperties: false
        },
        kvpExample: {
          bsonType: 'object',
          patternProperties: {
            '^[0-9a-z]+$': {
              bsonType: 'object',
              properties: {
                aNumber: {
                  bsonType: 'int'
                }
              },
              additionalProperties: false
            }
          },
          additionalProperties: false
        }
      }
    });
    when(this.mockedProjectService.collection).thenReturn(PROJECTS_COLLECTION);
    this.server = new RealtimeServer(
      'TEST',
      migrationsDisabled,
      dataValidationDisabled,
      [instance(this.mockedUserService), instance(this.mockedProjectService)],
      PROJECTS_COLLECTION,
      this.db,
      instance(this.mockedSchemaVersionRepository)
    );
    allowAll(this.server, USERS_COLLECTION);
    allowAll(this.server, PROJECTS_COLLECTION);
    this.server.addProjection(PROJECT_PROFILES_COLLECTION, PROJECTS_COLLECTION, { name: true });
    this.server.allowQuery(PROJECT_PROFILES_COLLECTION, () => true);
  }

  async createData(): Promise<void> {
    const conn = this.server.connect();
    await createDoc<User>(
      conn,
      USERS_COLLECTION,
      'user01',
      createTestUser({
        sites: {
          sf: {
            projects: []
          }
        }
      })
    );

    await this.createProject('project01', 'Project 01');
  }

  /** Collect what is passed to ActivityLogger, rather than writing it to a log file. */
  captureActivityLog(): LoggedActivity[] {
    const logged: LoggedActivity[] = [];
    jest.spyOn(ActivityLogger.instance, 'enabled', 'get').mockReturnValue(true);
    jest
      .spyOn(ActivityLogger.instance, 'log')
      .mockImplementation((event: string, details: Record<string, unknown> = {}) => {
        logged.push({ event: event, details: details });
      });
    return logged;
  }

  async migrateDoc(collection: string, id: string, version: number, ops: Op[]): Promise<void> {
    const conn = this.server.connect();
    const doc = conn.get(collection, id);
    await docFetch(doc);
    await submitTestMigrationOp(version, doc, ops);
  }

  createDoc<T>(collection: string, id: string, data: T): Promise<void> {
    const conn = this.server.connect();
    return createDoc(conn, collection, id, data);
  }

  async submitJson0Op<T>(collection: string, id: string, build: (op: Json0OpBuilder<T>) => void): Promise<boolean> {
    const conn = this.server.connect();
    return submitJson0Op(conn, collection, id, build);
  }

  /** Runs an action with ShareDB stamping the ops it commits as made at a given time. */
  async atTime(time: number, action: () => Promise<unknown>): Promise<void> {
    const dateNowSpy = jest.spyOn(Date, 'now').mockReturnValue(time);
    try {
      await action();
    } finally {
      dateNowSpy.mockRestore();
    }
  }

  createProject(id: string, name: string = id): Promise<void> {
    return this.createDoc<Project>(PROJECTS_COLLECTION, id, {
      name: name,
      userRoles: { user01: 'admin' },
      rolePermissions: {},
      userPermissions: {}
    });
  }

  async renameProject(id: string, name: string): Promise<void> {
    await this.submitJson0Op<Project>(PROJECTS_COLLECTION, id, op => op.set<string>(p => p.name, name));
  }

  async renameUser(id: string, displayName: string): Promise<void> {
    await this.submitJson0Op<User>(USERS_COLLECTION, id, op => op.set<string>(u => u.displayName, displayName));
  }

  /**
   * Makes a connection's doc look as though the client last received the doc at `version`, as a client with the doc in
   * its offline store would. A later subscribe or fetch of the doc then names that version, so the server is asked for
   * the ops since that version, rather than for the doc's snapshot. (In contrast, a doc from conn.get alone holds no
   * version, and a subscribe or fetch of that doc asks for the snapshot.)
   *
   * The doc is given that version by loading a snapshot at that version, holding `data`, into the doc. The data is empty
   * unless given; the tests usually only check the version and the data that the server's ops then set, such as a
   * project's name. A client resending an op holds data with that op already applied, so a test of a resent op gives
   * that data.
   */
  ingestDoc(conn: Connection, collection: string, id: string, version: number, data: object = {}): Doc {
    const doc: Doc = conn.get(collection, id);
    doc.ingestSnapshot({ v: version, type: 'json0', data: data } as any, err => {
      if (err != null) throw err;
    });
    return doc;
  }

  subscribeDoc(doc: Doc): Promise<void> {
    return this.catchUpDoc(doc, 'subscribe');
  }

  /**
   * Sends an op as a client resends an op that it had sent before (as a client does with an op from its offline store):
   * with the source and sequence number the op was first sent with. This uses ShareDB client's pendingOps and flush, as
   * the frontend does to send the ops from its offline store (SharedbRealtimeDocAdapter.updatePendingOps).
   */
  resendOp(doc: Doc, op: Op[], src: string, seq: number): void {
    const docInternals = doc as unknown as { pendingOps: unknown[]; flush(): void };
    docInternals.pendingOps.push({ op: op, type: doc.type, src: src, seq: seq, callbacks: [] });
    docInternals.flush();
  }

  /** Removes a doc from its connection, so that the connection can get a new doc with the same id. */
  destroyDoc(doc: Doc): Promise<void> {
    // ShareDB client's Doc.destroy takes a callback, which it calls once the doc is unsubscribed and removed from the
    // connection. Our typings declare destroy without that parameter, so give the doc a type that has it.
    const destroyable = doc as unknown as { destroy(callback: (err?: unknown) => void): void };
    return new Promise<void>((resolve, reject) => destroyable.destroy(err => (err == null ? resolve() : reject(err))));
  }

  /**
   * Records each error the doc emits from now on. ShareDB client emits an error from the doc, rather than passing it to
   * a callback, when no callback is waiting for the request that failed, such as a fetch that ShareDB client makes by
   * itself.
   */
  watchDocErrors(doc: Doc): unknown[] {
    const errors: unknown[] = [];
    doc.on('error', err => errors.push(err));
    return errors;
  }

  /** Resolves to whether the doc has no op waiting to be acknowledged, within the given time. */
  waitForNoWritePending(doc: Doc, timeoutMs: number = 1000): Promise<boolean> {
    return new Promise<boolean>(resolve => {
      if (!(doc as unknown as { hasWritePending(): boolean }).hasWritePending()) {
        resolve(true);
        return;
      }
      const timer = setTimeout(() => resolve(false), timeoutMs);
      doc.once('no write pending', () => {
        clearTimeout(timer);
        resolve(true);
      });
    });
  }

  catchUpDoc(doc: Doc, action: 'subscribe' | 'fetch'): Promise<void> {
    return new Promise<void>((resolve, reject) => doc[action](err => (err == null ? resolve() : reject(err))));
  }

  /**
   * Creates projects `bulk01`, `bulk02` and so on, all more than the catch-up limit old at version 1. The first
   * `tooOldCount` of them are then renamed to "Old name <id>" too long ago to catch up, and the other `recentCount` are
   * renamed to "Renamed <id>" now. Returns their ids, too-old ones first.
   */
  async createBulkProjects(tooOldCount: number, recentCount: number): Promise<string[]> {
    const ids: string[] = Array.from(
      { length: tooOldCount + recentCount },
      (_, index) => `bulk${String(index + 1).padStart(2, '0')}`
    );
    for (const [index, id] of ids.entries()) {
      await this.atTime(TOO_OLD_TIME, () => this.createProject(id));
      if (index < tooOldCount) {
        await this.atTime(TOO_OLD_TIME, () => this.renameProject(id, `Old name ${id}`));
      } else {
        await this.renameProject(id, `Renamed ${id}`);
      }
    }
    return ids;
  }

  /**
   * Subscribes to or fetches the docs in one bulk request, and returns the actions of the requests the connection sent
   * along with how each doc's request ended.
   */
  async catchUpInBulk(
    conn: Connection,
    docs: Doc[],
    action: 'subscribe' | 'fetch'
  ): Promise<{ sentActions: string[]; outcomes: PromiseSettledResult<void>[] }> {
    await this.whenConnected(conn);
    const sent: any[] = this.watchSentMessages(conn);
    conn.startBulk();
    const requests: Promise<void>[] = docs.map(doc => this.catchUpDoc(doc, action));
    conn.endBulk();
    const outcomes: PromiseSettledResult<void>[] = await Promise.allSettled(requests);
    return { sentActions: sent.map(message => message.a), outcomes: outcomes };
  }

  whenConnected(conn: Connection): Promise<void> {
    if (conn.state === 'connected') return Promise.resolve();
    return new Promise<void>(resolve => conn.once('connected', () => resolve()));
  }

  /** Collects the messages that a connection sends to the server from now on. */
  watchSentMessages(conn: Connection): any[] {
    const sent: any[] = [];
    conn.on('send', (message: any) => sent.push(message));
    return sent;
  }
}
