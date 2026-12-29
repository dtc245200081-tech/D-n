// Stage 5 Student.Web Client: REST + Idempotency-Key + X-Correlation-ID + SignalR monotonic capacityVersion guard
const courseVersions = new Map();

export function shouldApplyCourseUpdate(courseId, incomingVersion) {
  const current = courseVersions.get(courseId) ?? -1;
  if (incomingVersion <= current) {
    return false;
  }
  courseVersions.set(courseId, incomingVersion);
  return true;
}

export function syncCourseVersion(courseId, snapshotVersion) {
  courseVersions.set(courseId, snapshotVersion);
}

export function resetCourseVersions() {
  courseVersions.clear();
}

export async function loadRuntimeConfig() {
  const res = await fetch('/config.json', { cache: 'no-store' });
  if (!res.ok) {
    throw new Error(`Không thể tải /config.json (${res.status})`);
  }
  return res.json();
}

const SEED_STUDENTS = new Set([
  '11111111-1111-4111-8111-111111111111',
  '11111111-1111-4111-8111-111111111112',
  '11111111-1111-4111-8111-111111111113'
]);

const UUID_REGEX = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

function createUuid() {
  if (globalThis.crypto?.randomUUID) {
    return globalThis.crypto.randomUUID();
  }
  return 'xxxxxxxx-xxxx-4xxx-yxxx-xxxxxxxxxxxx'.replace(/[xy]/g, (c) => {
    const r = (Math.random() * 16) | 0;
    const v = c === 'x' ? r : (r & 0x3) | 0x8;
    return v.toString(16);
  });
}

function escapeHtml(value) {
  return String(value ?? '')
    .replaceAll('&', '&amp;')
    .replaceAll('<', '&lt;')
    .replaceAll('>', '&gt;')
    .replaceAll('"', '&quot;')
    .replaceAll("'", '&#39;');
}

function formatLocalTimestamp(isoString) {
  if (!isoString) return '—';
  const dt = new Date(isoString);
  if (Number.isNaN(dt.getTime())) return String(isoString);
  return dt.toLocaleString('vi-VN', {
    hour12: false,
    year: 'numeric',
    month: '2-digit',
    day: '2-digit',
    hour: '2-digit',
    minute: '2-digit',
    second: '2-digit'
  });
}

const state = {
  config: null,
  courses: [],
  myRegistrations: [],
  regFilterStatus: 'active',
  courseSearch: '',
  pendingRequests: new Set(),
  subscribedCourses: new Set(),
  flashedCourses: new Set(),
  realtimeEventCount: 0,
  hubConnection: null
};

const els = {};

function cacheElements() {
  els.signalrStatus = document.getElementById('signalr-status');
  els.signalrStatusText = document.getElementById('signalr-status-text');
  els.endpointInfo = document.getElementById('endpoint-info');
  els.kpiCourses = document.getElementById('kpi-courses');
  els.kpiSeats = document.getElementById('kpi-seats');
  els.kpiEnrolled = document.getElementById('kpi-enrolled');
  els.kpiEvents = document.getElementById('kpi-events');
  els.studentSelect = document.getElementById('student-select');
  els.studentIdInput = document.getElementById('student-id');
  els.btnRefresh = document.getElementById('btn-refresh');
  els.courseFilter = document.getElementById('course-filter');
  els.coursesBody = document.getElementById('courses-body');
  els.myRegistrationsBody = document.getElementById('my-registrations-body');
  els.tabActive = document.getElementById('tab-active');
  els.tabAll = document.getElementById('tab-all');
  els.feedbackBanner = document.getElementById('feedback-banner');
  els.feedbackMessage = document.getElementById('feedback-message');
  els.feedbackClose = document.getElementById('feedback-close');
  els.activityLog = document.getElementById('activity-log');
  els.btnClearLog = document.getElementById('btn-clear-log');
}

function setSignalRBadge(mode, text) {
  if (!els.signalrStatus) return;
  els.signalrStatus.className = `badge badge-${mode}`;
  els.signalrStatusText.textContent = text;
}

