(function () {
  const encoder = new TextEncoder();
  let terminal = null;
  let socket = null;
  let machineId = null;
  let observer = null;
  let resizeHandler = null;

  function writeLine(text) {
    if (terminal) terminal.writeln(`\r\n[${text}]`);
  }

  function closeSocket(reason) {
    const active = socket;
    socket = null;
    if (active && (active.readyState === WebSocket.OPEN || active.readyState === WebSocket.CONNECTING)) {
      active.close(1000, reason || 'Shell closed.');
    }
  }

  function teardown() {
    if (observer) {
      observer.disconnect();
      observer = null;
    }
    if (resizeHandler) {
      window.removeEventListener('resize', resizeHandler);
      resizeHandler = null;
    }
    machineId = null;
  }

  function detach(reason) {
    teardown();
    closeSocket(reason);
  }

  function watchVisibility(element) {
    if (observer) return;
    const panel = element.parentElement;
    observer = new MutationObserver(() => {
      if (element.getClientRects().length === 0) {
        if (socket) detach('Shell closed.');
        return;
      }
      if (terminal) terminal.resize();
    });
    observer.observe(panel || element, { attributes: true, attributeFilter: ['style'] });
  }

  window.initTerminal = (id) => {
    const element = document.getElementById('terminal');
    if (!element || typeof window.Terminal === 'undefined') return null;
    if (socket && machineId === id &&
        (socket.readyState === WebSocket.OPEN || socket.readyState === WebSocket.CONNECTING)) {
      return terminal;
    }

    detach('Shell closed.');
    element.innerHTML = '';
    if (terminal) {
      terminal.dispose();
      terminal = null;
    }
    terminal = new window.Terminal({
      convertEol: true,
      cursorBlink: false,
      theme: { background: '#111826', foreground: '#e2e8f0' },
    });
    terminal.open(element);
    terminal.writeln('[Connecting to shell…]');
    terminal.resize();
    terminal.focus();
    resizeHandler = () => {
      if (!terminal) return;
      if (element.getClientRects().length === 0) {
        if (socket) detach('Shell closed.');
        return;
      }
      terminal.resize();
    };
    window.addEventListener('resize', resizeHandler);
    machineId = id;

    const scheme = location.protocol === 'https:' ? 'wss' : 'ws';
    const ws = new WebSocket(`${scheme}://${location.host}/ws/machines/${encodeURIComponent(id)}/shell`);
    ws.binaryType = 'arraybuffer';
    socket = ws;

    terminal.onData(data => {
      if (socket !== ws || socket.readyState !== WebSocket.OPEN) return;
      const bytes = encoder.encode(data);
      ws.send(bytes.buffer);
    });

    ws.onopen = () => {
      if (socket === ws) writeLine('Shell channel opened.');
    };
    ws.onmessage = (event) => {
      if (socket !== ws) return;
      if (event.data instanceof ArrayBuffer) {
        terminal.write(new Uint8Array(event.data));
        return;
      }
      if (typeof event.data !== 'string') return;

      let frame;
      try {
        frame = JSON.parse(event.data);
      } catch (error) {
        if (!(error instanceof SyntaxError)) throw error;
        console.warn('Ignoring non-JSON shell text frame.', error);
        frame = null;
      }
      if (frame && typeof frame.error === 'string') {
        writeLine(`Error: ${frame.error}`);
        detach('Shell closed.');
      }
    };
    ws.onerror = () => {
      if (socket === ws) writeLine('Shell connection failed.');
    };
    ws.onclose = (event) => {
      if (socket !== ws) return;
      socket = null;
      teardown();
      writeLine(event.reason || 'Shell closed.');
    };

    watchVisibility(element);
    return terminal;
  };

  window.addEventListener('pagehide', () => detach('Page unloaded.'));
}());
