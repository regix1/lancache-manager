import { ApiError } from './failure-attempt.mjs';

/** The failures that leave open whether the server stored a change, each by what went wrong. */
export const LOST_ANSWERS = {
  'the answer took too long': () => new DOMException('timed out', 'TimeoutError'),
  'the connection broke': () => new TypeError('Failed to fetch'),
  'a proxy answered an empty 502': () =>
    new ApiError({ status: 502, kind: 'http', body: null, message: 'HTTP 502' })
};