function showBanner(type, message) {
  if (!els.feedbackBanner) return;
  els.feedbackBanner.className = `alert alert-${type}`;
  els.feedbackMessage.textContent = message;
  els.feedbackBanner.hidden = false;
}

function hideBanner() {
  if (els.feedbackBanner) {
    els.feedbackBanner.hidden = true;
  }
}

function appendActivity(message, meta) {
  if (!els.activityLog) return;
  const li = document.createElement('li');
  li.className = 'activity-item';
  li.innerHTML = `<span>${escapeHtml(message)}</span><span class="activity-meta mono">${escapeHtml(meta)}</span>`;
  els.activityLog.prepend(li);
  while (els.activityLog.children.length > 30) {
    els.activityLog.removeChild(els.activityLog.lastElementChild);
  }
}

function getStudentId() {
  return (els.studentIdInput?.value ?? '').trim();
}

async function apiFetch(path, options = {}) {
  const correlationId = createUuid();
  const headers = new Headers(options.headers ?? {});
  headers.set('X-Correlation-ID', correlationId);

  const url = `${state.config.registrationApiUrl.replace(/\/+$/, '')}${path}`;
  const response = await fetch(url, { ...options, headers });
  const serverCorrelationId = response.headers.get('X-Correlation-ID') || correlationId;

  let body = null;
  const text = await response.text();
  if (text) {
    try {
      body = JSON.parse(text);
    } catch {
      body = { detail: text };
    }
  }

  if (!response.ok) {
    const code = body?.code ? `[${body.code}] ` : '';
    const detail = body?.detail || body?.title || `HTTP ${response.status}`;
    const trace = body?.traceId || serverCorrelationId;
    const err = new Error(`${code}${detail}`);
    err.status = response.status;
    err.traceId = trace;
    throw err;
  }

  return { data: body, correlationId: serverCorrelationId };
}

function renderKpis() {
  const totalSeats = state.courses.reduce((sum, c) => sum + (c.remainingSeats ?? 0), 0);
  const confirmedCount = state.myRegistrations.filter((r) => r.status === 'Confirmed').length;

  els.kpiCourses.textContent = String(state.courses.length);
  els.kpiSeats.textContent = String(totalSeats);
  els.kpiEnrolled.textContent = String(confirmedCount);
  els.kpiEvents.textContent = String(state.realtimeEventCount);
}

function renderCourses() {
  const keyword = state.courseSearch.trim().toLowerCase();
  const filtered = keyword
    ? state.courses.filter((c) =>
        c.courseCode.toLowerCase().includes(keyword) ||
        c.courseName.toLowerCase().includes(keyword))
    : state.courses;

  if (filtered.length === 0) {
    els.coursesBody.innerHTML = '<tr><td colspan="6" class="empty-cell">Không có lớp học phần phù hợp.</td></tr>';
    return;
  }

  const activeCourseIds = new Set(
    state.myRegistrations
      .filter((r) => r.status === 'Confirmed' || r.status === 'Pending')
      .map((r) => r.courseId)
  );

  els.coursesBody.innerHTML = filtered.map((c) => {
    const pct = c.capacity > 0 ? Math.min(100, Math.round((c.registeredCount / c.capacity) * 100)) : 100;
    const isFull = c.remainingSeats <= 0;
    const isLow = !isFull && c.remainingSeats <= 3;
    const isEnrolled = activeCourseIds.has(c.id);
    const isPending = state.pendingRequests.has(`reg:${c.id}`);
    const barClass = isFull ? 'full' : isLow ? 'low' : '';
    const statusPill = isEnrolled
      ? '<span class="pill pill-enrolled">Đã đăng ký</span>'
      : isFull
        ? '<span class="pill pill-full">Đã đầy</span>'
        : isLow
          ? '<span class="pill pill-low">Sắp hết chỗ</span>'
          : '<span class="pill pill-open">Còn chỗ</span>';
    const flashClass = state.flashedCourses.has(c.id) ? 'row-flash' : '';

    return `
      <tr data-course-id="${escapeHtml(c.id)}" class="${flashClass}">
        <td class="course-code mono">${escapeHtml(c.courseCode)}</td>
        <td>
          <div>${escapeHtml(c.courseName)}</div>
          <div>${statusPill}</div>
        </td>
        <td>
          <div class="seat-meter">
            <span class="mono">${c.registeredCount}/${c.capacity}</span>
            <div class="seat-bar"><div class="seat-bar-fill ${barClass}" style="width: ${pct}%"></div></div>
          </div>
        </td>
        <td class="mono"><strong>${c.remainingSeats}</strong></td>
        <td class="mono">v${c.capacityVersion}</td>
        <td>
          <button
            class="btn btn-primary btn-sm"
            type="button"
            data-action="register"
            data-course-id="${escapeHtml(c.id)}"
            ${isPending ? 'disabled' : ''}>
            ${isPending ? 'Đang xử lý...' : 'Đăng ký'}
          </button>
        </td>
      </tr>
    `;
  }).join('');
}

