/**
 * The code of the error the realtime server answers with when it refuses to catch a doc up from a version older than
 * the catch-up limit. A client that receives it needs to get the doc's current snapshot instead.
 */
export const CATCH_UP_VERSION_TOO_OLD_ERROR_CODE = 'ERR_CATCH_UP_VERSION_TOO_OLD';
