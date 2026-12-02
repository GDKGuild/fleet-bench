document.addEventListener('alpine:init', () => {
  Alpine.data('benchApp', () => ({
    machines: [],
    counts: { total: 0, protected: 0, online: 0, notAnswering: 0 },
    includeProtected: false,
    selectedId: null,
    tab: 'specs',
    username: '',
    loginOpen: false,
    login: { username: '', password: '' },
    loginError: '',
    error: '',
    inspectorError: '',
    specFields: [],
    inventory: { assetTag: '', notes: '' },
    bench: { runType: 'STRESS', durationSec: 600 },
    pendingActions: {},
    events: null,
    _reconnectTimer: null,
    authenticated: false,

    async init() {
      try {
        await this.refreshXsrf();
        await this.load();
        this.username = (await this.api('/auth/me')).username;
        this.authenticated = true;
      } catch (error) {
        if (error.status === 401) {
          this.loginOpen = true;
        } else {
          this.error = error.message || 'Unable to load fleet.';
        }
      }
      this.connectEvents();
    },

    get selected() {
      return this.machines.find(machine => machine.id === this.selectedId) || null;
    },

    async refreshXsrf() {
      const data = await window.fleetApi.request('/api/antiforgery');
      window.fleetApi.xsrf = data.token;
    },

    async api(path, options = {}) {
      try {
        return await window.fleetApi.request(path, options);
      } catch (error) {
        if (error.status === 401) this.loginOpen = true;
        throw error;
      }
    },

    async load() {
      const data = await this.api(`/api/machines?includeProtected=${this.includeProtected}`);
      this.machines = data.machines;
      this.counts = data.counts;
      if (this.selectedId && !this.machines.some(machine => machine.id === this.selectedId)) {
        this.selectedId = null;
      }
    },

    disconnectEvents() {
      if (this._reconnectTimer !== null) {
        window.clearTimeout(this._reconnectTimer);
        this._reconnectTimer = null;
      }
      if (!this.events) return;
      const socket = this.events;
      this.events = null;
      socket.onopen = null;
      socket.onmessage = null;
      socket.onerror = null;
      socket.onclose = null;
      socket.close();
    },

    connectEvents() {
      this.disconnectEvents();
      const scheme = location.protocol === 'https:' ? 'wss' : 'ws';
      const socket = new WebSocket(`${scheme}://${location.host}/ws/fleet/events`);
      this.events = socket;
      socket.onmessage = () => {
        if (this.events !== socket) return;
        this.load().catch(error => { this.error = error.message; });
      };
      socket.onerror = () => {
        if (this.events !== socket) return;
        if (!this.authenticated) {
          this.error = 'Event channel unavailable. Sign in from the Bench page and reload.';
        }
      };
      socket.onclose = () => {
        if (this.events !== socket) return;
        this.events = null;
        if (this.authenticated) {
          this._reconnectTimer = window.setTimeout(() => this.connectEvents(), 5000);
        }
      };
    },

    formatDate(value) {
      if (!value) return 'Never';
      const date = new Date(value);
      if (Number.isNaN(date.getTime())) return 'Never';
      const day = String(date.getDate()).padStart(2, '0');
      const month = String(date.getMonth() + 1).padStart(2, '0');
      const year = date.getFullYear();
      let hour = date.getHours();
      const suffix = hour >= 12 ? 'pm' : 'am';
      hour = hour % 12 || 12;
      const minutes = String(date.getMinutes()).padStart(2, '0');
      const seconds = String(date.getSeconds()).padStart(2, '0');
      return `${day}/${month}/${year}, ${hour}:${minutes}:${seconds} ${suffix}`;
    },

    statusDetail(machine) {
      if (machine.onlineStatus === 'NEVER_CONTACTED') {
        return ' — Never contacted — no address has answered';
      }
      if (machine.onlineStatus === 'ONLINE') {
        return ` — Last seen ${this.formatDate(machine.lastSeenAt)}`;
      }
      const hours = machine.lastSeenAt
        ? Math.max(0, Math.floor((Date.now() - new Date(machine.lastSeenAt).getTime()) / 3600000))
        : 0;
      return ` · ${hours} h ago · ${machine.missedPolls} misses — Off, asleep, or off-network`;
    },

    select(id) {
      this.selectedId = id;
      this.inspectorError = '';
      this.openTab('specs');
    },

    async openTab(tab) {
      this.tab = tab;
      this.inspectorError = '';
      if (!this.selected) return;

      try {
        if (tab === 'specs') {
          this.specFields = window.formatSpecs(await this.api(`/api/machines/${this.selectedId}/specs`));
        } else if (tab === 'inventory') {
          const specs = await this.api(`/api/machines/${this.selectedId}/specs`);
          this.inventory = {
            assetTag: this.selected.assetTag || '',
            notes: specs?.inventoryNotes || '',
          };
        } else if (tab === 'shell') {
          window.initTerminal(this.selectedId);
        }
      } catch (error) {
        this.inspectorError = error.message || 'Unable to load details.';
      }
    },

    async act(machine, action, value) {
      const key = `${machine.id}:${action}`;
      if (this.pendingActions[key]) return;
      this.pendingActions[key] = true;
      this.error = '';
      const paths = {
        enrol: `/api/machines/${machine.id}/enrol`,
        unenrol: `/api/machines/${machine.id}/unenrol`,
        sellable: `/api/machines/${machine.id}/sellable`,
        demote: `/api/machines/${machine.id}/demote`,
        protect: `/api/machines/${machine.id}/protect`,
      };
      try {
        await this.api(paths[action], {
          method: 'POST',
          body: action === 'protect' ? { protected: value } : undefined,
        });
        await this.load();
        if (this.selectedId === machine.id) await this.openTab(this.tab);
      } catch (error) {
        this.error = error.message || 'Action failed.';
      } finally {
        delete this.pendingActions[key];
      }
    },

    async saveInventory() {
      this.inspectorError = '';
      try {
        await this.api(`/api/machines/${this.selectedId}/inventory`, {
          method: 'PUT',
          body: this.inventory,
        });
        await this.load();
      } catch (error) {
        this.inspectorError = error.message || 'Save failed.';
      }
    },

    async startBench() {
      this.inspectorError = '';
      if (!Number.isInteger(this.bench.durationSec) || this.bench.durationSec < 1 || this.bench.durationSec > 86400) {
        this.inspectorError = 'Duration must be between 1 and 86400 seconds.';
        return;
      }
      try {
        await this.api(`/api/machines/${this.selectedId}/bench`, {
          method: 'POST',
          body: { runType: this.bench.runType, durationSec: this.bench.durationSec },
        });
        await this.load();
      } catch (error) {
        this.inspectorError = error.message || 'Bench dispatch failed.';
      }
    },

    async login() {
      this.loginError = '';
      this.authenticated = false;
      try {
        await this.api('/auth/login', {
          method: 'POST',
          body: { username: this.login.username, password: this.login.password },
        });
        await this.refreshXsrf();
        await this.load();
        this.authenticated = true;
        this.username = this.login.username;
        this.login.password = '';
        this.loginOpen = false;
        this.error = '';
        this.connectEvents();
      } catch (error) {
        this.loginOpen = true;
        this.loginError = error.status === 401 ? 'Invalid credentials.' : error.message || 'Sign in failed.';
      }
    },

    async logout() {
      this.disconnectEvents();
      this.authenticated = false;
      this.error = '';
      this.loginError = '';
      this.login.password = '';
      try {
        await this.refreshXsrf();
        await this.api('/auth/logout', { method: 'POST' });
        this.username = '';
        this.selectedId = null;
        this.loginOpen = true;
      } catch (error) {
        this.error = error.message || 'Sign out failed.';
      }
    },
  }));
});