function renderMyRegistrations() {
  if (state.myRegistrations.length === 0) {
    els.myRegistrationsBody.innerHTML = '<tr><td colspan="4" class="empty-cell">Chưa có học phần nào.</td></tr>';
    return;
  }

  els.myRegistrationsBody.innerHTML = state.myRegistrations.map((r) => {
    const canCancel = r.status === 'Confirmed';
    const isPending = state.pendingRequests.has(`cancel:${r.registrationId}`);
    const pillClass = r.status === 'Confirmed'
      ? 'pill-open'
      : r.status === 'Rejected'
        ? 'pill-full'
        : 'pill-muted';

    return `
      <tr>
        <td>
          <div class="course-code mono">${escapeHtml(r.courseCode)}</div>
          <div>${escapeHtml(r.courseName)}</div>
        </td>
        <td><span class="pill ${pillClass}">${escapeHtml(r.status)}</span></td>
        <td class="mono" style="font-size:0.78rem">${escapeHtml(formatLocalTimestamp(r.createdAt))}</td>
        <td>
          ${canCancel
            ? `<button class="btn btn-danger btn-sm" type="button" data-action="cancel" data-reg-id="${escapeHtml(r.registrationId)}" ${isPending ? 'disabled' : ''}>${isPending ? 'Đang hủy...' : 'Hủy'}</button>`
            : '<span class="activity-meta">—</span>'}
        </td>
      </tr>
    `;
  }).join('');
}

async function loadCoursesSnapshot() {
  const { data } = await apiFetch('/api/courses?page=1&pageSize=100');
  state.courses = data.items ?? [];
  for (const c of state.courses) {
    syncCourseVersion(c.id, c.capacityVersion);
  }
  renderCourses();
  renderKpis();
  await ensureCourseSubscriptions();
}

async function loadMyRegistrations() {
  const studentId = getStudentId();
  if (!UUID_REGEX.test(studentId)) {
    state.myRegistrations = [];
    renderMyRegistrations();
    renderCourses();
    renderKpis();
    return;
  }

  const { data } = await apiFetch(`/api/students/${encodeURIComponent(studentId)}/registrations?status=${state.regFilterStatus}`);
  state.myRegistrations = data.items ?? [];
  renderMyRegistrations();
  renderCourses();
  renderKpis();
}

async function refreshAllData() {
  try {
    await Promise.all([loadCoursesSnapshot(), loadMyRegistrations()]);
  } catch (err) {
    showBanner('error', `${err.message} (TraceId: ${err.traceId ?? 'N/A'})`);
    appendActivity(`Lỗi tải dữ liệu: ${err.message}`, `TraceId=${err.traceId ?? 'N/A'}`);
  }
}

