(() => {
  const errorOf = async (response) => {
    const body = await response.text();
    let data = null;
    if (body) {
      try {
        data = JSON.parse(body);
      } catch (caught) {
        if (!(caught instanceof SyntaxError)) throw caught;
      }
    }
    const detail = data && typeof data.error === 'string' ? data.error : '';
    const error = new Error(detail || `Request failed (${response.status}).`);
    error.status = response.status;
    return error;
  };

  const request = async (path, options = {}) => {
    const method = options.method || 'GET';
    const body = options.body;
    const headers = { Accept: 'application/json' };
    if (body !== undefined && !(body instanceof FormData)) headers['Content-Type'] = 'application/json';
    if (method !== 'GET') headers['X-XSRF-TOKEN'] = window.fleetApi.xsrf;

    const response = await fetch(path, {
      method,
      headers,
      credentials: 'same-origin',
      body: body === undefined ? undefined : body instanceof FormData ? body : JSON.stringify(body),
    });

    if (response.redirected && new URL(response.url, location.href).pathname.startsWith('/pages/')) {
      const error = new Error('Session expired. Sign in from the Bench page.');
      error.status = 401;
      throw error;
    }
    if (response.status === 401) {
      const error = new Error('Sign in from the Bench page first.');
      error.status = 401;
      throw error;
    }
    if (!response.ok) throw await errorOf(response);
    return response.status === 204 ? null : response.json();
  };

  window.fleetApi = { xsrf: '', request };
})();
