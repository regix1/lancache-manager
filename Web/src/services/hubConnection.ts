// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import {
  DefaultHttpClient,
  HttpClient,
  NullLogger,
  type HttpRequest,
  type HttpResponse,
  type IHttpConnectionOptions
} from '@microsoft/signalr';
import ApiService from './api.service';
import { API_BASE } from '@utils/constants';
import { SAVE_TIMEOUT_MS } from '@utils/saveQueue';

/**
 * Sends the token in a header of its own. The library puts it in `Authorization`, which would replace
 * the password a proxy in front of the server asked the browser for.
 */
class HubHttpClient extends HttpClient {
  private readonly client = new DefaultHttpClient(NullLogger.instance);

  send(request: HttpRequest): Promise<HttpResponse> {
    // Long polling hands over the same headers object for every request, so it is copied, never changed.
    const { Authorization: bearer = '', ...headers } = request.headers ?? {};
    return this.client.send({
      ...request,
      headers: { ...headers, 'X-Hub-Token': bearer.replace('Bearer ', '') }
    });
  }
}

/**
 * The options of every live connection. The server opens one only with a token of this page's session,
 * because the session cookie also comes along when a page on another port of this host connects. The
 * library asks for the token again at each connect, so a new sign-in gets its own.
 */
export const hubConnectionOptions: IHttpConnectionOptions = {
  withCredentials: true,
  accessTokenFactory: async () => {
    const response = await fetch(
      `${API_BASE}/auth/hub-token`,
      ApiService.getFetchOptions({ signal: AbortSignal.timeout(SAVE_TIMEOUT_MS) })
    );
    return (await ApiService.handleResponse<{ token: string }>(response)).token;
  },
  httpClient: new HubHttpClient()
};