async function handleRegister(courseId) {
  const studentId = getStudentId();
  if (!UUID_REGEX.test(studentId)) {
    showBanner('error', 'Student UUID không hợp lệ.');
    return;
  }

  const key = `reg:${courseId}`;
  if (state.pendingRequests.has(key)) return;
  state.pendingRequests.add(key);
  renderCourses();

  const idempotencyKey = createUuid();
  try {
    const { data, correlationId } = await apiFetch('/api/registrations', {
      method: 'POST',
      headers: {
        'Content-Type': 'application/json',
        'Idempotency-Key': idempotencyKey
      },
      body: JSON.stringify({ studentId, courseId })
    });

    const course = state.courses.find((c) => c.id === courseId);
    if (course && shouldApplyCourseUpdate(courseId, data.capacityVersion)) {
      course.remainingSeats = data.remainingSeats;
      course.registeredCount = course.capacity - data.remainingSeats;
      course.capacityVersion = data.capacityVersion;
    }

    showBanner('success', `Đăng ký thành công (${course?.courseCode ?? courseId}). Chỗ còn lại: ${data.remainingSeats}.`);
    appendActivity(`POST /api/registrations → ${data.status} (${course?.courseCode ?? courseId})`, `Corr=${correlationId}`);
    await loadMyRegistrations();
  } catch (err) {
    showBanner('error', `${err.message} (TraceId: ${err.traceId ?? 'N/A'})`);
    appendActivity(`Đăng ký thất bại: ${err.message}`, `TraceId=${err.traceId ?? 'N/A'}`);
  } finally {
    state.pendingRequests.delete(key);
    renderCourses();
    renderKpis();
  }
}

async function handleCancel(registrationId) {
  const key = `cancel:${registrationId}`;
  if (state.pendingRequests.has(key)) return;
  state.pendingRequests.add(key);
  renderMyRegistrations();

  try {
    const { data, correlationId } = await apiFetch(`/api/registrations/${encodeURIComponent(registrationId)}`, {
      method: 'DELETE'
    });

    showBanner('info', `Đã hủy đăng ký ${registrationId.slice(0, 8)}... Chỗ còn lại: ${data.remainingSeats}.`);
    appendActivity(`DELETE /api/registrations → ${data.status} (v${data.capacityVersion})`, `Corr=${correlationId}`);
    await Promise.all([loadCoursesSnapshot(), loadMyRegistrations()]);
  } catch (err) {
    showBanner('error', `${err.message} (TraceId: ${err.traceId ?? 'N/A'})`);
    appendActivity(`Hủy đăng ký thất bại: ${err.message}`, `TraceId=${err.traceId ?? 'N/A'}`);
  } finally {
    state.pendingRequests.delete(key);
    renderMyRegistrations();
    renderKpis();
  }
}

async function ensureCourseSubscriptions() {
  const conn = state.hubConnection;
  if (!conn || conn.state !== globalThis.signalR?.HubConnectionState?.Connected) {
    return;
  }

  for (const c of state.courses) {
    if (!state.subscribedCourses.has(c.id)) {
      try {
        await conn.invoke('SubscribeCourse', c.id);
        state.subscribedCourses.add(c.id);
      } catch (err) {
        appendActivity(`SubscribeCourse thất bại cho ${c.courseCode}: ${err.message}`, 'SignalR');
      }
    }
  }
}

function handleCourseUpdatedEvent(payload) {
  state.realtimeEventCount += 1;
  const applied = shouldApplyCourseUpdate(payload.courseId, payload.capacityVersion);
  const course = state.courses.find((c) => c.id === payload.courseId);

  if (!applied) {
    appendActivity(
      `Bỏ qua sự kiện cũ/trùng ${payload.eventType} cho ${course?.courseCode ?? payload.courseId}`,
      `v${payload.capacityVersion} <= current`
    );
    renderKpis();
    return;
  }

  if (course) {
    course.remainingSeats = payload.remainingSeats;
    course.registeredCount = Math.max(0, course.capacity - payload.remainingSeats);
    course.capacityVersion = payload.capacityVersion;
    state.flashedCourses.add(course.id);
    setTimeout(() => {
      state.flashedCourses.delete(course.id);
      renderCourses();
    }, 1150);
  }

  appendActivity(
    `Realtime ${payload.eventType}: ${course?.courseCode ?? payload.courseId} còn ${payload.remainingSeats} chỗ`,
    `v${payload.capacityVersion} @ ${formatLocalTimestamp(payload.occurredAt)}`
  );
  renderCourses();
  renderKpis();
}

