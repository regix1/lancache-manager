import { ApiError } from './failure-attempt.mjs';

/** The failures that leave open whether the server stored a change, each by what went wrong. */
export const LOST_ANSWERS = {
  'the answer took too long': () => new DOMException('timed out', 'TimeoutError'),
  'the connection broke': () => new TypeError('Failed to fetch'),
  'a proxy answered an empty 502': () =>
    new ApiError({ status: 502, kind: 'http', body: null, message: 'HTTP 502' })
};

/** The server's refusal of a change: nothing was stored, so it leaves nothing open. */
export const refusedChange = () =>
  new ApiError({ status: 400, kind: 'http', body: { error: 'Refused' }, message: 'Refused' });
