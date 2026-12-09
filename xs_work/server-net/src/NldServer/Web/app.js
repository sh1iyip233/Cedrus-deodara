(() => {
  'use strict';

  const VIEW_TITLES = {
    overview: '仪表盘与运维',
    logs: '实时运行日志',
    players: '账号与封禁管理',
    profile: '指挥官档案编辑',
    items: '道具与货币发放',
    characters: '角色解锁与满配',
    vehicles: '载具图鉴解锁',
    levels: '关卡与星级管理',
    mails: '邮件发送与邮箱',
    giftcodes: '礼包码运营',
    gacha: '卡池与保底管理',
  };

  const state = {
    currentView: 'overview',
    selectedActorId: 0,
    overview: null,
    catalog: null,
    players: [],
    filteredPlayers: [],
    playerDetail: null,
    mails: [],
    giftcodes: [],
    gacha: null,
    logLastSeq: 0,
    logTimer: null,
  };

  const $ = (id) => document.getElementById(id);

  function esc(str) {
    return String(str ?? '')
      .replace(/&/g, '&amp;')
      .replace(/</g, '&lt;')
      .replace(/>/g, '&gt;')
      .replace(/"/g, '&quot;');
  }

  function fmtTime(sec) {
    if (!sec || sec <= 0) return '-';
    const d = new Date(sec * 1000);
    return d.toLocaleString('zh-CN', { hour12: false });
  }

  function fmtLocalDateTime(sec) {
    if (!sec || sec <= 0) return '';
    const d = new Date(sec * 1000);
    const pad = (n) => String(n).padStart(2, '0');
    return `${d.getFullYear()}-${pad(d.getMonth() + 1)}-${pad(d.getDate())}T${pad(d.getHours())}:${pad(d.getMinutes())}`;
  }

  function optInt(raw) {
    const s = String(raw ?? '').trim();
    if (!s) return null;
    const n = parseInt(s, 10);
    return Number.isFinite(n) ? n : null;
  }

  function toast(msg, kind = 'ok') {
    const stack = $('toast-stack');
    const el = document.createElement('div');
    el.className = `toast ${kind}`;
    el.textContent = msg;
    stack.appendChild(el);
    setTimeout(() => el.remove(), 3600);
  }

  function confirmDialog(title, message) {
    return new Promise((resolve) => {
      $('confirm-title').textContent = title;
      $('confirm-message').textContent = message;
      $('confirm-overlay').classList.remove('hidden');
      const cleanup = (val) => {
        $('confirm-overlay').classList.add('hidden');
        $('confirm-ok').onclick = null;
        $('confirm-cancel').onclick = null;
        resolve(val);
      };
      $('confirm-ok').onclick = () => cleanup(true);
      $('confirm-cancel').onclick = () => cleanup(false);
    });
  }

  async function api(method, url, body) {
    const opts = {
      method,
      headers: { 'X-Nld-Gm': '1' },
      credentials: 'same-origin',
    };
    if (body !== undefined) {
      opts.headers['Content-Type'] = 'application/json';
      opts.body = JSON.stringify(body);
    }
    const resp = await fetch(url, opts);
    const json = await resp.json().catch(() => ({ ok: false, error: `HTTP ${resp.status}` }));
    if (resp.status === 401) {
      showLogin();
      throw new Error(json.error || '请先登录');
    }
    if (!resp.ok || json.ok === false) {
      throw new Error(json.error || json.message || `请求失败 (${resp.status})`);
    }
    return json;
  }

  function stopLogPolling() {
    if (state.logTimer) {
      clearInterval(state.logTimer);
      state.logTimer = null;
    }
  }

  function showLogin() {
    stopLogPolling();
    $('login-overlay').classList.remove('hidden');
    setTimeout(() => $('login-password').focus(), 60);
  }

  function hideLogin() {
    $('login-overlay').classList.add('hidden');
    $('login-error').classList.add('hidden');
  }

  async function bootstrap() {
    bindEvents();
    try {
      const auth = await api('GET', '/api/gm/auth/status');
      $('btn-logout').classList.toggle('hidden', !auth.authRequired);
      if (auth.authRequired && !auth.authenticated) {
        showLogin();
        return;
      }
      await loadInitialData();
    } catch (err) {
      toast(`初始化失败：${err.message}`, 'err');
    }
  }

  async function loadInitialData() {
    const [catRes, ovRes, plRes] = await Promise.all([
      api('GET', '/api/gm/catalog'),
      api('GET', '/api/gm/overview'),
      api('GET', '/api/gm/players'),
    ]);
    state.catalog = catRes.data;
    state.overview = ovRes.data;
    state.players = plRes.players || [];
    state.filteredPlayers = state.players;

    if (!state.selectedActorId && state.players.length > 0) {
      state.selectedActorId = state.players[0].actorId;
    }
    renderCatalogStaticControls();
    renderGlobalPlayerSelect();
    renderOverviewShell();
    await refreshCurrentView();
  }

  function renderOverviewShell() {
    const ov = state.overview;
    if (!ov) return;
    $('sidebar-subtitle').textContent = `TCP:${ov.serverPort} · HTTP:${ov.httpPort}`;
    $('view-meta').textContent = `Day ${ov.dayKey} · FixVer ${ov.fixVersion}`;
    const pill = $('server-status-pill');
    const maint = Boolean(ov.maintenance) || !ov.serverOpen;
    pill.classList.toggle('maint', maint);
    $('server-status-text').textContent = maint ? '维护模式' : `运行中 · ${ov.onlineCount} 在线`;
  }

  function renderGlobalPlayerSelect() {
    const sel = $('global-player-select');
    sel.innerHTML = '';
    for (const p of state.players) {
      const opt = document.createElement('option');
      opt.value = p.actorId;
      opt.textContent = `${p.nickname} (${p.actorId}) Lv.${p.level}${p.online ? ' ●' : ''}`;
      if (p.actorId === state.selectedActorId) opt.selected = true;
      sel.appendChild(opt);
    }
    const cur = state.players.find((p) => p.actorId === state.selectedActorId);
    const badge = $('global-player-online');
    if (cur && cur.online) {
      badge.className = 'badge badge-success';
      badge.textContent = '在线';
    } else {
      badge.className = 'badge badge-muted';
      badge.textContent = '离线';
    }
  }

  function renderCatalogStaticControls() {
    if (!state.catalog) return;
    // 常用道具下拉
    const sel = $('item-quick-select');
    const mailSel = $('mail-attach-preset');
    sel.innerHTML = '<option value="">-- 选择常用货币/抽卡券/材料自动填入 --</option>';
    mailSel.innerHTML = '<option value="">快捷添加附件...</option>';
    for (const item of state.catalog.commonItems) {
      const label = `[${item.category}] ${item.name} (#${item.id})`;
      const o1 = document.createElement('option');
      o1.value = `${item.id}:${item.quickAmount}`;
      o1.textContent = label;
      sel.appendChild(o1);

      const o2 = document.createElement('option');
      o2.value = `${item.id}:${item.quickAmount}`;
      o2.textContent = `${item.name} ×${item.quickAmount}`;
      mailSel.appendChild(o2);
    }

    // 快捷资源包卡片
    const presetBox = $('item-presets');
    presetBox.innerHTML = '';
    for (const p of state.catalog.presets) {
      const card = document.createElement('div');
      card.className = 'preset-card';
      card.innerHTML = `
        <h4>${esc(p.name)}</h4>
        <div class="small muted">${esc(p.description)}</div>
        <button class="btn btn-primary btn-sm" data-preset="${esc(p.key)}">一键发放到当前玩家</button>
      `;
      card.querySelector('button').onclick = async () => {
        try {
          const res = await api('POST', `/api/gm/players/${state.selectedActorId}/items`, {
            mode: 'add',
            popup: true,
            items: p.items,
          });
          toast(res.message);
          await loadSelectedPlayerDetail();
          renderBagTable();
        } catch (err) {
          toast(err.message, 'err');
        }
      };
      presetBox.appendChild(card);
    }

    // 快捷单项芯片
    const chips = $('common-items-chips');
    chips.innerHTML = '';
    for (const item of state.catalog.commonItems) {
      const btn = document.createElement('button');
      btn.type = 'button';
      btn.className = 'item-chip';
      btn.innerHTML = `<span class="name">${esc(item.name)}</span><span class="amt">+${item.quickAmount}</span>`;
      btn.onclick = async () => {
        try {
          const res = await api('POST', `/api/gm/players/${state.selectedActorId}/items`, {
            mode: 'add',
            popup: true,
            items: [{ id: item.id, count: item.quickAmount }],
          });
          toast(res.message);
          await loadSelectedPlayerDetail();
          renderBagTable();
        } catch (err) {
          toast(err.message, 'err');
        }
      };
      chips.appendChild(btn);
    }

    // 默认给邮件与礼包码各加一行奖励输入
    if ($('mail-attach-rows').children.length === 0) addAttachRow('mail-attach-rows', 2, 1000);
    if ($('gc-reward-rows').children.length === 0) addAttachRow('gc-reward-rows', 2, 600);
  }

  function addAttachRow(containerId, itemId = '', count = '') {
    const box = $(containerId);
    const row = document.createElement('div');
    row.className = 'attach-row';
    row.innerHTML = `
      <input type="number" class="ar-id" min="1" placeholder="道具 ID (如 2)" value="${esc(itemId)}">
      <input type="number" class="ar-cnt" min="1" placeholder="数量 (如 1000)" value="${esc(count)}">
      <button type="button" class="btn btn-ghost btn-sm">&times;</button>
    `;
    row.querySelector('button').onclick = () => row.remove();
    box.appendChild(row);
  }

  function readAttachRows(containerId) {
    const rows = [];
    for (const el of $(containerId).querySelectorAll('.attach-row')) {
      const id = parseInt(el.querySelector('.ar-id').value, 10);
      const count = parseInt(el.querySelector('.ar-cnt').value, 10);
      if (id > 0 && count > 0) rows.push({ id, count });
    }
    return rows;
  }

  async function loadPlayersList(q = '') {
    const url = q ? `/api/gm/players?q=${encodeURIComponent(q)}` : '/api/gm/players';
    const res = await api('GET', url);
    const list = res.players || [];
    if (!q) {
      state.players = list;
      state.filteredPlayers = list;
      if (!state.players.some((p) => p.actorId === state.selectedActorId) && state.players.length > 0) {
        state.selectedActorId = state.players[0].actorId;
      }
      renderGlobalPlayerSelect();
    } else {
      state.filteredPlayers = list;
    }
  }

  async function loadSelectedPlayerDetail() {
    if (!state.selectedActorId) return null;
    const res = await api('GET', `/api/gm/players/${state.selectedActorId}`);
    state.playerDetail = res.data;
    return state.playerDetail;
  }

  async function switchView(view) {
    state.currentView = view;
    $('view-title').textContent = VIEW_TITLES[view] || view;
    document.querySelectorAll('.nav-item').forEach((btn) => {
      btn.classList.toggle('active', btn.dataset.view === view);
    });
    document.querySelectorAll('.view').forEach((sec) => {
      sec.classList.toggle('active', sec.id === `view-${view}`);
    });
    manageLogPolling();
    await refreshCurrentView();
  }

  function manageLogPolling() {
    stopLogPolling();
    if (state.currentView === 'logs' && $('log-auto').checked) {
      state.logTimer = setInterval(() => {
        fetchLogs(true).catch(() => {});
      }, 2000);
    }
  }

  async function refreshCurrentView() {
    try {
      const ovRes = await api('GET', '/api/gm/overview');
      state.overview = ovRes.data;
      renderOverviewShell();

      switch (state.currentView) {
        case 'overview':
          await loadPlayersList();
          await renderOverviewView();
          break;
        case 'logs':
          await fetchLogs(false);
          break;
        case 'players':
          await loadPlayersList($('player-search').value.trim());
          renderPlayersTable();
          break;
        case 'profile':
          await loadSelectedPlayerDetail();
          renderProfileView();
          break;
        case 'items':
          await loadSelectedPlayerDetail();
          renderBagTable();
          break;
        case 'characters':
          await loadSelectedPlayerDetail();
          renderCharactersTable();
          break;
        case 'vehicles':
          await loadSelectedPlayerDetail();
          renderVehiclesTable();
          break;
        case 'levels':
          await loadSelectedPlayerDetail();
          renderLevelsView();
          break;
        case 'mails':
          await renderMailsView();
          break;
        case 'giftcodes':
          await renderGiftCodesView();
          break;
        case 'gacha':
          await renderGachaView();
          break;
      }
    } catch (err) {
      toast(err.message, 'err');
    }
  }

  // ---------------- View 1: Overview ----------------
  async function renderOverviewView() {
    const ov = state.overview;
    const isMaint = Boolean(ov.maintenance) || !ov.serverOpen;
    $('overview-kpis').innerHTML = `
      <div class="kpi-card">
        <div class="kpi-label">当前在线玩家</div>
        <div class="kpi-value" style="color:var(--success)">${ov.onlineCount}</div>
        <div class="kpi-sub">总注册账号 ${ov.totalAccounts}（封禁 ${ov.bannedAccounts}）</div>
      </div>
      <div class="kpi-card">
        <div class="kpi-label">服务器状态</div>
        <div class="kpi-value" style="color:${isMaint ? 'var(--danger)' : 'var(--info)'}">${isMaint ? '维护中' : '开放运行'}</div>
        <div class="kpi-sub">TCP ${ov.serverPort} · HTTP ${ov.httpPort}</div>
      </div>
      <div class="kpi-card">
        <div class="kpi-label">游戏周期与热更版本</div>
        <div class="kpi-value mono">Day ${ov.dayKey}</div>
        <div class="kpi-sub">FixVersion ${ov.fixVersion} · 战令赛季 ${ov.bpSeason}</div>
      </div>
      <div class="kpi-card">
        <div class="kpi-label">开放卡池 / 存档模式</div>
        <div class="kpi-value">${ov.activePoolCount} 池</div>
        <div class="kpi-sub">${ov.saveEnabled ? '持久化落盘已开启' : '内存模式'} · ${esc(ov.serverTime)}</div>
      </div>
    `;

    $('ctrl-fixver').value = ov.fixVersion;
    $('ctrl-maint').value = String(Boolean(ov.maintenance));
    $('ctrl-maint-msg').value = ov.maintenanceMessage || '';
    $('ctrl-force-kick').checked = Boolean(ov.forceKickOnVersionBump);

    const sesRes = await api('GET', '/api/gm/sessions');
    const list = sesRes.sessions || [];
    $('sessions-count-badge').textContent = `${list.length} 在线`;
    const tbody = $('sessions-tbody');
    if (list.length === 0) {
      tbody.innerHTML = '<tr><td colspan="7" class="muted">当前暂无在线游戏客户端</td></tr>';
      return;
    }
    tbody.innerHTML = '';
    for (const s of list) {
      const tr = document.createElement('tr');
      tr.innerHTML = `
        <td class="mono">#${s.sessionId}</td>
        <td class="mono">${s.actorId}</td>
        <td><strong>${esc(s.nickname || '-')}</strong> <span class="badge badge-muted">Lv.${s.level}</span></td>
        <td class="mono small">${esc(s.accountKey)}</td>
        <td class="mono small">${esc(s.peer)}</td>
        <td class="small muted">${fmtTime(s.lastHeartbeat)}</td>
        <td class="right">
          <button class="btn btn-ghost btn-sm btn-pick">管理</button>
          <button class="btn btn-danger btn-sm btn-kick">踢下线</button>
        </td>
      `;
      tr.querySelector('.btn-pick').onclick = async () => {
        try {
          state.selectedActorId = s.actorId;
          await loadPlayersList();
          await switchView('profile');
        } catch (err) {
          toast(err.message, 'err');
        }
      };
      tr.querySelector('.btn-kick').onclick = async () => {
        if (!await confirmDialog('踢下线确认', `确定将在线玩家 ${s.nickname} (${s.actorId}) 强制踢下线吗？`)) return;
        try {
          const res = await api('POST', '/api/gm/sessions/kick', { actorId: s.actorId });
          toast(res.message);
          await refreshCurrentView();
        } catch (err) {
          toast(err.message, 'err');
        }
      };
      tbody.appendChild(tr);
    }
  }

  // ---------------- View 2: Logs ----------------
  async function fetchLogs(incremental) {
    const kw = $('log-keyword').value.trim();
    const after = incremental ? state.logLastSeq : 0;
    const qs = new URLSearchParams({ limit: '250', afterSeq: String(after) });
    if (kw) qs.set('keyword', kw);
    const res = await api('GET', `/api/gm/logs?${qs.toString()}`);
    const entries = res.data.entries || [];
    state.logLastSeq = res.data.lastSeq || state.logLastSeq;

    const consoleEl = $('log-console');
    if (!incremental) consoleEl.innerHTML = '';
    if (entries.length === 0) {
      if (!incremental) consoleEl.innerHTML = '<span class="muted log-empty">暂无匹配的日志条目</span>';
      return;
    }
    const emptyEl = consoleEl.querySelector('.log-empty');
    if (emptyEl) emptyEl.remove();
    const atBottom = consoleEl.scrollTop + consoleEl.clientHeight >= consoleEl.scrollHeight - 40;
    const frag = document.createDocumentFragment();
    for (const e of entries) {
      const span = document.createElement('span');
      span.className = 'log-line';
      if (e.line.includes('[gm-web]') || e.line.includes('[gm]')) span.classList.add('log-gm');
      else if (e.line.includes('[error]')) span.classList.add('log-err');
      else if (e.line.includes('[hotupdate]') || e.line.includes('[http]')) span.classList.add('log-hot');
      span.textContent = e.line + '\n';
      frag.appendChild(span);
    }
    consoleEl.appendChild(frag);
    if (!incremental || atBottom) consoleEl.scrollTop = consoleEl.scrollHeight;
  }

  // ---------------- View 3: Players ----------------
  function renderPlayersTable() {
    const tbody = $('players-tbody');
    const list = state.filteredPlayers;
    if (list.length === 0) {
      tbody.innerHTML = '<tr><td colspan="7" class="muted">未找到匹配的账号</td></tr>';
      return;
    }
    tbody.innerHTML = '';
    for (const p of list) {
      const tr = document.createElement('tr');
      const statusHtml = [
        p.online ? '<span class="badge badge-success">在线</span>' : '<span class="badge badge-muted">离线</span>',
        p.banned ? '<span class="badge badge-danger">已封禁</span>' : '',
        p.isPrimary ? '<span class="badge badge-warn">主档</span>' : '',
      ].join(' ');
      tr.innerHTML = `
        <td class="mono">${p.actorId}</td>
        <td><strong>${esc(p.nickname)}</strong></td>
        <td class="mono">Lv.${p.level}</td>
        <td class="mono small">${esc(p.accountKey)}</td>
        <td>${statusHtml}</td>
        <td class="small muted">${fmtTime(p.lastLogin)}<br><span class="mono">${esc(p.lastIp || '-')}</span></td>
        <td class="right">
          <button class="btn btn-ghost btn-sm btn-sel">选中管理</button>
          ${p.online ? '<button class="btn btn-ghost btn-sm btn-kick">踢出</button>' : ''}
          <button class="btn ${p.banned ? 'btn-accent' : 'btn-danger'} btn-sm btn-ban">${p.banned ? '解封' : '封禁'}</button>
        </td>
      `;
      tr.querySelector('.btn-sel').onclick = async () => {
        try {
          state.selectedActorId = p.actorId;
          await loadPlayersList();
          await switchView('profile');
        } catch (err) {
          toast(err.message, 'err');
        }
      };
      const kickBtn = tr.querySelector('.btn-kick');
      if (kickBtn) {
        kickBtn.onclick = async () => {
          try {
            const res = await api('POST', '/api/gm/sessions/kick', { actorId: p.actorId });
            toast(res.message);
            await loadPlayersList();
            await refreshCurrentView();
          } catch (err) {
            toast(err.message, 'err');
          }
        };
      }
      tr.querySelector('.btn-ban').onclick = async () => {
        const nextBan = !p.banned;
        if (nextBan && !await confirmDialog('封禁账号确认', `确定封禁 ${p.nickname} (${p.actorId})？若玩家在线将被立即踢下线。`)) return;
        try {
          const res = await api('POST', `/api/gm/players/${p.actorId}/ban`, { banned: nextBan });
          toast(res.message);
          await loadPlayersList();
          await refreshCurrentView();
        } catch (err) {
          toast(err.message, 'err');
        }
      };
      tbody.appendChild(tr);
    }
  }

  // ---------------- View 4: Profile ----------------
  function renderProfileView() {
    const d = state.playerDetail;
    if (!d) return;
    const pf = d.profile;
    $('profile-summary-kpis').innerHTML = `
      <div class="kpi-card">
        <div class="kpi-label">指挥官</div>
        <div class="kpi-value">${esc(pf.nickname || d.actorId)}</div>
        <div class="kpi-sub mono">ActorID ${d.actorId} · Lv.${pf.level}</div>
      </div>
      <div class="kpi-card">
        <div class="kpi-label">金币 / 钻石 / 信用点</div>
        <div class="kpi-value mono">${pf.gold.toLocaleString()}</div>
        <div class="kpi-sub mono">钻 ${pf.diamond.toLocaleString()} · 信用点 ${pf.credit.toLocaleString()}</div>
      </div>
      <div class="kpi-card">
        <div class="kpi-label">体力 / 动员券</div>
        <div class="kpi-value mono">${pf.stamina} 体力</div>
        <div class="kpi-sub mono">单抽 ${pf.ticket} · 十连 ${pf.tenTicket} · 信号弹 ${pf.flareTicket}</div>
      </div>
      <div class="kpi-card">
        <div class="kpi-label">收集统计</div>
        <div class="kpi-value">${d.characters.length} 角色</div>
        <div class="kpi-sub">${d.vehicles.length} 载具 · ${d.levels.length} 关卡 · ${d.unreadMails} 未读邮件</div>
      </div>
    `;
    $('pf-nickname').value = pf.nickname || '';
    $('pf-level').value = pf.level;
    $('pf-exp').value = pf.exp;
    $('pf-stamina').value = pf.stamina;
    $('pf-guide').value = pf.guide;
    $('pf-headicon').value = pf.headIcon;
    $('pf-avatar').value = pf.avatar;
    $('pf-background').value = pf.background;
  }

  // ---------------- View 5: Items ----------------
  function renderBagTable() {
    const d = state.playerDetail;
    if (!d) return;
    const kw = $('bag-search').value.trim().toLowerCase();
    const rows = (d.items || []).filter((it) =>
      !kw || String(it.id).includes(kw) || (it.name || '').toLowerCase().includes(kw)
    );
    const tbody = $('bag-tbody');
    if (rows.length === 0) {
      tbody.innerHTML = '<tr><td colspan="4" class="muted">没有匹配的道具记录</td></tr>';
      return;
    }
    tbody.innerHTML = '';
    for (const it of rows) {
      const tr = document.createElement('tr');
      tr.innerHTML = `
        <td class="mono">${it.id}</td>
        <td>${esc(it.name)}</td>
        <td class="mono"><strong>${it.count.toLocaleString()}</strong></td>
        <td class="right">
          <button class="btn btn-ghost btn-sm btn-fill">填入修改</button>
          <button class="btn btn-primary btn-sm btn-plus">+100</button>
        </td>
      `;
      tr.querySelector('.btn-fill').onclick = () => {
        $('item-id').value = it.id;
        $('item-count').value = it.count;
        $('item-mode').value = 'set';
        $('item-count').focus();
      };
      tr.querySelector('.btn-plus').onclick = async () => {
        try {
          const res = await api('POST', `/api/gm/players/${state.selectedActorId}/items`, {
            mode: 'add',
            popup: true,
            items: [{ id: it.id, count: 100 }],
          });
          toast(res.message);
          await loadSelectedPlayerDetail();
          renderBagTable();
        } catch (err) {
          toast(err.message, 'err');
        }
      };
      tbody.appendChild(tr);
    }
  }

  // ---------------- View 6: Characters ----------------
  function renderCharactersTable() {
    const d = state.playerDetail;
    if (!d || !state.catalog) return;
    const ownedMap = new Map(d.characters.map((c) => [c.id, c]));
    const filterOwned = $('char-filter-owned').value;
    const kw = $('char-search').value.trim().toLowerCase();

    const rows = state.catalog.characters.filter((meta) => {
      const owned = ownedMap.has(meta.id);
      if (filterOwned === 'owned' && !owned) return false;
      if (filterOwned === 'unowned' && owned) return false;
      if (kw && !String(meta.id).includes(kw) && !meta.factionName.toLowerCase().includes(kw)) return false;
      return true;
    });

    $('char-stats').textContent = `已拥有 ${ownedMap.size} / ${state.catalog.characters.length}`;
    const tbody = $('chars-tbody');
    tbody.innerHTML = '';
    for (const meta of rows) {
      const owned = ownedMap.get(meta.id);
      const tr = document.createElement('tr');
      tr.innerHTML = `
        <td class="mono"><strong>${meta.id}</strong></td>
        <td class="mono" style="color:var(--accent)">${'★'.repeat(meta.star)}</td>
        <td>${esc(meta.factionName)}</td>
        <td>${owned ? '<span class="badge badge-success">已拥有</span>' : '<span class="badge badge-muted">未拥有</span>'}</td>
        <td class="mono small">${owned ? `Lv.${owned.level} / 破${owned.breakLevel} / 觉${owned.awakeLevel}` : '-'}</td>
        <td class="mono small">${owned ? `技[${owned.skills.join('/')}] · 感${owned.likabilityLevel} · 肤${owned.skinId}` : '-'}</td>
        <td class="right">
          ${owned
            ? '<button class="btn btn-ghost btn-sm btn-edit">编辑</button> <button class="btn btn-accent btn-sm btn-max">满配</button>'
            : '<button class="btn btn-primary btn-sm btn-unlock">解锁</button>'}
        </td>
      `;
      if (owned) {
        tr.querySelector('.btn-edit').onclick = () => openCharModal(meta, owned);
        tr.querySelector('.btn-max').onclick = async () => {
          try {
            const res = await api('POST', `/api/gm/players/${state.selectedActorId}/characters/edit`, {
              id: meta.id,
              maxOut: true,
            });
            toast(res.message);
            await loadSelectedPlayerDetail();
            renderCharactersTable();
          } catch (err) {
            toast(err.message, 'err');
          }
        };
      } else {
        tr.querySelector('.btn-unlock').onclick = async () => {
          try {
            const res = await api('POST', `/api/gm/players/${state.selectedActorId}/characters/unlock`, {
              ids: [meta.id],
            });
            toast(res.message);
            await loadSelectedPlayerDetail();
            renderCharactersTable();
          } catch (err) {
            toast(err.message, 'err');
          }
        };
      }
      tbody.appendChild(tr);
    }
  }

  function openCharModal(meta, owned) {
    $('char-modal-title').textContent = `编辑角色 #${meta.id} (${'★'.repeat(meta.star)})`;
    $('ce-id').value = meta.id;
    $('ce-level').max = meta.maxLevel;
    $('ce-level').value = owned.level;
    $('ce-break').max = meta.maxBreak;
    $('ce-break').value = owned.breakLevel;
    $('ce-awake').max = meta.maxAwake;
    $('ce-awake').value = owned.awakeLevel;
    $('ce-likability').max = meta.maxLikability;
    $('ce-likability').value = owned.likabilityLevel;
    $('ce-sk1').value = owned.skills[0] || 1;
    $('ce-sk2').value = owned.skills[1] || 1;
    $('ce-sk3').value = owned.skills[2] || 1;
    $('ce-skin').value = owned.skinId || 1;
    $('char-modal').classList.remove('hidden');
  }

  // ---------------- View 7: Vehicles ----------------
  function renderVehiclesTable() {
    const d = state.playerDetail;
    if (!d || !state.catalog) return;
    const ownedMap = new Map(d.vehicles.map((v) => [v.id, v]));
    $('vehicle-stats').textContent = `已拥有 ${ownedMap.size} / ${state.catalog.vehicles.length}`;
    const tbody = $('vehicles-tbody');
    tbody.innerHTML = '';
    for (const meta of state.catalog.vehicles) {
      const owned = ownedMap.get(meta.id);
      const tr = document.createElement('tr');
      tr.innerHTML = `
        <td class="mono"><strong>${meta.id}</strong></td>
        <td>${esc(meta.typeName)}</td>
        <td class="mono">T${meta.tier}</td>
        <td>${owned ? '<span class="badge badge-success">已拥有</span>' : '<span class="badge badge-muted">未拥有</span>'}</td>
        <td class="mono small">${owned ? `${owned.componentCount} 个部件` : '-'}</td>
        <td class="right">
          ${owned ? '<span class="muted small">已解锁</span>' : '<button class="btn btn-primary btn-sm btn-unlock">解锁载具</button>'}
        </td>
      `;
      const btn = tr.querySelector('.btn-unlock');
      if (btn) {
        btn.onclick = async () => {
          try {
            const res = await api('POST', `/api/gm/players/${state.selectedActorId}/vehicles/unlock`, { ids: [meta.id] });
            toast(res.message);
            await loadSelectedPlayerDetail();
            renderVehiclesTable();
          } catch (err) {
            toast(err.message, 'err');
          }
        };
      }
      tbody.appendChild(tr);
    }
  }

  // ---------------- View 8: Levels ----------------
  function renderLevelsView() {
    const d = state.playerDetail;
    if (!d || !state.catalog) return;
    const passedMap = new Map(d.levels.map((l) => [l.id, l]));
    $('level-stats').textContent = `已通关 ${d.levels.length} 关（三星 ${d.levels.filter((l) => l.stars >= 3).length} 关）`;
    const kw = $('chapter-search').value.trim().toLowerCase();
    const box = $('chapters-list');
    box.innerHTML = '';
    for (const ch of state.catalog.chapters) {
      if (ch.levelCount === 0) continue;
      if (kw && !String(ch.id).includes(kw) && !ch.typeName.toLowerCase().includes(kw) && !ch.levels.some((l) => String(l.id).includes(kw))) {
        continue;
      }
      const passedInCh = ch.levels.filter((l) => passedMap.has(l.id)).length;
      const card = document.createElement('div');
      card.className = 'chapter-card';
      card.innerHTML = `
        <div class="row-between">
          <div>
            <strong>章节 #${ch.id}</strong>
            <span class="badge badge-muted">${esc(ch.typeName)}</span>
          </div>
          <button class="btn btn-primary btn-sm btn-ch-3star">整章三星 (${passedInCh}/${ch.levelCount})</button>
        </div>
        <div class="level-pills"></div>
      `;
      card.querySelector('.btn-ch-3star').onclick = async () => {
        try {
          const res = await api('POST', `/api/gm/players/${state.selectedActorId}/levels/unlock`, {
            action: 'chapter',
            chapterId: ch.id,
            stars: 3,
          });
          toast(res.message);
          await loadSelectedPlayerDetail();
          renderLevelsView();
        } catch (err) {
          toast(err.message, 'err');
        }
      };
      const pills = card.querySelector('.level-pills');
      for (const lv of ch.levels) {
        const rec = passedMap.get(lv.id);
        const pill = document.createElement('button');
        pill.type = 'button';
        pill.className = `level-pill${rec ? ' passed' : ''}`;
        pill.textContent = rec ? `${lv.id} ★${rec.stars}` : `${lv.id}`;
        pill.title = '点击立即三星解锁此关卡';
        pill.onclick = async () => {
          try {
            const res = await api('POST', `/api/gm/players/${state.selectedActorId}/levels/unlock`, {
              action: 'ids',
              ids: [lv.id],
              stars: 3,
            });
            toast(res.message);
            await loadSelectedPlayerDetail();
            renderLevelsView();
          } catch (err) {
            toast(err.message, 'err');
          }
        };
        pills.appendChild(pill);
      }
      box.appendChild(card);
    }
  }

  // ---------------- View 9: Mails ----------------
  async function renderMailsView() {
    const res = await api('GET', `/api/gm/players/${state.selectedActorId}/mails`);
    state.mails = res.mails || [];
    const tbody = $('mails-tbody');
    if (state.mails.length === 0) {
      tbody.innerHTML = '<tr><td colspan="4" class="muted">该玩家邮箱为空</td></tr>';
      return;
    }
    tbody.innerHTML = '';
    for (const m of [...state.mails].reverse()) {
      const st = m.status === 2
        ? '<span class="badge badge-muted">已领</span>'
        : m.status === 1
          ? '<span class="badge badge-info">已读</span>'
          : '<span class="badge badge-warn">未读</span>';
      const itemsText = (m.items || []).map((p) => Array.isArray(p) ? `#${p[0]}×${p[1]}` : `#${p.id}×${p.count}`).join(', ') || '无附件';
      const mailIdStr = m.idStr || String(m.id);
      const tr = document.createElement('tr');
      tr.innerHTML = `
        <td><strong>${esc(m.title || '(无标题)')}</strong><div class="mono small muted">${esc(mailIdStr)}</div></td>
        <td>${st}</td>
        <td class="mono small">${esc(itemsText)}</td>
        <td class="right"><button class="btn btn-danger btn-sm btn-del">删除</button></td>
      `;
      tr.querySelector('.btn-del').onclick = async () => {
        try {
          const r = await api('POST', `/api/gm/players/${state.selectedActorId}/mails/delete`, {
            mailId: mailIdStr,
            forceAll: true,
          });
          toast(r.message);
          await renderMailsView();
        } catch (err) {
          toast(err.message, 'err');
        }
      };
      tbody.appendChild(tr);
    }
  }

  // ---------------- View 10: GiftCodes ----------------
  async function renderGiftCodesView() {
    const res = await api('GET', '/api/gm/giftcodes');
    state.giftcodes = res.codes || [];
    const tbody = $('giftcodes-tbody');
    tbody.innerHTML = '';
    for (const c of state.giftcodes) {
      const rewText = (c.rewards || []).map((r) => `${r.name}(#${r.id})×${r.count}`).join('、');
      const canDelete = Boolean(c.canDelete ?? !c.isBuiltin);
      const delLabel = c.isBuiltin ? '恢复默认' : '删除';
      const badgeHtml = c.isBuiltin
        ? (c.isCustomOverride ? '<span class="badge badge-warn">内置(已覆盖)</span>' : '<span class="badge badge-muted">内置</span>')
        : '<span class="badge badge-info">自定义</span>';
      const tr = document.createElement('tr');
      tr.innerHTML = `
        <td class="mono"><strong>${esc(c.code)}</strong></td>
        <td>
          ${badgeHtml}
          <span>${esc(c.title || '-')}</span>
          ${c.expireUnix > 0 ? `<div class="small muted">截止 ${fmtTime(c.expireUnix)}</div>` : ''}
        </td>
        <td class="small">${esc(rewText)}</td>
        <td class="right">
          <button class="btn btn-ghost btn-sm btn-edit">编辑</button>
          ${canDelete ? `<button class="btn btn-danger btn-sm btn-del">${delLabel}</button>` : ''}
        </td>
      `;
      tr.querySelector('.btn-edit').onclick = () => {
        $('gc-code').value = c.code;
        $('gc-title').value = c.title || '';
        $('gc-expire').value = fmtLocalDateTime(c.expireUnix);
        $('gc-reward-rows').innerHTML = '';
        for (const r of c.rewards || []) addAttachRow('gc-reward-rows', r.id, r.count);
      };
      const delBtn = tr.querySelector('.btn-del');
      if (delBtn) {
        delBtn.onclick = async () => {
          try {
            const r = await api('DELETE', `/api/gm/giftcodes/${encodeURIComponent(c.code)}`);
            toast(r.message);
            await renderGiftCodesView();
          } catch (err) {
            toast(err.message, 'err');
          }
        };
      }
      tbody.appendChild(tr);
    }
  }

  // ---------------- View 11: Gacha ----------------
  async function renderGachaView() {
    const [gRes] = await Promise.all([
      api('GET', '/api/gm/gacha'),
      loadSelectedPlayerDetail(),
    ]);
    state.gacha = gRes.data;
    renderGachaPoolsTable();
    renderPityTable();
  }

  function renderGachaPoolsTable() {
    if (!state.gacha) return;
    const kw = $('gacha-search').value.trim().toLowerCase();
    const tbody = $('gacha-pools-tbody');
    tbody.innerHTML = '';
    for (const p of state.gacha.pools) {
      if (kw && !String(p.id).includes(kw) && !(p.name || '').toLowerCase().includes(kw)) continue;
      const tr = document.createElement('tr');
      tr.innerHTML = `
        <td><input type="checkbox" class="gacha-pool-chk" data-pid="${p.id}" ${p.active ? 'checked' : ''}></td>
        <td class="mono">${p.id}</td>
        <td><strong>${esc(p.name || '-')}</strong></td>
        <td class="mono small">${p.upCharacter ? `UP #${p.upCharacter}` : '无 UP'} · G${p.gachaGroup}</td>
        <td class="mono small">${p.firstPityLimit}/${p.pityLimit}</td>
      `;
      tr.querySelector('input').onchange = (e) => {
        p.active = e.target.checked;
      };
      tbody.appendChild(tr);
    }
  }

  function renderPityTable() {
    const d = state.playerDetail;
    const tbody = $('pity-tbody');
    const rows = (d && d.rafflePity) || [];
    if (rows.length === 0) {
      tbody.innerHTML = '<tr><td colspan="5" class="muted">当前玩家暂无抽卡保底记录</td></tr>';
      return;
    }
    tbody.innerHTML = '';
    for (const r of rows) {
      const tr = document.createElement('tr');
      tr.innerHTML = `
        <td><strong>${esc(r.poolName)}</strong><div class="mono small muted">#${r.poolId}</div></td>
        <td class="mono">${r.pityLeft}</td>
        <td class="mono">${r.totalDraws}</td>
        <td>${r.guaranteedUp ? '<span class="badge badge-warn">必出UP</span>' : '<span class="badge badge-muted">小保底</span>'}</td>
        <td class="right"><button class="btn btn-ghost btn-sm btn-reset">重置</button></td>
      `;
      tr.querySelector('.btn-reset').onclick = async () => {
        try {
          const res = await api('POST', `/api/gm/players/${state.selectedActorId}/gacha/reset-pity`, { poolId: r.poolId });
          toast(res.message);
          await loadSelectedPlayerDetail();
          renderPityTable();
        } catch (err) {
          toast(err.message, 'err');
        }
      };
      tbody.appendChild(tr);
    }
  }

  // ---------------- Event Bindings ----------------
  function bindEvents() {
    // 导航切换
    $('sidebar-nav').addEventListener('click', (e) => {
      const btn = e.target.closest('.nav-item');
      if (btn && btn.dataset.view) switchView(btn.dataset.view);
    });

    // 顶栏玩家切换与刷新
    $('global-player-select').onchange = async (e) => {
      state.selectedActorId = parseInt(e.target.value, 10);
      renderGlobalPlayerSelect();
      await refreshCurrentView();
    };
    $('btn-refresh-all').onclick = async () => {
      try {
        await loadPlayersList();
        await refreshCurrentView();
        toast('已刷新最新数据');
      } catch (err) {
        toast(err.message, 'err');
      }
    };

    // 登录与退出
    $('login-form').onsubmit = async (e) => {
      e.preventDefault();
      try {
        await api('POST', '/api/gm/auth/login', { password: $('login-password').value });
        $('login-password').value = '';
        hideLogin();
        await loadInitialData();
        toast('登录成功');
      } catch (err) {
        $('login-error').textContent = err.message;
        $('login-error').classList.remove('hidden');
      }
    };
    $('btn-logout').onclick = async () => {
      try {
        await api('POST', '/api/gm/auth/logout', {});
      } catch (err) {
        toast(err.message, 'err');
      }
      showLogin();
    };

    // 运维操作
    $('broadcast-form').onsubmit = async (e) => {
      e.preventDefault();
      try {
        const res = await api('POST', '/api/gm/broadcast', {
          content: $('broadcast-text').value,
          persist: $('broadcast-persist').checked,
        });
        toast(res.message);
      } catch (err) {
        toast(err.message, 'err');
      }
    };

    $('maintenance-form').onsubmit = async (e) => {
      e.preventDefault();
      const maint = $('ctrl-maint').value === 'true';
      if (maint && !await confirmDialog('开启维护模式', '开启维护模式将立即踢出所有在线玩家并禁止新登录，确定继续吗？')) return;
      try {
        const payload = {
          maintenance: maint,
          maintenanceMessage: $('ctrl-maint-msg').value,
          forceKickOnVersionBump: $('ctrl-force-kick').checked,
        };
        const fixVer = optInt($('ctrl-fixver').value);
        if (fixVer !== null && fixVer >= 1) payload.fixVersion = fixVer;
        const res = await api('POST', '/api/gm/maintenance', payload);
        toast(res.message);
        await refreshCurrentView();
      } catch (err) {
        toast(err.message, 'err');
      }
    };

    $('btn-reload-cfg').onclick = async () => {
      try {
        const res = await api('POST', '/api/gm/reload', {});
        toast(res.message);
        await refreshCurrentView();
      } catch (err) {
        toast(err.message, 'err');
      }
    };

    $('btn-daychange').onclick = async () => {
      try {
        const res = await api('POST', '/api/gm/daychange', {});
        toast(res.message);
        await refreshCurrentView();
      } catch (err) {
        toast(err.message, 'err');
      }
    };

    $('btn-kick-all').onclick = async () => {
      if (!await confirmDialog('全服踢下线', '确定强制断开当前所有在线玩家的连接吗？')) return;
      try {
        const res = await api('POST', '/api/gm/sessions/kick', { actorId: 0 });
        toast(res.message);
        await refreshCurrentView();
      } catch (err) {
        toast(err.message, 'err');
      }
    };

    // 日志控件
    $('btn-log-refresh').onclick = () => fetchLogs(false).catch((err) => toast(err.message, 'err'));
    $('btn-log-clear').onclick = () => { $('log-console').innerHTML = ''; };
    $('log-auto').onchange = manageLogPolling;
    $('log-keyword').onkeydown = (e) => { if (e.key === 'Enter') fetchLogs(false).catch((err) => toast(err.message, 'err')); };

    // 账号搜索
    $('btn-player-search').onclick = async () => {
      try {
        await loadPlayersList($('player-search').value.trim());
        renderPlayersTable();
      } catch (err) {
        toast(err.message, 'err');
      }
    };
    $('player-search').onkeydown = (e) => { if (e.key === 'Enter') $('btn-player-search').click(); };

    // 指挥官档案
    $('btn-guide-skip').onclick = () => { $('pf-guide').value = 1000; };
    $('profile-form').onsubmit = async (e) => {
      e.preventDefault();
      try {
        const payload = { nickname: $('pf-nickname').value };
        const map = [
          ['level', 'pf-level'],
          ['exp', 'pf-exp'],
          ['stamina', 'pf-stamina'],
          ['guide', 'pf-guide'],
          ['headIcon', 'pf-headicon'],
          ['avatar', 'pf-avatar'],
          ['background', 'pf-background'],
        ];
        for (const [k, id] of map) {
          const v = optInt($(id).value);
          if (v !== null) payload[k] = v;
        }
        const res = await api('POST', `/api/gm/players/${state.selectedActorId}/profile`, payload);
        toast(res.message);
        await loadPlayersList();
        await loadSelectedPlayerDetail();
        renderProfileView();
      } catch (err) {
        toast(err.message, 'err');
      }
    };

    // 道具表单
    $('item-quick-select').onchange = (e) => {
      if (!e.target.value) return;
      const [id, amt] = e.target.value.split(':');
      $('item-id').value = id;
      $('item-count').value = amt;
    };
    $('item-form').onsubmit = async (e) => {
      e.preventDefault();
      try {
        const res = await api('POST', `/api/gm/players/${state.selectedActorId}/items`, {
          mode: $('item-mode').value,
          popup: $('item-popup').value === 'true',
          items: [{ id: parseInt($('item-id').value, 10), count: parseInt($('item-count').value, 10) }],
        });
        toast(res.message);
        await loadSelectedPlayerDetail();
        renderBagTable();
      } catch (err) {
        toast(err.message, 'err');
      }
    };
    $('bag-search').oninput = renderBagTable;

    // 角色操作与弹窗
    $('char-filter-owned').onchange = renderCharactersTable;
    $('char-search').oninput = renderCharactersTable;
    $('btn-unlock-all-chars').onclick = async () => {
      if (!await confirmDialog('解锁全图鉴角色', `确定为玩家 ${state.selectedActorId} 解锁全部配置角色（含默认皮肤）吗？`)) return;
      try {
        const res = await api('POST', `/api/gm/players/${state.selectedActorId}/characters/unlock`, { all: true });
        toast(res.message);
        await loadSelectedPlayerDetail();
        renderCharactersTable();
      } catch (err) {
        toast(err.message, 'err');
      }
    };
    $('btn-max-all-chars').onclick = async () => {
      if (!await confirmDialog('已拥有角色一键满配', `确定将玩家 ${state.selectedActorId} 的所有已拥有角色设为满级/满突破/满觉醒/满技能/满好感吗？`)) return;
      try {
        const res = await api('POST', `/api/gm/players/${state.selectedActorId}/characters/edit`, { maxAllOwned: true });
        toast(res.message);
        await loadSelectedPlayerDetail();
        renderCharactersTable();
      } catch (err) {
        toast(err.message, 'err');
      }
    };
    $('char-modal-close').onclick = () => $('char-modal').classList.add('hidden');
    $('ce-cancel-btn').onclick = () => $('char-modal').classList.add('hidden');
    $('ce-max-btn').onclick = async () => {
      try {
        const cid = parseInt($('ce-id').value, 10);
        const res = await api('POST', `/api/gm/players/${state.selectedActorId}/characters/edit`, { id: cid, maxOut: true });
        $('char-modal').classList.add('hidden');
        toast(res.message);
        await loadSelectedPlayerDetail();
        renderCharactersTable();
      } catch (err) {
        toast(err.message, 'err');
      }
    };
    $('char-edit-form').onsubmit = async (e) => {
      e.preventDefault();
      try {
        const payload = {
          id: parseInt($('ce-id').value, 10),
          skills: [optInt($('ce-sk1').value), optInt($('ce-sk2').value), optInt($('ce-sk3').value)],
        };
        const fields = [
          ['level', 'ce-level'],
          ['breakLevel', 'ce-break'],
          ['awakeLevel', 'ce-awake'],
          ['likabilityLevel', 'ce-likability'],
          ['skinId', 'ce-skin'],
        ];
        for (const [k, id] of fields) {
          const v = optInt($(id).value);
          if (v !== null) payload[k] = v;
        }
        const res = await api('POST', `/api/gm/players/${state.selectedActorId}/characters/edit`, payload);
        $('char-modal').classList.add('hidden');
        toast(res.message);
        await loadSelectedPlayerDetail();
        renderCharactersTable();
      } catch (err) {
        toast(err.message, 'err');
      }
    };

    // 载具
    $('btn-unlock-all-vehicles').onclick = async () => {
      if (!await confirmDialog('解锁全部载具', `确定为玩家 ${state.selectedActorId} 解锁全部 48 辆载具吗？`)) return;
      try {
        const res = await api('POST', `/api/gm/players/${state.selectedActorId}/vehicles/unlock`, { all: true });
        toast(res.message);
        await loadSelectedPlayerDetail();
        renderVehiclesTable();
      } catch (err) {
        toast(err.message, 'err');
      }
    };

    // 关卡
    $('chapter-search').oninput = renderLevelsView;
    $('level-single-form').onsubmit = async (e) => {
      e.preventDefault();
      try {
        const res = await api('POST', `/api/gm/players/${state.selectedActorId}/levels/unlock`, {
          action: 'ids',
          ids: [parseInt($('lvl-id').value, 10)],
          stars: parseInt($('lvl-stars').value, 10),
        });
        toast(res.message);
        await loadSelectedPlayerDetail();
        renderLevelsView();
      } catch (err) {
        toast(err.message, 'err');
      }
    };
    $('btn-unlock-main-levels').onclick = async () => {
      try {
        const res = await api('POST', `/api/gm/players/${state.selectedActorId}/levels/unlock`, { action: 'all_main', stars: 3 });
        toast(res.message);
        await loadSelectedPlayerDetail();
        renderLevelsView();
      } catch (err) {
        toast(err.message, 'err');
      }
    };
    $('btn-unlock-all-levels').onclick = async () => {
      if (!await confirmDialog('全关卡三星解锁', '确定解锁该玩家的全部章节（含主线/资源/活动）并设为三星吗？')) return;
      try {
        const res = await api('POST', `/api/gm/players/${state.selectedActorId}/levels/unlock`, { action: 'all', stars: 3 });
        toast(res.message);
        await loadSelectedPlayerDetail();
        renderLevelsView();
      } catch (err) {
        toast(err.message, 'err');
      }
    };
    $('btn-reset-stars').onclick = async () => {
      if (!await confirmDialog('清空所有星级', '将清空该玩家所有已通关关卡的星级（保留通关记录），确定继续吗？')) return;
      try {
        const res = await api('POST', `/api/gm/players/${state.selectedActorId}/levels/unlock`, { action: 'reset_stars', stars: 0 });
        toast(res.message);
        await loadSelectedPlayerDetail();
        renderLevelsView();
      } catch (err) {
        toast(err.message, 'err');
      }
    };

    // 邮件
    $('mail-attach-preset').onchange = (e) => {
      if (!e.target.value) return;
      const [id, cnt] = e.target.value.split(':');
      addAttachRow('mail-attach-rows', id, cnt);
      e.target.value = '';
    };
    $('btn-mail-add-row').onclick = () => addAttachRow('mail-attach-rows');
    $('mail-send-form').onsubmit = async (e) => {
      e.preventDefault();
      try {
        const sendAll = $('mail-scope').value === 'all';
        if (!sendAll && !state.selectedActorId) {
          toast('请先在顶部选择收件玩家，或切换为全服发送', 'err');
          return;
        }
        if (sendAll && !await confirmDialog('全服发送邮件', '确定向全服所有账号发送此封系统邮件吗？')) return;
        const res = await api('POST', '/api/gm/mails/send', {
          actorId: state.selectedActorId,
          sendAll,
          title: $('mail-title').value,
          body: $('mail-body').value,
          expireDays: parseInt($('mail-expire').value, 10) || 30,
          items: readAttachRows('mail-attach-rows'),
        });
        toast(res.message);
        $('mail-title').value = '';
        $('mail-body').value = '';
        await renderMailsView();
      } catch (err) {
        toast(err.message, 'err');
      }
    };
    $('btn-mail-clean-claimed').onclick = async () => {
      try {
        const res = await api('POST', `/api/gm/players/${state.selectedActorId}/mails/delete`, { mailId: 0, forceAll: false });
        toast(res.message);
        await renderMailsView();
      } catch (err) {
        toast(err.message, 'err');
      }
    };

    // 礼包码
    $('btn-gc-add-row').onclick = () => addAttachRow('gc-reward-rows');
    $('giftcode-form').onsubmit = async (e) => {
      e.preventDefault();
      try {
        const dt = $('gc-expire').value;
        const expireUnix = dt ? Math.floor(new Date(dt).getTime() / 1000) : 0;
        const res = await api('POST', '/api/gm/giftcodes', {
          code: $('gc-code').value,
          title: $('gc-title').value,
          expireUnix,
          rewards: readAttachRows('gc-reward-rows'),
        });
        toast(res.message);
        $('gc-code').value = '';
        $('gc-title').value = '';
        $('gc-expire').value = '';
        await renderGiftCodesView();
      } catch (err) {
        toast(err.message, 'err');
      }
    };

    // 卡池
    $('gacha-search').oninput = renderGachaPoolsTable;
    $('btn-gacha-save').onclick = async () => {
      if (!state.gacha) return;
      const activePools = state.gacha.pools.filter((p) => p.active).map((p) => p.id);
      if (activePools.length === 0) {
        toast('请至少勾选一个开放卡池', 'err');
        return;
      }
      try {
        const res = await api('POST', '/api/gm/gacha/active', { activePools });
        toast(res.message);
        await renderGachaView();
      } catch (err) {
        toast(err.message, 'err');
      }
    };
    $('btn-pity-reset-all').onclick = async () => {
      if (!await confirmDialog('清空保底记录', `确定清空玩家 ${state.selectedActorId} 的所有卡池保底进度吗？`)) return;
      try {
        const res = await api('POST', `/api/gm/players/${state.selectedActorId}/gacha/reset-pity`, { poolId: 0 });
        toast(res.message);
        await loadSelectedPlayerDetail();
        renderPityTable();
      } catch (err) {
        toast(err.message, 'err');
      }
    };
  }

  document.addEventListener('DOMContentLoaded', bootstrap);
})();