async function startSignalR() {
  if (!globalThis.signalR) {
    setSignalRBadge('disconnected', 'SignalR: Thiếu thư viện client');
    return;
  }

  const connection = new globalThis.signalR.HubConnectionBuilder()
    .withUrl(state.config.signalRHubUrl)
    .withAutomaticReconnect([0, 1500, 3000, 5000, 10000])
    .configureLogging(globalThis.signalR.LogLevel.Warning)
    .build();

  state.hubConnection = connection;

  connection.on('courseUpdated', handleCourseUpdatedEvent);

  connection.onreconnecting(() => {
    setSignalRBadge('reconnecting', 'SignalR: Đang kết nối lại...');
    appendActivity('Mất kết nối SignalR — đang tự động kết nối lại...', 'SignalR');
  });

  connection.onreconnected(async () => {
    setSignalRBadge('connected', 'SignalR: Đã kết nối lại');
    state.subscribedCourses.clear();
    appendActivity('SignalR đã kết nối lại — đồng bộ snapshot REST & re-subscribe.', 'SignalR');
    await refreshAllData();
  });

  connection.onclose(() => {
    state.subscribedCourses.clear();
    setSignalRBadge('disconnected', 'SignalR: Đã ngắt kết nối');
  });

  const connectWithRetry = async () => {
    try {
      setSignalRBadge('reconnecting', 'SignalR: Đang kết nối...');
      await connection.start();
      setSignalRBadge('connected', 'SignalR: Đã kết nối realtime');
      appendActivity('Đã kết nối SignalR Hub thành công.', state.config.signalRHubUrl);
      await ensureCourseSubscriptions();
    } catch (err) {
      setSignalRBadge('disconnected', 'SignalR: Chờ Notification Service...');
      appendActivity(`Chưa kết nối được SignalR (${err.message}), thử lại sau 3s.`, 'SignalR');
      setTimeout(connectWithRetry, 3000);
    }
  };

  await connectWithRetry();
}

function bindEvents() {
  els.studentSelect.addEventListener('change', () => {
    const val = els.studentSelect.value;
    if (val !== 'custom') {
      els.studentIdInput.value = val;
      loadMyRegistrations().catch((err) => showBanner('error', err.message));
    } else {
      els.studentIdInput.focus();
    }
  });

  els.studentIdInput.addEventListener('change', () => {
    const val = getStudentId();
    els.studentSelect.value = SEED_STUDENTS.has(val) ? val : 'custom';
    loadMyRegistrations().catch((err) => showBanner('error', err.message));
  });

  els.btnRefresh.addEventListener('click', () => {
    hideBanner();
    refreshAllData();
  });

  els.courseFilter.addEventListener('input', () => {
    state.courseSearch = els.courseFilter.value;
    renderCourses();
  });

  els.coursesBody.addEventListener('click', (e) => {
    const btn = e.target.closest('button[data-action="register"]');
    if (!btn) return;
    handleRegister(btn.dataset.courseId);
  });

  els.myRegistrationsBody.addEventListener('click', (e) => {
    const btn = e.target.closest('button[data-action="cancel"]');
    if (!btn) return;
    handleCancel(btn.dataset.regId);
  });

  [els.tabActive, els.tabAll].forEach((tab) => {
    tab.addEventListener('click', () => {
      state.regFilterStatus = tab.dataset.status;
      els.tabActive.classList.toggle('active', state.regFilterStatus === 'active');
      els.tabAll.classList.toggle('active', state.regFilterStatus === 'all');
      loadMyRegistrations().catch((err) => showBanner('error', err.message));
    });
  });

  els.feedbackClose.addEventListener('click', hideBanner);
  els.btnClearLog.addEventListener('click', () => {
    els.activityLog.innerHTML = '';
  });
}

async function bootstrap() {
  if (typeof document === 'undefined' || !document.getElementById('courses-body')) {
    return;
  }

  cacheElements();
  bindEvents();

  try {
    state.config = await loadRuntimeConfig();
    els.endpointInfo.textContent = `API: ${state.config.registrationApiUrl}`;
    appendActivity('Đã nạp runtime config từ /config.json', state.config.signalRHubUrl);
  } catch (err) {
    showBanner('error', err.message);
    return;
  }

  await refreshAllData();
  await startSignalR();
}

bootstrap();
