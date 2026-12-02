(() => {
  const errorEl = document.getElementById('error');
  if (!errorEl) return;

  const kinds = ['pxe', 'bios', 'logs'];
  const generations = new Map(kinds.map(kind => [kind, 0]));
  const dateFormat = new Intl.DateTimeFormat('en-GB', {
    day: '2-digit', month: '2-digit', year: 'numeric',
    hour: 'numeric', minute: '2-digit', second: '2-digit', hour12: true,
  });

  const setError = (message, isAuth) => {
    errorEl.style.color = isAuth ? 'var(--amber)' : 'var(--red)';
    errorEl.textContent = message;
  };

  const formatSize = bytes => {
    if (bytes === null || bytes === undefined) return '—';
    let value = Number(bytes);
    if (!Number.isFinite(value)) return '—';
    const units = ['B', 'KiB', 'MiB', 'GiB'];
    let index = 0;
    while (value >= 1024 && index < units.length - 1) {
      value /= 1024;
      index += 1;
    }
    return `${value.toFixed(index === 0 ? 0 : 1)} ${units[index]}`;
  };

  const formatDate = value => {
    if (!value) return '—';
    const date = new Date(value);
    return Number.isNaN(date.getTime()) ? '—' : dateFormat.format(date);
  };

  const showDetail = file => {
    document.getElementById('detail-name').textContent = file.name || '—';
    document.getElementById('detail-kind').textContent = file.kind || '—';
    document.getElementById('detail-size').textContent = formatSize(file.sizeBytes);
    document.getElementById('detail-modified').textContent = formatDate(file.modifiedAt);
  };

  const load = async kind => {
    const generation = generations.get(kind) + 1;
    generations.set(kind, generation);
    const list = document.querySelector(`[data-list="${kind}"]`);
    list.replaceChildren();
    const loading = document.createElement('p');
    loading.className = 'empty';
    loading.textContent = 'Loading…';
    list.append(loading);

    try {
      const data = await window.fleetApi.request(`/api/files?kind=${kind}`);
      if (generations.get(kind) !== generation) return;
      list.replaceChildren();
      if (!data.files || data.files.length === 0) {
        const empty = document.createElement('p');
        empty.className = 'empty';
        empty.textContent = 'No files.';
        list.append(empty);
        return;
      }
      for (const file of data.files) {
        const row = document.createElement('div');
        row.className = 'file-row';
        const link = document.createElement('a');
        link.className = 'file-name';
        link.href = `/api/files/download?kind=${kind}&name=${encodeURIComponent(file.name)}`;
        link.textContent = file.name;
        link.addEventListener('click', () => showDetail({ ...file, kind }));
        const meta = document.createElement('span');
        meta.className = 'file-meta tabular-nums';
        meta.textContent = `${formatSize(file.sizeBytes)} · ${formatDate(file.modifiedAt)}`;
        row.append(link, meta);
        list.append(row);
      }
    } catch (caught) {
      if (generations.get(kind) !== generation) return;
      list.replaceChildren();
      const message = document.createElement('p');
      message.className = 'error';
      message.textContent = caught.status === 401
        ? caught.message
        : `Unable to load ${kind} files. ${caught.message}`;
      list.append(message);
      if (caught.status === 401) setError(caught.message, true);
    }
  };

  document.querySelectorAll('[data-refresh]').forEach(button => {
    button.addEventListener('click', () => load(button.dataset.refresh));
  });

  const fileInput = document.getElementById('bios-file');
  const uploadButton = document.getElementById('bios-upload');

  fileInput.addEventListener('change', () => {
    uploadButton.disabled = fileInput.files.length === 0;
  });

  uploadButton.addEventListener('click', async () => {
    const chosen = fileInput.files[0];
    if (!chosen) return;
    uploadButton.disabled = true;
    uploadButton.textContent = 'Uploading…';
    try {
      const body = new FormData();
      body.append('file', chosen);
      const saved = await window.fleetApi.request('/api/files/bios', { method: 'POST', body });
      showDetail({ ...saved, kind: 'bios', modifiedAt: new Date().toISOString() });
      fileInput.value = '';
      setError('', false);
      await load('bios');
    } catch (caught) {
      setError(caught.status === 401
        ? caught.message
        : `Unable to upload the BIOS payload. ${caught.message}`, caught.status === 401);
    } finally {
      uploadButton.textContent = 'Upload';
      uploadButton.disabled = fileInput.files.length === 0;
    }
  });

  const init = async () => {
    try {
      window.fleetApi.xsrf = (await window.fleetApi.request('/api/antiforgery')).token;
    } catch (caught) {
      setError(caught.status === 401
        ? caught.message
        : `Unable to load the security token. ${caught.message}`, caught.status === 401);
      return;
    }
    kinds.forEach(load);
  };

  init();
})();
