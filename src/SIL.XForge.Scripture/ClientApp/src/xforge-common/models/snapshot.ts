/**
 * This interface represents the snapshot of a real-time doc.
 */
export interface Snapshot<T = any> {
  id: string;
  /** Null in the offline store when the doc was created locally and the server has not yet accepted it. */
  v?: number | null;
  data: T;
  type: string;
}
