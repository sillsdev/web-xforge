import { isEqual } from 'lodash-es';
import { CATCH_UP_VERSION_TOO_OLD_ERROR_CODE } from 'realtime-server/lib/esm/common/catch-up-errors';
import { Connection, Doc } from 'sharedb/lib/client';
import { SharedbRealtimeDocAdapter } from './sharedb-realtime-remote-store';

const COLLECTION = 'projects';
const DOC_ID = 'project01';

describe('SharedbRealtimeDocAdapter', () => {
  it('gets the current snapshot when the server refuses to catch a subscribe up from the version held', async () => {
    const env = new TestEnvironment();
    await env.ingestSnapshot(3, { name: 'Old name' });

    const subscribed: Promise<void> = env.adapter.subscribe();
    expect(env.lastSent).toEqual({ a: 's', c: COLLECTION, d: DOC_ID, v: 3 });
    env.receive({ a: 's', c: COLLECTION, d: DOC_ID, error: env.catchUpTooOldError });
    await env.settle();
    expect(env.lastSent).toEqual({ a: 's', c: COLLECTION, d: DOC_ID, v: null });
    env.receive({ a: 's', c: COLLECTION, d: DOC_ID, data: { v: 10, data: { name: 'New name' } } });
    await subscribed;

    expect(env.adapter.data).toEqual({ name: 'New name' });
    expect(env.adapter.version).toBe(10);
    expect(env.adapter.subscribed).toBe(true);
    expect(env.createCount).toBe(1);
  });

  it('gets the current snapshot when the server refuses to catch a fetch up from the version held', async () => {
    const env = new TestEnvironment();
    await env.ingestSnapshot(3, { name: 'Old name' });

    const fetched: Promise<void> = env.adapter.fetch();
    expect(env.lastSent).toEqual({ a: 'f', c: COLLECTION, d: DOC_ID, v: 3 });
    env.receive({ a: 'f', c: COLLECTION, d: DOC_ID, error: env.catchUpTooOldError });
    await env.settle();
    expect(env.lastSent).toEqual({ a: 'f', c: COLLECTION, d: DOC_ID, v: null });
    env.receive({ a: 'f', c: COLLECTION, d: DOC_ID, data: { v: 10, data: { name: 'New name' } } });
    await fetched;

    expect(env.adapter.data).toEqual({ name: 'New name' });
    expect(env.adapter.version).toBe(10);
    expect(env.createCount).toBe(1);
  });

  it('gets the current snapshot when the server refuses to catch up a resubscription after reconnecting', async () => {
    const env = new TestEnvironment();
    await env.ingestSnapshot(3, { name: 'Old name' });
    const subscribed: Promise<void> = env.adapter.subscribe();
    env.receive({ a: 's', c: COLLECTION, d: DOC_ID });
    await subscribed;

    // SUT
    env.reconnect();
    expect(env.lastSent).toEqual({ a: 's', c: COLLECTION, d: DOC_ID, v: 3 });
    env.receive({ a: 's', c: COLLECTION, d: DOC_ID, error: env.catchUpTooOldError });
    await env.settle();
    expect(env.lastSent).toEqual({ a: 's', c: COLLECTION, d: DOC_ID, v: null });
    env.receive({ a: 's', c: COLLECTION, d: DOC_ID, data: { v: 10, data: { name: 'New name' } } });
    await env.settle();

    expect(env.adapter.data).toEqual({ name: 'New name' });
    expect(env.adapter.subscribed).toBe(true);
    expect(env.createCount).toBe(1);
  });

  it('reports the doc deleted when the current snapshot gotten after a refused resubscription is of a deleted doc', async () => {
    const env = new TestEnvironment();
    await env.ingestSnapshot(3, { name: 'Old name' });
    const subscribed: Promise<void> = env.adapter.subscribe();
    env.receive({ a: 's', c: COLLECTION, d: DOC_ID });
    await subscribed;

    // SUT
    env.reconnect();
    // On reconnecting, ShareDB client resubscribes the doc by itself, from the version it holds. The server refuses.
    expect(env.lastSent).toEqual({ a: 's', c: COLLECTION, d: DOC_ID, v: 3 });
    env.receive({ a: 's', c: COLLECTION, d: DOC_ID, error: env.catchUpTooOldError });
    await env.settle();
    expect(env.lastSent).toEqual({ a: 's', c: COLLECTION, d: DOC_ID, v: null });
    // A deleted doc's snapshot: a version, and no type or data.
    env.receive({ a: 's', c: COLLECTION, d: DOC_ID, data: { v: 10, type: null } });
    await env.settle();

    expect(env.adapter.type).toBeNull();
    expect(env.adapter.version).toBe(10);
    expect(env.deleteCount).toBe(1);
    expect(env.createCount).toBe(0);
  });

  it('reports the doc deleted when the current snapshot gotten after a refused subscribe is of a deleted doc', async () => {
    const env = new TestEnvironment();
    await env.ingestSnapshot(3, { name: 'Old name' });

    // SUT
    const subscribed: Promise<void> = env.adapter.subscribe();
    env.receive({ a: 's', c: COLLECTION, d: DOC_ID, error: env.catchUpTooOldError });
    await env.settle();
    env.receive({ a: 's', c: COLLECTION, d: DOC_ID, data: { v: 10, type: null } });
    await subscribed;

    expect(env.adapter.type).toBeNull();
    expect(env.deleteCount).toBe(1);
    expect(env.createCount).toBe(0);
  });

  it('keeps pending ops, and subscribes again once they are acknowledged', async () => {
    const env = new TestEnvironment();
    // As stored offline, the snapshot already includes the change made by the pending op.
    await env.ingestSnapshot(3, { name: 'Offline name' });
    env.adapter.updatePendingOps([{ op: [{ p: ['name'], od: 'Old name', oi: 'Offline name' }] }]);
    const sentOp: any = env.lastSent;
    expect(sentOp).toEqual(jasmine.objectContaining({ a: 'op', c: COLLECTION, d: DOC_ID, v: 3 }));

    // SUT
    const subscribed: Promise<void> = env.adapter.subscribe();
    expect(env.lastSent).toEqual({ a: 's', c: COLLECTION, d: DOC_ID, v: 3 });
    const sentCount: number = env.sent.length;
    env.receive({ a: 's', c: COLLECTION, d: DOC_ID, error: env.catchUpTooOldError });
    await env.settle();
    expect(env.sent.length).toBe(sentCount);
    // The op is submitted at the version the doc holds, and the server sends the ops the doc is missing before
    // acknowledging it.
    env.receive({ a: 'op', c: COLLECTION, d: DOC_ID, src: 'other', seq: 1, v: 3, op: [{ p: ['note'], oi: 'Remote' }] });
    env.receive({ a: 'op', c: COLLECTION, d: DOC_ID, src: env.connectionId, seq: sentOp.seq, v: 4 });
    await env.settle();
    expect(env.lastSent).toEqual({ a: 's', c: COLLECTION, d: DOC_ID, v: 5 });
    env.receive({ a: 's', c: COLLECTION, d: DOC_ID });
    await subscribed;

    expect(env.adapter.data).toEqual({ name: 'Offline name', note: 'Remote' });
    expect(env.adapter.subscribed).toBe(true);
    expect(env.createCount).toBe(0);
  });

  it('keeps the doc loaded while waiting for the current snapshot, also when the connection drops meanwhile', async () => {
    const env = new TestEnvironment();
    await env.ingestSnapshot(3, { name: 'Old name' });
    const subscribed: Promise<void> = env.adapter.subscribe();
    env.receive({ a: 's', c: COLLECTION, d: DOC_ID, error: env.catchUpTooOldError });
    await env.settle();
    expect(env.lastSent).toEqual({ a: 's', c: COLLECTION, d: DOC_ID, v: null });
    expect(env.adapter.data).toEqual({ name: 'Old name' });
    expect(env.adapter.type).not.toBeNull();

    // SUT
    env.reconnect();
    expect(env.adapter.data).toEqual({ name: 'Old name' });
    // On reconnecting, ShareDB sends the subscribe again with the doc's version, which the server refuses again.
    expect(env.lastSent).toEqual({ a: 's', c: COLLECTION, d: DOC_ID, v: 3 });
    env.receive({ a: 's', c: COLLECTION, d: DOC_ID, error: env.catchUpTooOldError });
    await env.settle();
    expect(env.lastSent).toEqual({ a: 's', c: COLLECTION, d: DOC_ID, v: null });
    expect(env.adapter.data).toEqual({ name: 'Old name' });
    env.receive({ a: 's', c: COLLECTION, d: DOC_ID, data: { v: 10, data: { name: 'New name' } } });
    await subscribed;

    expect(env.adapter.data).toEqual({ name: 'New name' });
    expect(env.adapter.version).toBe(10);
    expect(env.adapter.subscribed).toBe(true);
    expect(env.createCount).toBe(1);
  });

  it('keeps an op submitted while waiting for the current snapshot', async () => {
    const env = new TestEnvironment();
    await env.ingestSnapshot(3, { name: 'Old name' });
    const subscribed: Promise<void> = env.adapter.subscribe();
    env.receive({ a: 's', c: COLLECTION, d: DOC_ID, error: env.catchUpTooOldError });
    await env.settle();
    expect(env.lastSent).toEqual({ a: 's', c: COLLECTION, d: DOC_ID, v: null });

    // SUT
    const submitted: Promise<void> = env.adapter.submitOp([{ p: ['name'], od: 'Old name', oi: 'Typed name' }]);
    expect(env.adapter.data).toEqual({ name: 'Typed name' });
    await env.settle();
    const sentOp: any = env.lastSent;
    expect(sentOp).toEqual(jasmine.objectContaining({ a: 'op', c: COLLECTION, d: DOC_ID, v: 3 }));
    // The snapshot does not include the op, so the doc keeps its data, and ShareDB asks for the missing ops.
    env.receive({ a: 's', c: COLLECTION, d: DOC_ID, data: { v: 4, data: { name: 'Old name', note: 'Remote' } } });
    expect(env.adapter.data).toEqual({ name: 'Typed name' });
    expect(env.lastSent).toEqual({ a: 'f', c: COLLECTION, d: DOC_ID, v: 3 });
    env.receive({ a: 'f', c: COLLECTION, d: DOC_ID, error: env.catchUpTooOldError });
    await env.settle();
    // The server accepts the op however old the version it was submitted at, and sends the ops the doc is missing
    // before acknowledging it.
    env.receive({ a: 'op', c: COLLECTION, d: DOC_ID, src: 'other', seq: 1, v: 3, op: [{ p: ['note'], oi: 'Remote' }] });
    env.receive({ a: 'op', c: COLLECTION, d: DOC_ID, src: env.connectionId, seq: sentOp.seq, v: 4 });
    await expectAsync(submitted).toBeResolved();
    await env.settle();
    expect(env.lastSent).toEqual({ a: 's', c: COLLECTION, d: DOC_ID, v: 5 });
    env.receive({ a: 's', c: COLLECTION, d: DOC_ID });
    await subscribed;

    expect(env.adapter.data).toEqual({ name: 'Typed name', note: 'Remote' });
    expect(env.adapter.version).toBe(5);
    expect(env.adapter.subscribed).toBe(true);
    expect(env.createCount).toBe(0);
  });

  for (const [tooOldCount, recentCount] of [
    [1, 9],
    [2, 8],
    [8, 2],
    [9, 1],
    [10, 0]
  ]) {
    for (const action of ['subscribe', 'fetch'] as const) {
      it(`gets the current snapshot for the ${tooOldCount} docs of a bulk ${action} of ${tooOldCount + recentCount} refused for being too old`, async () => {
        const env = new TestEnvironment();
        const docs = await env.createBulkAdapters(tooOldCount + recentCount);
        const tooOld = docs.slice(0, tooOldCount);
        const recent = docs.slice(tooOldCount);
        const singleAction: string = action === 'subscribe' ? 's' : 'f';
        const bulkAction: string = action === 'subscribe' ? 'bs' : 'bf';

        env.connection.startBulk();
        const requests: Promise<void>[] = docs.map(entry => entry.adapter[action]());
        env.connection.endBulk();
        expect(env.lastSent).toEqual({ a: bulkAction, c: COLLECTION, b: env.bulkVersions(docs) });
        const sentBefore: number = env.sent.length;

        // SUT
        // As the server answers: the too-old docs get an error of their own (which, when all of the docs are too old,
        // is the refusal of the whole request). The other docs are sent the op they are missing, then the request is
        // answered.
        env.receive({ a: bulkAction, c: COLLECTION, b: env.bulkVersions(tooOld), error: env.catchUpTooOldError });
        if (recent.length > 0) {
          for (const entry of recent) {
            env.receive({
              a: 'op',
              c: COLLECTION,
              d: entry.id,
              v: 3,
              src: 'other',
              seq: 1,
              op: [{ p: ['name'], od: 'Old name', oi: 'Renamed' }]
            });
          }
          env.receive({ a: bulkAction, c: COLLECTION, b: env.bulkVersions(recent) });
        }
        await env.settle();
        // Each too-old doc asks for its current snapshot with a request of its own, naming no version.
        expect(env.sent.slice(sentBefore)).toEqual(
          tooOld.map(entry => ({ a: singleAction, c: COLLECTION, d: entry.id, v: null }))
        );
        for (const entry of tooOld) {
          env.receive({ a: singleAction, c: COLLECTION, d: entry.id, data: { v: 10, data: { name: 'Current name' } } });
        }
        await Promise.all(requests);

        for (const entry of tooOld) {
          expect(entry.adapter.data).toEqual({ name: 'Current name' });
          expect(entry.adapter.version).toBe(10);
          expect(entry.createCount).toBe(1);
        }
        for (const entry of recent) {
          expect(entry.adapter.data).toEqual({ name: 'Renamed' });
          expect(entry.adapter.version).toBe(4);
          expect(entry.createCount).toBe(0);
        }
        if (action === 'subscribe') {
          expect(docs.every(entry => entry.adapter.subscribed)).toBe(true);
        }
      });
    }
  }

  it('gets the current snapshot for each doc refused for being too old when a reconnect resubscribes in bulk', async () => {
    const env = new TestEnvironment();
    const docs = await env.createBulkAdapters(5);
    env.connection.startBulk();
    const subscribed: Promise<void>[] = docs.map(entry => entry.adapter.subscribe());
    env.connection.endBulk();
    env.receive({ a: 'bs', c: COLLECTION, b: env.bulkVersions(docs) });
    await Promise.all(subscribed);
    const tooOld = docs.slice(0, 2);
    const recent = docs.slice(2);

    // SUT
    env.reconnect();
    // ShareDB resubscribes every subscribed doc in one bulk request, with no callback waiting for it, so a refusal
    // reaches each doc as an error event.
    expect(env.lastSent).toEqual({ a: 'bs', c: COLLECTION, b: env.bulkVersions(docs) });
    const sentBefore: number = env.sent.length;
    env.receive({ a: 'bs', c: COLLECTION, b: env.bulkVersions(tooOld), error: env.catchUpTooOldError });
    for (const entry of recent) {
      env.receive({
        a: 'op',
        c: COLLECTION,
        d: entry.id,
        v: 3,
        src: 'other',
        seq: 1,
        op: [{ p: ['name'], od: 'Old name', oi: 'Renamed' }]
      });
    }
    env.receive({ a: 'bs', c: COLLECTION, b: env.bulkVersions(recent) });
    await env.settle();
    expect(env.sent.slice(sentBefore)).toEqual(tooOld.map(entry => ({ a: 's', c: COLLECTION, d: entry.id, v: null })));
    for (const entry of tooOld) {
      env.receive({ a: 's', c: COLLECTION, d: entry.id, data: { v: 10, data: { name: 'Current name' } } });
    }
    await env.settle();

    for (const entry of tooOld) {
      expect(entry.adapter.data).toEqual({ name: 'Current name' });
      expect(entry.adapter.version).toBe(10);
      expect(entry.createCount).toBe(1);
    }
    for (const entry of recent) {
      expect(entry.adapter.data).toEqual({ name: 'Renamed' });
      expect(entry.adapter.version).toBe(4);
      expect(entry.createCount).toBe(0);
    }
    expect(docs.every(entry => entry.adapter.subscribed)).toBe(true);
  });

  for (const action of ['subscribe', 'fetch'] as const) {
    it(`serves a bulk ${action} of docs held at no version and a bulk ${action} of docs held at a version`, async () => {
      const env = new TestEnvironment();
      // bulk01 and bulk02 are held at version 3. bulk01 will be too old to catch up, and bulk02 recent enough.
      const held = await env.createBulkAdapters(2);
      const fresh = ['fresh01', 'fresh02'].map(id => ({
        id: id,
        adapter: new SharedbRealtimeDocAdapter(env.connection.get(COLLECTION, id))
      }));
      const singleAction: string = action === 'subscribe' ? 's' : 'f';
      const bulkAction: string = action === 'subscribe' ? 'bs' : 'bf';
      const sentBefore: number = env.sent.length;
      env.connection.startBulk();
      const requests: Promise<void>[] = [...fresh, ...held].map(entry => entry.adapter[action]());
      env.connection.endBulk();
      // ShareDB client never mixes the two kinds of doc in one message. It names the docs held at no version in a list
      // (asking for snapshots), and in a separate message the docs held at a version in a map of id to version (asking
      // for ops).
      expect(env.sent.slice(sentBefore)).toEqual([
        { a: bulkAction, c: COLLECTION, b: ['fresh01', 'fresh02'] },
        { a: bulkAction, c: COLLECTION, b: env.bulkVersions(held) }
      ]);

      // SUT
      // The server answers the list with the docs' snapshots.
      env.receive({
        a: bulkAction,
        c: COLLECTION,
        data: { fresh01: { v: 5, data: { name: 'Fresh 01' } }, fresh02: { v: 6, data: { name: 'Fresh 02' } } }
      });
      // The server refuses the too-old doc of the map, sends the recent doc the op it is missing, and answers the rest
      // of the map.
      env.receive({ a: bulkAction, c: COLLECTION, b: { bulk01: 3 }, error: env.catchUpTooOldError });
      // An op's v is the version the op applies to, so this op takes bulk02 from version 3 to version 4.
      env.receive({
        a: 'op',
        c: COLLECTION,
        d: 'bulk02',
        v: 3,
        src: 'other',
        seq: 1,
        op: [{ p: ['name'], od: 'Old name', oi: 'Renamed' }]
      });
      // The server's answer repeats the request's map, so it names the version that bulk02 was caught up from.
      env.receive({ a: bulkAction, c: COLLECTION, b: { bulk02: 3 } });
      await env.settle();
      // Only the refused doc asks again, for its current snapshot, naming no version.
      expect(env.sent.slice(sentBefore + 2)).toEqual([{ a: singleAction, c: COLLECTION, d: 'bulk01', v: null }]);
      env.receive({ a: singleAction, c: COLLECTION, d: 'bulk01', data: { v: 10, data: { name: 'Current name' } } });
      await Promise.all(requests);

      expect(fresh[0].adapter.data).toEqual({ name: 'Fresh 01' });
      expect(fresh[0].adapter.version).toBe(5);
      expect(fresh[1].adapter.data).toEqual({ name: 'Fresh 02' });
      expect(fresh[1].adapter.version).toBe(6);
      expect(held[0].adapter.data).toEqual({ name: 'Current name' });
      expect(held[0].adapter.version).toBe(10);
      expect(held[0].createCount).toBe(1);
      expect(held[1].adapter.data).toEqual({ name: 'Renamed' });
      expect(held[1].adapter.version).toBe(4);
      expect(held[1].createCount).toBe(0);
      if (action === 'subscribe') {
        expect([...fresh, ...held].every(entry => entry.adapter.subscribed)).toBe(true);
      }
    });
  }

  it('passes on other errors from a resubscription after reconnecting', async () => {
    const env = new TestEnvironment();
    await env.ingestSnapshot(3, { name: 'Old name' });
    const subscribed: Promise<void> = env.adapter.subscribe();
    env.receive({ a: 's', c: COLLECTION, d: DOC_ID });
    await subscribed;
    const connectionErrors: any[] = [];
    // ShareDB's connection reports an error thrown while it handles a message by emitting it.
    (env.connection as any).on('error', (err: any) => connectionErrors.push(err));

    env.reconnect();
    env.receive({ a: 's', c: COLLECTION, d: DOC_ID, error: { code: 'ERR_OTHER', message: 'Other problem' } });
    await env.settle();

    expect(connectionErrors).toEqual([jasmine.objectContaining({ code: 'ERR_OTHER' })]);
    expect(env.lastSent).toEqual({ a: 's', c: COLLECTION, d: DOC_ID, v: 3 });
  });

  it('passes on other errors from a subscribe', async () => {
    const env = new TestEnvironment();
    await env.ingestSnapshot(3, { name: 'Old name' });

    const subscribed: Promise<void> = env.adapter.subscribe();
    env.receive({ a: 's', c: COLLECTION, d: DOC_ID, error: { code: 'ERR_OTHER', message: 'Other problem' } });

    await expectAsync(subscribed).toBeRejectedWith(jasmine.objectContaining({ code: 'ERR_OTHER' }));
    expect(env.sent.length).toBe(2);
  });

  it('gets the current snapshot when a fetch and a subscribe from the version held are both refused', async () => {
    const env = new TestEnvironment();
    await env.ingestSnapshot(3, { name: 'Old name' });
    const subscribed: Promise<void> = env.adapter.subscribe();
    const fetched: Promise<void> = env.adapter.fetch();
    expect(env.sent.slice(-2)).toEqual([
      { a: 's', c: COLLECTION, d: DOC_ID, v: 3 },
      { a: 'f', c: COLLECTION, d: DOC_ID, v: 3 }
    ]);

    // SUT
    // The server can answer the fetch first. Reloading the doc then asks to subscribe while the subscribe sent from
    // version 3 is still awaiting its answer.
    env.receive({ a: 'f', c: COLLECTION, d: DOC_ID, error: env.catchUpTooOldError });
    await env.settle();
    env.receive({ a: 's', c: COLLECTION, d: DOC_ID, error: env.catchUpTooOldError });
    await env.settle();
    // Both refusals share one reload. The reload subscribes (because the doc wants to be subscribed), naming no version,
    // and the server answers with the doc's current snapshot, at version 10. That one answer settles both the subscribe
    // and the fetch.
    env.serverAnswersLastSent(
      { a: 's', c: COLLECTION, d: DOC_ID, v: null },
      { a: 's', c: COLLECTION, d: DOC_ID, data: { v: 10, data: { name: 'New name' } } }
    );
    await Promise.all([subscribed, fetched]);

    expect(env.adapter.data).toEqual({ name: 'New name' });
    expect(env.adapter.version).toBe(10);
    expect(env.adapter.subscribed).toBe(true);
    expect(env.createCount).toBe(1);
  });

  it('gets the current snapshot when a fetch that ShareDB makes by itself during a subscribe is refused', async () => {
    const env = new TestEnvironment();
    await env.ingestSnapshot(3, { name: 'Old name' });
    const subscribed: Promise<void> = env.adapter.subscribe();
    expect(env.lastSent).toEqual({ a: 's', c: COLLECTION, d: DOC_ID, v: 3 });
    // An op for a version beyond the one the doc holds (as can come from a subscribed query) makes ShareDB fetch the
    // doc, with no callback.
    env.receive({ a: 'op', c: COLLECTION, d: DOC_ID, src: 'other', seq: 1, v: 9, op: [{ p: ['note'], oi: 'Remote' }] });
    expect(env.lastSent).toEqual({ a: 'f', c: COLLECTION, d: DOC_ID, v: 3 });

    // SUT
    env.receive({ a: 'f', c: COLLECTION, d: DOC_ID, error: env.catchUpTooOldError });
    await env.settle();
    env.receive({ a: 's', c: COLLECTION, d: DOC_ID, error: env.catchUpTooOldError });
    await env.settle();
    env.serverAnswersLastSent(
      { a: 's', c: COLLECTION, d: DOC_ID, v: null },
      { a: 's', c: COLLECTION, d: DOC_ID, data: { v: 10, data: { name: 'New name', note: 'Remote' } } }
    );
    await subscribed;

    expect(env.adapter.data).toEqual({ name: 'New name', note: 'Remote' });
    expect(env.adapter.version).toBe(10);
    expect(env.adapter.subscribed).toBe(true);
  });

  it('keeps the data held when getting the current snapshot fails', async () => {
    const env = new TestEnvironment();
    await env.ingestSnapshot(3, { name: 'Old name' });
    const subscribed: Promise<void> = env.adapter.subscribe();
    env.receive({ a: 's', c: COLLECTION, d: DOC_ID, error: env.catchUpTooOldError });
    await env.settle();
    expect(env.lastSent).toEqual({ a: 's', c: COLLECTION, d: DOC_ID, v: null });

    // SUT
    env.receive({ a: 's', c: COLLECTION, d: DOC_ID, error: { code: 'ERR_OTHER', message: 'Other problem' } });

    await expectAsync(subscribed).toBeRejectedWith(jasmine.objectContaining({ code: 'ERR_OTHER' }));
    expect(env.adapter.data).toEqual({ name: 'Old name' });
    expect(env.adapter.version).toBe(3);
    expect(env.adapter.type?.name).toBe('json0');
    expect(env.createCount).toBe(0);
  });

  it('keeps the data held when getting the current snapshot fails after a second refusal', async () => {
    const env = new TestEnvironment();
    await env.ingestSnapshot(3, { name: 'Old name' });
    const subscribed: Promise<void> = env.adapter.subscribe();
    const fetched: Promise<void> = env.adapter.fetch();
    env.receive({ a: 'f', c: COLLECTION, d: DOC_ID, error: env.catchUpTooOldError });
    await env.settle();
    env.receive({ a: 's', c: COLLECTION, d: DOC_ID, error: env.catchUpTooOldError });
    await env.settle();

    // SUT
    env.serverAnswersLastSent(
      { a: 's', c: COLLECTION, d: DOC_ID, v: null },
      { a: 's', c: COLLECTION, d: DOC_ID, error: { code: 'ERR_OTHER', message: 'Other problem' } }
    );

    await expectAsync(subscribed).toBeRejectedWith(jasmine.objectContaining({ code: 'ERR_OTHER' }));
    await expectAsync(fetched).toBeRejectedWith(jasmine.objectContaining({ code: 'ERR_OTHER' }));
    expect(env.adapter.data).toEqual({ name: 'Old name' });
    expect(env.adapter.version).toBe(3);
    expect(env.createCount).toBe(0);
  });
});

