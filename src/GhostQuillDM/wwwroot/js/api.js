export class ApiError extends Error {
  /**
   * `limit` is the limit a text broke, for error codes that name one (e.g. condensed_too_long); `fields` are the settings somebody else changed
   * (settings_changed); `adventureId` is the adventure the user is in already (already_joined).
   */
  constructor(status, code, limit = null, fields = [], adventureId = null) {
    super(code);
    this.status = status;
    this.code = code;
    this.limit = limit;
    this.fields = fields;
    this.adventureId = adventureId;
  }
}

/** The error code of a refused request that names none, by its status. */
export const FALLBACK = { 401: 'unauthorized', 403: 'forbidden', 404: 'not_found', 429: 'too_many_requests' };

/** `keepalive`: the request goes on when its page is closed. */
export async function api(method, url, body, { keepalive = false } = {}) {
  let response;
  try {
    response = await fetch(url, {
      method,
      credentials: 'same-origin',
      keepalive,
      headers: body === undefined ? {} : { 'Content-Type': 'application/json' },
      body: body === undefined ? undefined : JSON.stringify(body),
    });
  } catch {
    throw new ApiError(0, 'network');
  }
  if (response.status === 204) return null;
  const isJson = (response.headers.get('content-type') || '').includes('json');
  const data = isJson ? await response.json() : null;
  if (!response.ok) {
    throw new ApiError(response.status, data?.error ?? FALLBACK[response.status] ?? 'server_error', data?.limit ?? null, data?.fields ?? [],
      data?.adventureId ?? null);
  }
  return data;
}
