(() => {
  const shell = document.querySelector('.shell');
  if (!shell) return;

  const keys = {
    railWidth: 'fleet-bench.rail-width',
    railCollapsed: 'fleet-bench.rail-collapsed',
    inspectorHeight: 'fleet-bench.inspector-height',
    inspectorCollapsed: 'fleet-bench.inspector-collapsed',
  };
  const railMin = 160;
  const railMax = 360;
  const inspectorMin = 140;
  const viewportGap = 200;
  const root = document.documentElement;

  const storage = {
    get(key) {
      try {
        return localStorage.getItem(key);
      } catch (error) {
        console.warn(`Fleet Bench: unable to read ${key}.`, error);
        return null;
      }
    },
    set(key, value) {
      try {
        localStorage.setItem(key, String(value));
      } catch (error) {
        console.warn(`Fleet Bench: unable to save ${key}.`, error);
      }
    },
  };

  const clamp = (value, min, max) => Math.min(max, Math.max(min, value));
  const storedNumber = (key, fallback, min, max) => {
    const raw = storage.get(key);
    if (raw === null) return fallback;
    const parsed = Number(raw);
    return Number.isFinite(parsed) ? clamp(parsed, min, max) : fallback;
  };
  const inspectorMax = () => Math.max(inspectorMin, window.innerHeight - viewportGap);

  let railWidth = storedNumber(keys.railWidth, 208, railMin, railMax);
  let inspectorHeight = Math.min(storedNumber(keys.inspectorHeight, 260, inspectorMin, Number.MAX_SAFE_INTEGER), inspectorMax());
  let railCollapsed = storage.get(keys.railCollapsed) === '1';
  let inspectorCollapsed = storage.get(keys.inspectorCollapsed) === '1';

  const railToggle = shell.querySelector('.rail-toggle');
  const inspectorToggle = shell.querySelector('.inspector-toggle');
  const railHandle = shell.querySelector('.rail-handle');
  const inspectorHandle = shell.querySelector('.inspector-handle');

  const setFlag = (name, value) => {
    if (value) shell.setAttribute(name, '');
    else shell.removeAttribute(name);
  };

  const apply = () => {
    root.style.setProperty('--rail-width', `${railWidth}px`);
    root.style.setProperty('--inspector-height', `${inspectorHeight}px`);
    setFlag('data-rail-collapsed', railCollapsed);
    setFlag('data-inspector-collapsed', inspectorCollapsed);

    if (railToggle) {
      railToggle.textContent = railCollapsed ? '>' : '<';
      railToggle.title = railCollapsed ? 'Expand navigation' : 'Collapse navigation';
      railToggle.setAttribute('aria-label', railToggle.title);
      railToggle.setAttribute('aria-expanded', String(!railCollapsed));
    }
    if (inspectorToggle) {
      inspectorToggle.textContent = inspectorCollapsed ? '^' : 'v';
      inspectorToggle.title = inspectorCollapsed ? 'Expand inspector' : 'Collapse inspector';
      inspectorToggle.setAttribute('aria-label', inspectorToggle.title);
      inspectorToggle.setAttribute('aria-expanded', String(!inspectorCollapsed));
    }
  };

  const commit = () => {
    apply();
    window.dispatchEvent(new Event('resize'));
  };

  const bindToggle = (button, onChange) => {
    if (!button) return;
    button.addEventListener('click', () => {
      onChange();
      commit();
    });
  };

  bindToggle(railToggle, () => {
    railCollapsed = !railCollapsed;
    storage.set(keys.railCollapsed, railCollapsed ? '1' : '0');
  });

  bindToggle(inspectorToggle, () => {
    inspectorCollapsed = !inspectorCollapsed;
    storage.set(keys.inspectorCollapsed, inspectorCollapsed ? '1' : '0');
  });

  const bindDrag = (handle, readStart, onDelta) => {
    if (!handle) return;
    handle.addEventListener('pointerdown', event => {
      event.preventDefault();
      const startX = event.clientX;
      const startY = event.clientY;
      const initial = readStart();
      const move = moveEvent => onDelta(initial, moveEvent.clientX - startX, moveEvent.clientY - startY);
      const stop = () => {
        document.removeEventListener('pointermove', move);
        document.removeEventListener('pointerup', stop);
        document.removeEventListener('pointercancel', stop);
        document.body.style.userSelect = '';
      };
      document.body.style.userSelect = 'none';
      document.addEventListener('pointermove', move);
      document.addEventListener('pointerup', stop);
      document.addEventListener('pointercancel', stop);
    });
  };

  bindDrag(railHandle, () => railWidth, (initial, deltaX) => {
    railWidth = clamp(initial + deltaX, railMin, railMax);
    storage.set(keys.railWidth, railWidth);
    commit();
  });

  bindDrag(inspectorHandle, () => inspectorHeight, (initial, _deltaX, deltaY) => {
    inspectorHeight = clamp(initial - deltaY, inspectorMin, inspectorMax());
    storage.set(keys.inspectorHeight, inspectorHeight);
    commit();
  });

  const bindKeys = (handle, onKey) => {
    if (!handle) return;
    handle.addEventListener('keydown', event => {
      if (!onKey(event.key, event.shiftKey ? 40 : 10)) return;
      event.preventDefault();
      commit();
    });
  };

  bindKeys(railHandle, (key, step) => {
    if (key === 'ArrowLeft') railWidth = clamp(railWidth - step, railMin, railMax);
    else if (key === 'ArrowRight') railWidth = clamp(railWidth + step, railMin, railMax);
    else return false;
    storage.set(keys.railWidth, railWidth);
    return true;
  });

  bindKeys(inspectorHandle, (key, step) => {
    if (key === 'ArrowUp') inspectorHeight = clamp(inspectorHeight + step, inspectorMin, inspectorMax());
    else if (key === 'ArrowDown') inspectorHeight = clamp(inspectorHeight - step, inspectorMin, inspectorMax());
    else return false;
    storage.set(keys.inspectorHeight, inspectorHeight);
    return true;
  });

  apply();
})();
