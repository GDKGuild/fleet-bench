(() => {
  const elements = {
    operator: document.getElementById('operator'),
    signout: document.getElementById('signout'),
    ambientSource: document.getElementById('ambient-source'),
    ambientInput: document.getElementById('ambient-input'),
    ambientResolved: document.getElementById('ambient-resolved'),
    ambientNote: document.getElementById('ambient-note'),
    saveAmbient: document.getElementById('ambient-save'),
    clearAmbient: document.getElementById('ambient-clear'),
    layoutCount: document.getElementById('layout-count'),
    resetLayout: document.getElementById('reset-layout'),
    status: document.getElementById('status'),
    sessionOperator: document.getElementById('session-operator'),
    sessionSource: document.getElementById('session-source'),
    sessionAmbient: document.getElementById('session-ambient'),
    sessionLayout: document.getElementById('session-layout'),
  };

  const sourceLabels = {
    usb_sensor: 'USB sensor',
    manual_override: 'Manual override',
    default_fallback: 'Default fallback',
  };
  const tones = {
    success: 'var(--green)',
    error: 'var(--red)',
    muted: 'var(--muted)',
  };

  let signedIn = false;

  const messageOf = caught => caught instanceof Error && caught.message ? caught.message : 'Request failed.';

  const setStatus = (text, tone) => {
    elements.status.textContent = text;
    elements.status.style.color = tones[tone] || tones.error;
  };

  const refreshXsrf = async () => {
    window.fleetApi.xsrf = (await window.fleetApi.request('/api/antiforgery')).token;
  };

  const savedLayoutKeys = () => Object.keys(localStorage).filter(key => key.startsWith('fleet-bench.'));

  const renderLayout = () => {
    let keys;
    try {
      keys = savedLayoutKeys();
    } catch (caught) {
      setStatus(`Unable to read saved layout: ${messageOf(caught)}`, 'error');
      return;
    }
    const count = String(keys.length);
    elements.layoutCount.textContent = count;
    elements.sessionLayout.textContent = count;
    elements.resetLayout.disabled = keys.length === 0;
  };

  const idle = () => {
    elements.signout.disabled = !signedIn;
    elements.ambientInput.disabled = !signedIn;
    elements.saveAmbient.disabled = !signedIn;
    elements.clearAmbient.disabled = !signedIn;
  };

  const busy = (buttons, text) => {
    setStatus(text, 'muted');
    for (const button of buttons) button.disabled = true;
  };

  const showAmbient = reading => {
    const label = sourceLabels[reading.source] || reading.source;
    elements.ambientSource.textContent = `Ambient source: ${label}`;
    elements.sessionSource.textContent = label;
    elements.ambientResolved.textContent = `${reading.tempC} C`;
    elements.sessionAmbient.textContent = `${reading.tempC} C`;
    if (reading.source === 'manual_override') {
      elements.ambientInput.value = reading.tempC;
      elements.ambientNote.textContent = 'A fresh USB sensor reading takes precedence over this value.';
    } else {
      elements.ambientInput.value = '';
      elements.ambientNote.textContent = 'No manual override saved. The resolved ambient is shown above.';
    }
  };

  const showUnavailable = () => {
    signedIn = false;
    elements.operator.textContent = 'Not signed in';
    elements.sessionOperator.textContent = 'Not signed in';
    elements.ambientSource.textContent = '—';
    elements.sessionSource.textContent = '—';
    elements.ambientResolved.textContent = '—';
    elements.sessionAmbient.textContent = '—';
    elements.ambientNote.textContent = 'Unavailable.';
    elements.ambientInput.value = '';
    idle();
  };

  renderLayout();

  (async () => {
    try {
      await refreshXsrf();
      const [me, ambient] = await Promise.all([
        window.fleetApi.request('/auth/me'),
        window.fleetApi.request('/api/settings/ambient'),
      ]);
      signedIn = Boolean(me.username);
      const name = me.username || 'Not signed in';
      elements.operator.textContent = name;
      elements.sessionOperator.textContent = name;
      showAmbient(ambient);
      idle();
    } catch (caught) {
      showUnavailable();
      setStatus(caught.status === 401
        ? 'Not signed in. Sign in on the Bench page to manage settings.'
        : `Unable to load settings: ${messageOf(caught)}`, 'error');
    }
  })();

  elements.saveAmbient.addEventListener('click', async () => {
    const raw = elements.ambientInput.value.trim();
    if (!raw) {
      setStatus('Enter a temperature or use Clear override.', 'error');
      return;
    }
    const tempC = Number(raw);
    if (!Number.isFinite(tempC) || tempC < -20 || tempC > 80) {
      setStatus('Enter a temperature between -20 and 80 C.', 'error');
      return;
    }
    busy([elements.ambientInput, elements.saveAmbient, elements.clearAmbient], 'Saving override…');
    try {
      showAmbient(await window.fleetApi.request('/api/settings/ambient', { method: 'PUT', body: { tempC } }));
      idle();
      setStatus('Override saved.', 'success');
    } catch (caught) {
      idle();
      setStatus(`Unable to save override: ${messageOf(caught)}`, 'error');
    }
  });

  elements.clearAmbient.addEventListener('click', async () => {
    busy([elements.ambientInput, elements.saveAmbient, elements.clearAmbient], 'Clearing override…');
    try {
      showAmbient(await window.fleetApi.request('/api/settings/ambient', { method: 'PUT', body: { tempC: null } }));
      idle();
      setStatus('Override cleared.', 'success');
    } catch (caught) {
      idle();
      setStatus(`Unable to clear override. The saved value is unchanged: ${messageOf(caught)}`, 'error');
    }
  });

  elements.signout.addEventListener('click', async () => {
    busy([elements.signout], 'Signing out…');
    try {
      await refreshXsrf();
      await window.fleetApi.request('/auth/logout', { method: 'POST' });
      signedIn = false;
      elements.operator.textContent = 'Not signed in';
      elements.sessionOperator.textContent = 'Not signed in';
      idle();
      setStatus('Signed out.', 'success');
    } catch (caught) {
      idle();
      setStatus(caught.status === 401
        ? 'Session already ended. Sign in on the Bench page.'
        : `Unable to sign out: ${messageOf(caught)}`, 'error');
    }
  });

  elements.resetLayout.addEventListener('click', () => {
    try {
      const keys = savedLayoutKeys();
      for (const key of keys) localStorage.removeItem(key);
      renderLayout();
      setStatus(keys.length
        ? `Cleared ${keys.length} saved layout setting(s). Defaults apply on the next page load.`
        : 'No saved layout to reset.', keys.length ? 'success' : 'muted');
    } catch (caught) {
      setStatus(`Unable to reset layout: ${messageOf(caught)}`, 'error');
    }
  });
})();
