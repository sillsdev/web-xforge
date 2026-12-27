import ShareDB from 'sharedb';

/**
 * This interface represents the in-memory session state for a ShareDB connection.
 */
export interface ConnectSession {
  userId: string;
  roles: string[];
  isServer: boolean;
}

/**
 * A ShareDB agent as this application uses it. The session is not a ShareDB property. RealtimeServer.setConnectSession
 * attaches it once a connection's claims are known, so it is absent on an agent whose connect middleware has not
 * finished. It has to be a property of the agent with this name, because sharedb-access reads it from there.
 */
export interface SessionAgent extends ShareDB.Agent {
  connectSession?: ConnectSession;
}

/**
 * Gets the session attached to an agent. ShareDB's types do not know about the session, and its Agent class cannot be
 * augmented, so this is how code that is given a plain ShareDB agent, such as middleware, reads the session.
 */
export function getConnectSession(agent: SessionAgent | null | undefined): ConnectSession | undefined {
  return agent?.connectSession;
}