/** A ShareDB client connection whose server replies are given by each test. */
class TestEnvironment {
  readonly connectionId = 'client01';
  readonly catchUpTooOldError = { code: CATCH_UP_VERSION_TOO_OLD_ERROR_CODE, message: 'Too old' };
  readonly sent: any[] = [];
  readonly connection: Connection;
  readonly adapter: SharedbRealtimeDocAdapter;
  createCount = 0;
  deleteCount = 0;

  private readonly socket: any = {
    readyState: 1,
    send: (data: string) => this.sent.push(JSON.parse(data)),
    close: () => {}
  };

  constructor() {
    this.connection = new Connection(this.socket);
    this.completeHandshake();
    const doc: Doc = this.connection.get(COLLECTION, DOC_ID);
    this.adapter = new SharedbRealtimeDocAdapter(doc);
    this.adapter.create$.subscribe(() => this.createCount++);
    this.adapter.delete$.subscribe(() => this.deleteCount++);
  }

  /**
   * Makes adapters for docs `bulk01`, `bulk02` and so on, holding version 3 of their data, and counts the times each
   * reports its data recreated.
   */
  async createBulkAdapters(
    count: number
  ): Promise<{ id: string; adapter: SharedbRealtimeDocAdapter; createCount: number }[]> {
    const entries: { id: string; adapter: SharedbRealtimeDocAdapter; createCount: number }[] = [];
    for (let index = 1; index <= count; index++) {
      const id: string = `bulk${String(index).padStart(2, '0')}`;
      const entry = {
        id: id,
        adapter: new SharedbRealtimeDocAdapter(this.connection.get(COLLECTION, id)),
        createCount: 0
      };
      entry.adapter.create$.subscribe(() => entry.createCount++);
      await entry.adapter.ingestSnapshot({ v: 3, data: { name: 'Old name' }, type: 'json0' });
      entries.push(entry);
    }
    return entries;
  }

