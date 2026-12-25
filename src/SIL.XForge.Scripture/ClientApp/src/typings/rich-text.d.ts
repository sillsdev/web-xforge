declare module 'rich-text' {
  import { Type } from 'sharedb/lib/sharedb';

  export let type: Type & { name: string };
  export { Op as DeltaOperation } from 'quill';

  export interface StringMap {
    [key: string]: any;
  }
}
