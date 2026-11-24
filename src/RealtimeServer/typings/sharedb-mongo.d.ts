declare module 'sharedb-mongo' {
  import { Collection, MongoClient } from 'mongodb';
  import ShareDB from 'sharedb';

  type Callback = (err: any, client: MongoClient) => void;

  class ShareDbMongo extends ShareDB.DB {
    constructor(mongo: string | ((callback: Callback) => void), options?: any);
    /** Gives the MongoDB Collection object that holds a ShareDB collection's ops. */
    getOpCollection(collectionName: string, callback: (err: unknown, opCollection?: Collection) => void): void;
  }

  export = ShareDbMongo;
}