  /** The versions held by bulk adapters, as a bulk request names them. */
  bulkVersions(entries: { id: string }[]): Record<string, number> {
    return Object.fromEntries(entries.map(entry => [entry.id, 3]));
  }

  get lastSent(): any {
    return this.sent[this.sent.length - 1];
  }

  ingestSnapshot(version: number, data: any): Promise<void> {
    return this.adapter.ingestSnapshot({ v: version, data: data, type: 'json0' });
  }

  /** Delivers a message to the client as though the server sent it. */
  receive(message: any): void {
    this.socket.onmessage({ data: JSON.stringify(message) });
  }

  /**
   * Delivers the server's answer to the request the client sent last, after checking that the request is the one
   * expected. (The check throws rather than failing an expectation, as ShareDB's client throws on an answer to a
   * request it did not send.)
   */
  serverAnswersLastSent(expectedRequest: any, answer: any): void {
    if (!isEqual(this.lastSent, expectedRequest)) {
      throw new Error(
        `Expected last sent ${JSON.stringify(expectedRequest)}, but was ${JSON.stringify(this.lastSent)}`
      );
    }
    this.receive(answer);
  }

  reconnect(): void {
    this.socket.onclose('Connection lost');
    this.socket.onopen();
    this.completeHandshake();
  }

  /** Lets the adapter finish reacting to what it has received. */
  settle(): Promise<void> {
    return new Promise<void>(resolve => setTimeout(resolve));
  }

  private completeHandshake(): void {
    this.receive({
      a: 'hs',
      protocol: 1,
      protocolMinor: 2,
      id: this.connectionId,
      type: 'http://sharejs.org/types/JSONv0'
    });
  }
}
