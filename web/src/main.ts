import './style.css';
import './ui.css';
import { setupRetention } from './lib/retention.ts';
import { chartSlots, shortLabel } from './lib/chart.ts';
import { compareNames, compareBuckets } from './lib/comparison.ts';
import { displayNodes } from './lib/display.ts';
import { initializeTheme } from './lib/theme.ts';
import { createUiMotion } from './lib/motion.ts';
import { createDetailPopover } from './lib/detail-popover.ts';
import type { ComparisonRow } from './lib/comparison.ts';
import { bytes, exactBytes, formatBytes, percentage, rate } from './lib/format.ts';
import { exactProviderBytes, formatProviderBytes, exactProviderTotal, formatProviderTotal, providerUnits, providerUnitsText } from './lib/provider-format.ts';
import type { Unit } from './lib/format.ts';
import { dateInZone, dateRange, periodRange, shiftAnchor, timestamp } from './lib/ranges.ts';
import type { Bucket, Period, Range } from './lib/ranges.ts';
import type { CollectorStatus, CoreActionResult, CoreCapabilities, HistoryResult, ImportBatch, ImportPreview, NodeInfo, Settings, ProviderHistory, ProviderRevokePreview, TrafficDisplay } from './types.ts';

const el = <T extends HTMLElement = HTMLElement>(id: string): T => {
  const found = document.getElementById(id);
  if (!found) throw new Error(`页面组件缺失：${id}`);
  return found as T;
};
const put = (id: string, value: string): void => {
  const target = el(id);
  // Preserve the exact text/accessibility name; only the display unit is quieter.
  const amount = target.classList.contains('metric-value') ? /^(.*)( [MG]i?B)$/.exec(value) : null;
  if (amount) {
    const suffix = document.createElement('span'); suffix.className = 'metric-unit'; suffix.textContent = amount[2];
    target.replaceChildren(document.createTextNode(amount[1]), suffix);
  } else target.textContent = value;
};
const show = (id: string, visible: boolean): void => { el(id).hidden = !visible; };
const element = <K extends keyof HTMLElementTagNameMap>(tag: K, text = '', className = ''): HTMLElementTagNameMap[K] => {
  const node = document.createElement(tag); node.textContent = text; node.className = className; return node;
};
const fail = (message: string): void => { put('global-error', message); show('global-error', true); };
initializeTheme(el<HTMLSelectElement>('theme'));
const detailPopover = createDetailPopover(showExactValue);
const motion = createUiMotion();
el('theme').addEventListener('change', () => motion.cancel());
function discloseGroups(button: HTMLButtonElement, groups: string[], key: string, note?: string): void {
  button.classList.add('has-groups');
  button.removeAttribute('title');
  button.setAttribute('aria-label', `${button.textContent}，策略组：${groups.join('、')}`);
  detailPopover.connect(button, { key, groups, note });
}
class ApiError extends Error { constructor(message: string, public status: number) { super(message); } }
let expired = false;
let ready = false;
const writeControls = ['save-settings', 'export-button', 'preview-import', 'commit-import', 'seed-demo', 'check-core-capabilities', 'prepare-core-install', 'prepare-core-restore', 'prepare-core-sidecar', 'apply-core-sidecar', 'restore-core-sidecar', 'verify-core-runtime', 'refresh-note'];
for (const id of writeControls) el<HTMLButtonElement>(id).disabled = true;
let refreshController: AbortController | null = null;
let statusController: AbortController | null = null;
let statusRequest: Promise<CollectorStatus | undefined> | null = null;
let nodesController: AbortController | null = null;
let nodesContext = '';
let nodeCatalog: NodeInfo[] | null = null;
let refreshTimer: ReturnType<typeof setTimeout> | null = null;
let statusTimer: ReturnType<typeof setTimeout> | null = null;
let historyRetryCount = 0;
let initialHistoryPending = true;
let settings: Settings = { v2rayNPath: '', timeZoneId: 'UTC', demo: false };
let savingSettings = false;
let coreCapabilitiesRevision = 0;
let coreCapabilitiesController: AbortController | null = null;
let coreActionRevision = 0;
let coreActionController: AbortController | null = null;
let coreSidecarPlanId = '';
type CoreAction = 'install' | 'restore' | 'prepare-sidecar' | 'apply-sidecar' | 'restore-sidecar' | 'verify-runtime';
let period: Period = 'month';
let anchor = dateInZone(new Date(), 'UTC');
let range: Range;
let bucket: Bucket = 'day';
const pageUnits: Record<'overview' | 'probes', Unit> = { overview: 'GB', probes: 'MB' };
for (const view of ['overview', 'probes'] as const) {
  try {
    const saved = localStorage.getItem(`v2rayn-monitor-unit-${view}`);
    if (saved === 'GB' || saved === 'GiB' || saved === 'MB' || saved === 'MiB') pageUnits[view] = saved;
  } catch { /* Page units still work for this session when browser storage is unavailable. */ }
}
let unit: Unit = pageUnits.overview;
el<HTMLSelectElement>('unit').value = unit;
let nodeKey = '';
let page = 0;
const pageSize = 50;
let latestHistory: HistoryResult | null = null;
let latestProvider: ProviderHistory | null = null;
let statisticsSource = '';
let providerMetric: 'raw' | 'billed' = 'raw';
let comparison = false;
let latestComparison: { local: HistoryResult; provider: ProviderHistory } | null = null;
let comparisonNodePage = 0;
let comparisonNodeCount = 0;
let comparisonBucketPage = 0;
let comparisonBucketCount = 0;
let latestStatus: CollectorStatus | null = null;
let lastBatchList: ImportBatch[] = [];
let activeView = 'overview';
let probeBasis = 'probe_urltest_member';
let historyBasis = 'local_proxy';
const historyBasisLabels: Record<string, string> = {
  local_proxy: '代理流量（默认）', actual_member: '代理成员', business: '代理业务总量',
  excluded: '直连流量', unknown: '归属未知流量', legacy_proxy: '单 proxy 出站', routed_outbound: '路由出站历史'
};
let rankingMode: 'ranking' | 'share' = 'ranking';
const comparisonModes: Record<'nodes' | 'buckets', 'list' | 'share'> = { nodes: 'list', buckets: 'list' };
const probeView = (): boolean => activeView === 'probes';
const aggregateHistory = (): boolean => !probeView() && !statisticsSource && ['business', 'excluded', 'unknown'].includes(historyBasis);
const historyName = (name: string): string => aggregateHistory() && name === historyBasis ? historyBasisLabels[historyBasis]! : name;
let importRequest: { source: string; timeZoneId: string; csv: string } | null = null;
let importRevision = 0;
let importFile: File | null = null;
let importArchiveRequested = false;
let archiveFile: File | null = null;
let archiveRevision = 0;
let archiveBusy = false;
let providerBusy = false;
let trackingFeatures = { trackingAvailable: false, upgradeAvailable: false };
let revokeRequest: ProviderRevokePreview | null = null;
let revokeRevision = 0;
let revokeController: AbortController | null = null;
let batchesRevision = 0;
let trendDataContext = '';

function expireSession(): void {
  expired = true; pauseRefresh(); retention.expire();
  show('session-alert', true); put('refresh-note', '会话已失效');
  for (const id of writeControls) el<HTMLButtonElement>(id).disabled = true;
  invalidateCoreCapabilities('本机会话已失效，请从托盘重新打开页面。');
  invalidateCoreAction('本机会话已失效，请从托盘重新打开页面，并核对 Host 操作结果。');
  invalidateImport();
  put('revoke-result', '会话已失效，旧撤销预览已清除，请从托盘重新打开页面。');
  updateProviderControls();
}
async function api<T>(path: string, options: RequestInit = {}, timeoutMs = 12000): Promise<T> {
  if (expired) throw new ApiError('请从托盘重新打开页面。', 401);
  const signal = options.signal ? AbortSignal.any([options.signal, AbortSignal.timeout(timeoutMs)]) : AbortSignal.timeout(timeoutMs);
  const response = await fetch(path, { ...options, signal, credentials: 'same-origin', cache: 'no-store', headers: { 'x-monitor-request': '1', ...(options.body ? { 'Content-Type': 'application/json' } : {}), ...options.headers } });
  if (response.status === 401 || response.status === 403) { expireSession(); throw new ApiError('本机会话已失效，请从托盘重新打开页面。', response.status); }
  if (!response.ok) {
    const text = await response.text(); let message = `请求失败（${response.status}）`;
    try { const body = JSON.parse(text) as { message?: string; error?: string }; message = body.message || body.error || message; } catch { /* Never render untrusted HTML error pages. */ }
    throw new ApiError(message, response.status);
  }
  if (response.status === 204) return undefined as T;
  return response.json() as Promise<T>;
}
const retention = setupRetention(api);
const post = <T>(path: string, body: unknown): Promise<T> => api<T>(path, { method: 'POST', body: JSON.stringify(body) });
const errorText = (error: unknown): string => error instanceof Error ? error.message : '操作失败，请检查本机采集器。';
function coreDirectoryChanged(): boolean {
  return el<HTMLInputElement>('v2rayn-path').value.trim() !== settings.v2rayNPath.trim();
}
function updateCoreControls(): void {
  const actionBusy = coreActionController !== null;
  const disabled = !ready || expired || savingSettings || coreCapabilitiesController !== null || actionBusy || coreDirectoryChanged();
  for (const id of ['check-core-capabilities', 'prepare-core-install', 'prepare-core-restore', 'verify-core-runtime'])
    el<HTMLButtonElement>(id).disabled = disabled;
  const sidecarDisabled = disabled || el<HTMLSelectElement>('core-action-component').value !== 'sing-box-statistics';
  el<HTMLButtonElement>('prepare-core-sidecar').disabled = sidecarDisabled;
  el<HTMLButtonElement>('apply-core-sidecar').disabled = sidecarDisabled || !coreSidecarPlanId;
  el<HTMLButtonElement>('restore-core-sidecar').disabled = sidecarDisabled;
  for (const id of ['core-action-component', 'core-restore-operation', 'v2rayn-path', 'time-zone'])
    el<HTMLInputElement | HTMLSelectElement>(id).disabled = expired || actionBusy;
  el<HTMLButtonElement>('save-settings').disabled = !ready || expired || savingSettings || actionBusy;
}
function invalidateCoreAction(message = '尚未发起安装或恢复。', clearExtensions = true): void {
  coreActionRevision++;
  coreActionController?.abort(); coreActionController = null;
  el('core-actions').setAttribute('aria-busy', 'false');
  put('core-action-record', ''); show('core-action-record', false);
  formResult('core-action-result', message);
  if (clearExtensions) {
    clearCoreExtensions();
    el<HTMLInputElement>('core-restore-operation').value = '';
  }
  updateCoreControls();
}
function clearCoreRuntime(): void {
  formResult('core-runtime-result', '尚未核验运行核心。');
  put('core-runtime-details', ''); show('core-runtime-details', false);
}
function clearCoreExtensions(): void {
  coreSidecarPlanId = '';
  formResult('core-sidecar-result', '尚未准备统计配置。');
  for (const id of ['core-sidecar-details', 'core-sidecar-record']) { put(id, ''); show(id, false); }
  clearCoreRuntime();
}
function coreActionMessage(state: string): { message: string; isError: boolean } {
  const labels: Record<string, string> = {
    AssetUnavailable: '独立组件尚未发布，未下载或安装。',
    ExistingFileMatched: '现有文件摘要一致，无需替换；运行核心与统计接口仍待核实。',
    AlreadyMatched: '现有文件摘要一致，无需替换；运行核心与统计接口仍待核实。',
    SidecarPrepared: '统计配置已准备。请自行停止目标核心，再打开写入确认；尚未修改统计配置。',
    SidecarAlreadyMatched: '现有统计配置与准备结果一致。未改文件；运行核心与统计接口仍需另行核验。',
    SidecarInstalledPendingReload: '统计配置已写入，等待你手动重载 v2rayN；运行核心与统计接口仍需另行核验。',
    SidecarRestored: '本次操作的统计配置已恢复，等待你手动重载 v2rayN。账本未改动。',
    Unavailable: '当前环境未提供配套核心操作能力，未执行安装或恢复。',
    UnsafePath: '目标路径未通过安全核验，未继续执行。',
    InvalidCandidate: '候选组件未通过核验，未继续执行。',
    UnsupportedExisting: '现有文件不受支持，未继续执行。',
    Ready: '准备信息已生成，尚未完成文件操作。请查看 Host 原生确认窗口。',
    CoreRunning: '目标核心仍在运行，未执行文件操作。请自行安排停止窗口，此处不会停止核心。',
    InstalledPendingReload: '核心文件已替换，等待你手动重载 v2rayN；运行核心与统计接口仍待核实。',
    Restored: '本次操作的核心文件已恢复，请手动重载 v2rayN。账本未改动。',
    AlreadyRestored: '本次操作已恢复，无需重复恢复。',
    FailedRestored: '操作失败，原核心文件已恢复。请保留操作 ID 与备份信息。',
    PlanChanged: '目标或准备条件已变化，未继续执行。请重新检查后再明确发起。',
    UnknownTarget: '目标身份尚未核实，未继续执行。',
    UnsupportedTarget: '当前目标不受支持，未继续执行。',
    Cancelled: '操作已取消。请保留已返回的操作记录。',
    TimedOut: '准备或确认已超时。请核对 Host 操作结果后再继续，不会自动重试。',
    DownloadFailed: '组件下载失败，未获得可安装文件。',
    InvalidArchive: '组件归档校验失败，未继续执行。',
    PermissionDenied: '权限不足，未自动提权。请检查 Host 操作记录。',
    FileBusy: '目标文件或其他操作正在占用，未继续执行。',
    StorageFailed: '文件操作失败。请核对操作 ID、备份及 Host 提示。',
    RecoveryRequired: '需要恢复处理。请保留操作 ID 与备份目录，核实后按此操作 ID 准备恢复。',
    InvalidRequest: '请求无效，未执行操作。',
    ConfirmationRequired: '尚需 Host 原生窗口确认，未完成文件操作。'
  };
  const errorStates = ['FailedRestored', 'TimedOut', 'DownloadFailed', 'InvalidArchive', 'PermissionDenied', 'FileBusy', 'StorageFailed', 'RecoveryRequired', 'InvalidRequest', 'UnsafePath', 'InvalidCandidate', 'UnsupportedExisting'];
  return { message: labels[state] ?? '返回状态未知。请核对 Host 操作记录，勿据此认为安装或恢复完成。',
    isError: errorStates.includes(state) || !labels[state] };
}
function renderCoreAction(result: CoreActionResult): void {
  const { message, isError } = coreActionMessage(result.state);
  formResult('core-action-result', message, isError);
  const record = [result.operationId ? `操作 ID：${result.operationId}` : '', result.backupDirectory ? `备份目录：${result.backupDirectory}` : '', result.details ?? ''].filter(Boolean).join('\n');
  put('core-action-record', record); show('core-action-record', !!record);
}
function renderCoreSidecar(result: CoreActionResult): void {
  const keepPlan = ['SidecarPrepared', 'SidecarAlreadyMatched', 'CoreRunning', 'Cancelled', 'FileBusy', 'PortUnavailable'].includes(result.state);
  coreSidecarPlanId = keepPlan && result.planId && /^[0-9a-f]{32}$/i.test(result.planId) && !/^0{32}$/.test(result.planId)
    ? result.planId.toLowerCase() : '';
  const { message, isError } = coreActionMessage(result.state);
  formResult('core-sidecar-result', message, isError);
  put('core-sidecar-details', result.details ?? ''); show('core-sidecar-details', !!result.details);
  const record = [result.operationId ? `操作 ID：${result.operationId}` : '', result.backupDirectory ? `备份目录：${result.backupDirectory}` : ''].filter(Boolean).join('\n');
  put('core-sidecar-record', record); show('core-sidecar-record', !!record);
}
function renderCoreRuntime(result: CoreActionResult): void {
  const runtime = result.runtime;
  if (result.state !== 'RuntimeChecked' || !runtime) {
    const { message, isError } = coreActionMessage(result.state);
    formResult('core-runtime-result', result.state === 'RuntimeChecked' ? '未取得完整运行核验结果。' : message, isError || !runtime);
    return;
  }
  const verified = runtime.state === 'verified' && runtime.fileIdentityVerified && runtime.statisticsAvailable;
  const states: Record<string, string> = {
    different_core: '运行的是另一种核心，所选配套核心未通过本次核验。',
    unverified_core: '运行文件身份尚未核实，不能确认所选配套核心。',
    core_not_running: '目标核心未运行，请手动重载后重新核验。',
    ambiguous_instance: '运行实例归属不明确，未通过本次核验。',
    statistics_unavailable: '普通统计接口暂不可用，未通过本次核验。'
  };
  formResult('core-runtime-result', verified ? '当前所选配套核心与普通统计接口已核实。'
    : states[runtime.state] ?? '当前运行状态未通过完整核验，请核对核心与统计接口。', !verified);
  const probes: Record<string, string> = { available: '计数可用', partial: '部分计数可用', unavailable: '计数不可用', unsupported: '当前核心不支持', disabled: '未启用', waiting: '等待采样' };
  const members = runtime.statisticsAvailable && Number.isSafeInteger(runtime.memberCount) && runtime.memberCount >= 0 ? String(runtime.memberCount) : '未知';
  put('core-runtime-details', `运行核心：${runtime.coreName ?? '未知'}\n运行文件身份：${runtime.fileIdentityVerified ? '已核实' : '未核实'}\n普通统计接口：${runtime.statisticsAvailable ? '可读（reset=false）' : '不可用'} · 成员数：${members}\n独立探测：${probes[runtime.probeState] ?? '状态未知'}\n核验时间：${timestamp(runtime.checkedAt, settings.timeZoneId)}`);
  show('core-runtime-details', true);
}
async function prepareCoreAction(action: CoreAction): Promise<void> {
  if (!ready || expired || savingSettings || coreCapabilitiesController || coreActionController || coreDirectoryChanged()) return;
  const componentId = el<HTMLSelectElement>('core-action-component').value;
  if (!['sing-box-statistics', 'xray-probes'].includes(componentId)) {
    formResult('core-action-result', '请选择支持的配套组件。', true); return;
  }
  const sidecar = action.endsWith('-sidecar'), runtime = action === 'verify-runtime';
  const resultId = runtime ? 'core-runtime-result' : sidecar ? 'core-sidecar-result' : 'core-action-result';
  if (sidecar && componentId !== 'sing-box-statistics') return;
  const needsPlan = action === 'apply-sidecar';
  if (needsPlan && !coreSidecarPlanId) { formResult(resultId, '请先在目标核心运行时准备统计配置。', true); return; }
  const enteredOperationId = el<HTMLInputElement>('core-restore-operation').value.trim();
  const operationId = enteredOperationId.replaceAll('-', '').toLowerCase();
  const validOperationId = /^[0-9a-f]{32}$/i.test(enteredOperationId) ||
    /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i.test(enteredOperationId);
  const restore = action === 'restore' || action === 'restore-sidecar';
  if (restore && (!validOperationId || /^0{32}$/.test(operationId))) {
    formResult(resultId, '请输入有效的恢复操作 ID（GUID），不能填写路径。', true); return;
  }
  if (!runtime) invalidateCoreCapabilities('配套核心操作已开始，请在结束后重新只读检查。');
  if (!sidecar && !runtime) clearCoreExtensions();
  else clearCoreRuntime();
  const planId = coreSidecarPlanId;
  if (action === 'prepare-sidecar') coreSidecarPlanId = '';
  const revision = ++coreActionRevision, controller = new AbortController();
  coreActionController = controller; updateCoreControls();
  el('core-actions').setAttribute('aria-busy', 'true');
  if (!runtime) {
    const recordId = sidecar ? 'core-sidecar-record' : 'core-action-record';
    put(recordId, ''); show(recordId, false);
  }
  const pending = runtime ? '正在只读核验当前进程与普通统计接口，不写账本…'
    : action === 'prepare-sidecar' ? '正在准备统计配置，请保持目标核心运行以核实真实基线…'
    : sidecar ? '正在准备统计配置操作…请自行停止目标核心，并在 Host 原生窗口核对目标、备份及连接风险。此处不会停止核心。'
    : `正在准备${action === 'install' ? '安装' : '恢复'}…满足条件后，Host 将打开原生确认窗口，请核对目标、备份及连接风险。此处不会自动停止核心。`;
  formResult(resultId, pending);
  try {
    const result = await api<CoreActionResult>('/api/core-actions', {
      method: 'POST', body: JSON.stringify({ action, componentId, ...(restore ? { operationId } : {}), ...(needsPlan ? { planId } : {}) }), signal: controller.signal
    }, 390000);
    if (revision !== coreActionRevision || expired || coreDirectoryChanged()) return;
    if (runtime) renderCoreRuntime(result); else if (sidecar) renderCoreSidecar(result); else renderCoreAction(result);
  } catch (error) {
    if (revision === coreActionRevision && !expired) {
      if (sidecar) coreSidecarPlanId = '';
      formResult(resultId, `未能取得最终结果。${errorText(error)} 请核对 Host 原生窗口和操作记录后再继续，不会自动重试。`, true);
    }
  } finally {
    if (coreActionController === controller) {
      coreActionController = null; el('core-actions').setAttribute('aria-busy', 'false'); updateCoreControls();
    }
  }
}
function invalidateCoreCapabilities(message?: string): void {
  coreCapabilitiesRevision++;
  coreCapabilitiesController?.abort(); coreCapabilitiesController = null;
  el('core-capabilities-panel').setAttribute('aria-busy', 'false');
  show('core-capabilities-details', false);
  for (const id of ['core-target', 'core-components', 'core-ledger', 'core-collector', 'core-probe']) el(id).replaceChildren();
  formResult('core-capabilities-result', message ?? (coreDirectoryChanged()
    ? '目录已修改，请先保存设置再检查。' : '尚未检查。点击后读取文件摘要及当前状态。'));
  updateCoreControls();
}
function renderCoreCapabilities(result: CoreCapabilities): void {
  const targets: Record<string, string> = {
    identified: '已识别支持的目标目录', not_selected: '未选择数据根目录', unknown_target: '目录身份尚未核实',
    unsupported_target: '当前目标不受支持', unavailable: '暂时无法核实目标', demo: '合成演示模式：不检查本机核心文件'
  };
  const files: Record<string, string> = {
    identity_matched: '文件摘要一致', missing: '文件缺失', digest_mismatch: '文件摘要不符',
    size_mismatch: '文件大小不符', unreadable: '文件不可读', not_checked: '未检查'
  };
  put('core-target', targets[result.targetState] ?? '目标状态未知');
  el('core-components').replaceChildren(...result.components.map(component => {
    const item = element('li');
    item.append(element('strong', `${component.name} · ${component.version}`),
      element('p', `文件：${files[component.fileState] ?? '文件状态未知'} · 下载：${component.downloadState === 'asset_unavailable' ? '独立组件尚未发布' : component.downloadState === 'available' ? '固定兼容版本可下载' : '状态未知'} · 许可：${component.license}`, 'muted'));
    if (component.id === 'xray-probes')
      item.append(element('p', '仅用于可选的独立探测计量；文件不匹配不影响原生 Xray 普通统计，无需为普通统计替换核心。', 'muted'));
    return item;
  }));
  const modes: Record<string, string> = { '': '默认入口', default: '默认入口', '--scope-ledger': '--scope-ledger', '--probe-ledger': '--probe-ledger' };
  put('core-ledger', `账本模式：${[1, 2, 3].includes(result.ledgerVersion) ? `v${result.ledgerVersion}` : '版本未知'} · 启动模式：${modes[result.startupMode] ?? '未知'}`);
  const collectors: Record<string, string> = {
    collecting: '正在采集', connected: '正在采集', running: '正在采集', ready: '已连接', baseline: '正在采样',
    reset: '正在采样', duplicate: '等待新采样', stale: '等待新采样', partial: '部分采集',
    collector_stopped: '采集已停止', disconnected: '等待连接', waiting: '等待采样', unconfigured: '等待设置目录',
    setup: '等待设置目录', needs_directory: '等待设置目录', core_not_running: '等待核心运行',
    unsupported: '当前模式不支持', error: '采集暂不可用', unavailable: '暂时无法读取', demo: '合成演示模式'
  };
  const bases: Record<string, string> = { ...historyBasisLabels, routed_proxy: '路由匹配 proxy', xray_outbound_proxy: 'Xray proxy 出站', xray_outbound_members: 'Xray 代理出站成员' };
  put('core-collector', `采集状态快照：${collectors[result.collectorState] ?? '状态未知'} · 口径：${bases[result.collectionBasis] ?? '未知'} · 最近采样：${result.lastSample ? timestamp(result.lastSample, settings.timeZoneId) : '尚无有效采样'}`);
  const probes: Record<string, string> = { disabled: '探测历史未启用', waiting: '等待探测采样', unavailable: '探测计数暂不可用', unsupported: '当前核心未支持探测计量', partial: '探测部分采集', available: '探测计数可用', demo: '合成演示模式' };
  put('core-probe', `独立探测：${probes[result.probeState] ?? '状态未知'}`);
  show('core-capabilities-details', true);
}
async function checkCoreCapabilities(): Promise<void> {
  if (!ready || expired || savingSettings || coreCapabilitiesController || coreActionController || coreDirectoryChanged()) return;
  const revision = coreCapabilitiesRevision, controller = new AbortController();
  coreCapabilitiesController = controller; updateCoreControls();
  el('core-capabilities-panel').setAttribute('aria-busy', 'true');
  show('core-capabilities-details', false);
  formResult('core-capabilities-result', '正在只读检查配套核心…');
  try {
    const result = await api<CoreCapabilities>('/api/core-capabilities', { signal: controller.signal }, 35000);
    if (revision !== coreCapabilitiesRevision || expired || coreDirectoryChanged()) return;
    renderCoreCapabilities(result);
    formResult('core-capabilities-result', result.targetState === 'identified'
      ? '已读取本次文件身份与状态快照。' : '已读取状态；未核实配套核心文件身份。');
  } catch (error) {
    if (revision === coreCapabilitiesRevision && !expired)
      formResult('core-capabilities-result', `检查失败。${errorText(error)} 可点击「检查配套核心」重试。`, true);
  } finally {
    if (coreCapabilitiesController === controller) {
      coreCapabilitiesController = null;
      el('core-capabilities-panel').setAttribute('aria-busy', 'false');
      updateCoreControls();
    }
  }
}
function updateHistoryBasisControl(): void {
  const available = latestStatus?.historyBases ?? ['local_proxy'];
  const bases = Object.keys(historyBasisLabels).filter(basis => available.includes(basis));
  const select = el<HTMLSelectElement>('history-basis');
  if (Array.from(select.options, option => option.value).join(',') !== bases.join(','))
    select.replaceChildren(...bases.map(basis => { const option = element('option', historyBasisLabels[basis]!); option.value = basis; return option; }));
  select.value = historyBasis;
  show('history-basis-control', activeView === 'overview' && !statisticsSource && bases.length > 1);
}
function query(localComparison = false, nonZeroRecords = false): string {
  const params = new URLSearchParams({ start: range.start, end: range.end, timeZoneId: settings.timeZoneId, bucket, page: String(page), pageSize: String(pageSize) });
  if (nodeKey) params.set(localComparison ? 'nodeName' : 'nodeKey', nodeKey);
  if (statisticsSource && !localComparison) params.set('source', statisticsSource);
  if (nonZeroRecords) params.set('nonZeroRecords', 'true');
  if (probeView()) params.set('basis', probeBasis);
  else if (!statisticsSource && !localComparison && historyBasis !== 'local_proxy') params.set('basis', historyBasis);
  return params.toString();
}
function updateRange(): void {
  range = period === 'custom' ? dateRange(el<HTMLInputElement>('custom-from').value, el<HTMLInputElement>('custom-through').value, settings.timeZoneId) : periodRange(period, anchor, settings.timeZoneId);
  put('range-label', period === 'month' ? `${range.from.slice(0, 4)} 年 ${Number(range.from.slice(5, 7))} 月` : period === 'year' ? `${range.from.slice(0, 4)} 年` : range.from === range.through ? range.from : `${range.from} – ${range.through}`);
  if (period !== 'custom') { el<HTMLInputElement>('custom-from').value = range.from; el<HTMLInputElement>('custom-through').value = range.through; }
  put('timezone-note', `统计时区：${settings.timeZoneId} · 周一开始`);
  for (const button of document.querySelectorAll<HTMLButtonElement>('[data-period]')) {
    const chosen = button.dataset.period === period; button.classList.toggle('selected', chosen); button.setAttribute('aria-pressed', String(chosen));
  }
  show('custom-range', period === 'custom');
  el<HTMLButtonElement>('previous-period').disabled = period === 'custom'; el<HTMLButtonElement>('next-period').disabled = period === 'custom';
}
function selectRange(): void {
  try { updateRange(); page = 0; void refresh(true); } catch (error) { fail(errorText(error)); }
}
function selectPeriod(next: Period): void {
  period = next;
  if (next !== 'custom') {
    bucket = next === 'day' ? 'hour' : next === 'year' ? 'month' : 'day';
    el<HTMLSelectElement>('bucket').value = bucket;
  }
  selectRange();
}
function renderStatus(status: CollectorStatus): void {
  put('retention-note', status.historyRemovedThrough ? `已清理至 ${status.historyRemovedThrough}（含）。更早的本机数据可能不完整，空白不代表零流量。` : '');
  show('retention-note', !!status.historyRemovedThrough && (!statisticsSource || comparison));
  latestStatus = status;
  updateHistoryBasisControl();
  const states: Record<string, string> = { collecting: '正在采集', connected: '正在采集', running: '正在采集', ready: '已连接', baseline: '正在采样', reset: '正在采样', duplicate: '等待新采样', stale: '等待新采样', collector_stopped: '采集已停止', disconnected: '等待连接', waiting: '等待采样', unconfigured: '等待设置目录', unsupported: '当前模式不支持', error: '采集暂不可用', demo: '合成演示模式', needs_setup: '需要设置', needs_statistics: '需要开启统计', setup: '等待设置目录', needs_directory: '等待设置目录', unsupported_platform: '系统暂不支持', unsupported_configuration: '配置暂不支持', unsupported_connection: '连接字段暂不支持', unsupported_core: '内核暂不支持', unsupported_mode: '模式暂不支持', statistics_disabled: '需要开启统计', statistics_unavailable: '统计接口不可用', interface_unavailable: '统计接口不可用', invalid_metrics: '统计响应无效', missing_counters: '统计计数缺失', unavailable: '暂时无法读取', core_not_running: '等待内核运行', ambiguous_instance: '实例归属不明确', unsupported_version: '版本尚未核实', waiting_for_core: '等待内核加载', snapshot_changed: '正在切换配置', missing_database: '缺少配置数据库', unknown_node: '节点归属未知', ambiguous_node: '节点归属不明确', mapping_changed: '等待节点配置同步' };
  const key = status.state.toLowerCase();
  const active = ['collecting', 'connected', 'running', 'ready', 'baseline', 'reset'].includes(key);
  const scope = status.scope;
  const partial = key === 'partial' || (active && !!scope?.isPartial);
  const state = partial ? '部分采集' : states[key] || status.state;
  const description = scope?.description?.trim();
  const details = [...new Set([status.message?.trim(), description].filter(Boolean))].join(' ') || '等待有效采样。';
  const fullMessage = active && description ? description : details;
  let message = fullMessage;
  if (active && !partial) {
    const scopes: Record<string, string> = {
      routed_proxy: '仅统计路由匹配 proxy 的流量',
      xray_outbound_proxy: '仅统计 Xray proxy 出站流量',
      xray_outbound_members: ['Xray', scope?.collectedOutbounds == null ? '独立代理出站' : `${scope.collectedOutbounds} 个代理出站`,
        scope?.collectedGroups ? `${scope.collectedGroups} 个策略组` : '', '不含直连和阻断'].filter(Boolean).join(' · ')
    };
    message = (scope && scopes[scope.basis]) ||
      (status.collectionBasis === 'actual_member' ? '按独立代理成员统计 · 不叠加汇总和直连' : '') ||
      (['baseline', 'reset'].includes(key) ? '正在读取累计流量，连续采样后显示速率。' : fullMessage);
  }
  put('collector-state', state);
  put('collector-message', message);
  document.querySelector('.collector-strip')?.classList.toggle('is-partial', partial);
  put('current-node', status.currentNode || '未确定'); el('current-node').title = status.currentNode || '未确定';
  put('live-upload', `↑ ${rate(status.uploadPerSecond, unit)}`); put('live-download', `↓ ${rate(status.downloadPerSecond, unit)}`);
  put('settings-collector-status', `${state}。${fullMessage} 最近采样：${status.lastSample ? timestamp(status.lastSample, settings.timeZoneId) : '尚无有效采样'}`);
  el('status-dot').className = `status-dot ${partial ? 'partial' : ['collecting', 'connected', 'running', 'ready', 'demo'].includes(key) ? 'connected' : ['error', 'unsupported'].includes(key) ? 'error' : ''}`;
  show('demo-notice', status.demo); show('demo-controls', status.demo);
  const probeStates: Record<string, string> = { disabled: '探测历史未启用', waiting: '等待探测采样', unavailable: '探测计数暂不可用', unsupported: '当前核心未支持探测计量', partial: '探测部分采集', available: '探测计数可用' };
  put('probe-state', probeStates[status.probes?.state ?? 'disabled'] ?? '探测状态未知');
  put('probe-message', status.probes?.message ?? '此实例未提供探测能力信息；探测量保持未知。');
}
function renderNodes(nodes: NodeInfo[]): void {
  const select = el<HTMLSelectElement>('node-filter');
  const existing = Array.from(select.options).map(o => [o.value, o.textContent]);
  const next = [['', aggregateHistory() ? '全部范围' : '全部节点'], ...nodes.map(n => [n.key, historyName(n.name)])];
  if (JSON.stringify(existing) === JSON.stringify(next)) return;
  select.replaceChildren(...next.map(([value, name]) => { const option = element('option', name); option.value = value; return option; }));
  if (nodeKey && !nodes.some(n => n.key === nodeKey)) { const option = element('option', '已删除 / 历史节点'); option.value = nodeKey; select.append(option); }
  select.value = nodeKey;
}
function trendContext(): string {
  return JSON.stringify([activeView, statisticsSource, comparison, period, bucket, range?.start, range?.end,
    settings.timeZoneId, nodeKey, historyBasis, probeBasis]);
}
function trendColumn(label: string, recorded: boolean, className = 'chart-column'): HTMLDivElement | HTMLButtonElement {
  const next = period === 'year' && bucket === 'month' && /^\d{4}-(0[1-9]|1[0-2])$/.test(label) ? 'month'
    : period === 'month' && bucket === 'day' && /^\d{4}-\d{2}-\d{2}$/.test(label) ? 'day' : null;
  const target = next === 'month' ? `${label}-01` : label;
  if (!recorded || !next) return element('div', '', className);
  try { dateRange(target, target, settings.timeZoneId); } catch { return element('div', '', className); }
  if (target < range.from || target > range.through) return element('div', '', className);
  const context = trendDataContext, button = element('button', '', `${className} chart-drilldown`);
  button.type = 'button'; button.dataset.bucketLabel = label;
  button.setAttribute('aria-label', `查看 ${label} 的${next === 'month' ? '月度' : '当日'}流量`);
  button.addEventListener('click', () => {
    if (expired || !ready || refreshController || context !== trendContext() || context !== trendDataContext) return;
    anchor = target; page = 0; comparisonNodePage = 0; comparisonBucketPage = 0;
    selectPeriod(next);
    document.querySelector<HTMLButtonElement>(`[data-period="${next}"]`)?.focus({ preventScroll: true });
  });
  return button;
}
function renderChart(history: HistoryPointInput, provider = false): void {
  const display = (value: string | bigint): string => provider ? formatProviderTotal(providerUnitsText(BigInt(value)), unit) : formatBytes(value, unit);
  const exact = (value: string | bigint): string => provider ? exactProviderTotal(providerUnitsText(BigInt(value))) : exactBytes(value);
  const chart = el('chart'); chart.replaceChildren();
  chart.classList.toggle('empty', !history.series.length);
  if (!history.series.length) { chart.append(element('p', provider ? '所选日期没有已导入记录。\n请调整范围或导入服务商 CSV。' : '所选范围没有可分时的记录。\n请调整日期或节点；缺失记录不等于零流量。')); chart.setAttribute('aria-label', '此区间没有可分时记录，缺失不代表零流量'); put('chart-scale', ''); return; }
  const max = history.series.reduce((result, p) => { const total = bytes(p.upload) + bytes(p.download); return total > result ? total : result; }, 0n);
  chart.setAttribute('aria-label', `流量趋势，共 ${history.series.length} 个有记录的时间桶；空白时间不代表零流量。`);
  const slots = chartSlots(history.series, range, bucket, settings.timeZoneId);
  if (!slots) { chart.classList.add('empty'); chart.append(element('p', '此范围的时间桶过多，请切换为按日、周或月查看。\n上方合计与下方明细仍包含完整查询结果。')); put('chart-scale', ''); return; }
  const labelEvery = Math.max(1, Math.ceil(slots.length / Math.max(2, Math.floor((chart.clientWidth || 600) / 65))));
  slots.forEach(({ label: key, point }, index) => {
    const total = point ? bytes(point.upload) + bytes(point.download) : 0n;
    const column = trendColumn(key, !!point);
    const label = shortLabel(key, bucket);
    column.title = point ? provider ? `${key}\n${providerMetric === 'raw' ? '服务商原始量' : '服务商计费量'} ${display(total)}（${exact(total)}）` : `${key}\n下载 ${display(point.download)}（${exact(point.download)}）\n上传 ${display(point.upload)}（${exact(point.upload)}）` : `${key}\n无记录，不能视为零流量`;
    const recovered = bytes(point?.recoveredUpload ?? '0') + bytes(point?.recoveredDownload ?? '0');
    if (recovered > 0n) column.title += `\n其中恢复量 ${exactBytes(recovered)}，更细时间分布未知`;
    const stack = element('span', '', 'chart-stack');
    if (!point) stack.append(element('span', '', 'chart-missing'));
    else if (total === 0n) stack.append(element('span', '', 'chart-zero'));
    else { const download = element('span', '', `bar-part ${provider ? 'bar-provider' : 'bar-download'}`); download.style.height = `${percentage(bytes(point.download), max)}%`; const upload = element('span', '', 'bar-part bar-upload'); upload.style.height = `${percentage(bytes(point.upload), max)}%`; stack.append(download, upload); }
    column.append(stack);
    if (index === 0 || index === slots.length - 1 || (index % labelEvery === 0 && slots.length - 1 - index >= labelEvery / 2))
      column.append(element('span', label, 'chart-label'));
    chart.append(column);
  });
  put('chart-scale', `最高 ${display(max)}`);
}
type HistoryPointInput = Pick<HistoryResult, 'series'>;
function recordTrafficCell(value: string, provider = false): HTMLTableCellElement {
  const cell = element('td', '', `numeric traffic-cell${(provider ? providerUnits(value) : bytes(value)) === 0n ? ' zero' : ''}`);
  cell.title = provider ? exactProviderTotal(value) : exactBytes(value);
  const amount = element('button', provider ? formatProviderTotal(value, unit) : formatBytes(value, unit), 'traffic-amount');
  amount.type = 'button'; amount.title = cell.title;
  amount.addEventListener('click', () => showExactValue(cell.title));
  cell.append(amount);
  return cell;
}
const shareColors = ['#087f79', '#477da5', '#a27038', '#785a9c', '#b15369', '#557a39', '#4d8291', '#717b87'];
type ShareItem = { name: string; total: bigint; colorIndex?: number };
function renderDonut(target: HTMLElement, sorted: ShareItem[], total: bigint, display: (value: bigint) => string,
  precise: (value: bigint) => string, description: string): void {
  const chart = element('div', '', 'share-chart');
  const tooltip = element('span', '', 'share-tooltip');
  tooltip.hidden = true; tooltip.setAttribute('role', 'tooltip');
  const svg = document.createElementNS('http://www.w3.org/2000/svg', 'svg');
  svg.setAttribute('viewBox', '0 0 120 120');
  svg.setAttribute('role', 'img');
  svg.setAttribute('aria-label', description);
  let cumulative = 0n, previous = 0;
  sorted.forEach((node, index) => {
    cumulative += node.total;
    const end = percentage(cumulative, total), length = end - previous;
    if (length > 0) {
      const circle = document.createElementNS(svg.namespaceURI, 'circle');
      for (const [name, value] of Object.entries({ cx: '60', cy: '60', r: '44', fill: 'none', stroke: shareColors[(node.colorIndex ?? index) % shareColors.length],
        'stroke-width': '16', pathLength: '100', 'stroke-dasharray': `${length} ${100 - length}`,
        'stroke-dashoffset': String(-previous), transform: 'rotate(-90 60 60)' })) circle.setAttribute(name, value);
      circle.setAttribute('tabindex', '0');
      circle.setAttribute('aria-label', `${node.name || '未归属'} · ${precise(node.total)}`);
      const reveal = (): void => { tooltip.textContent = display(node.total); tooltip.hidden = false; };
      const hide = (): void => { tooltip.hidden = true; };
      circle.addEventListener('pointerenter', reveal); circle.addEventListener('pointerleave', hide);
      circle.addEventListener('focus', reveal); circle.addEventListener('blur', hide);
      svg.append(circle);
    }
    previous = end;
  });
  chart.append(svg, tooltip);
  target.append(chart);
}
type RankingItem = { key: string; name: string; total: bigint; upload?: bigint; download?: bigint; recovered?: bigint; groups?: string[] };
function renderRanking(items: RankingItem[], provider = false): void {
  const ranking = el('ranking'); detailPopover.beforeReplace(ranking); ranking.replaceChildren();
  const metric = (item: RankingItem): bigint => item.total;
  const total = items.reduce((sum, item) => sum + metric(item), 0n);
  const sorted = [...items].sort((a, b) => {
    const x = metric(a), y = metric(b);
    return x > y ? -1 : x < y ? 1 : a.name.localeCompare(b.name);
  });
  const aggregate = (probeView() && probeBasis !== 'probe_urltest_member') || aggregateHistory();
  const share = rankingMode === 'share' && !aggregate;
  ranking.classList.toggle('show-shares', share);
  el<HTMLButtonElement>('ranking-share').disabled = aggregate;
  for (const button of document.querySelectorAll<HTMLButtonElement>('[data-ranking-mode]')) {
    const selected = button.dataset.rankingMode === (share ? 'share' : 'ranking');
    button.classList.toggle('selected', selected); button.setAttribute('aria-pressed', String(selected));
  }
  const display = (value: bigint): string => provider ? formatProviderTotal(providerUnitsText(value), unit) : formatBytes(value, unit);
  const precise = (value: bigint): string => provider ? exactProviderTotal(providerUnitsText(value)) : exactBytes(value);
  if (!sorted.length) {
    detailPopover.close();
    ranking.append(element('p', aggregate ? '所选范围尚无已保存记录' : '所选范围尚无节点记录', 'empty-state'));
    return;
  }
  if (share && total === 0n) {
    detailPopover.finishRender();
    ranking.append(element('p', sorted.length ? '所选范围只有零值记录' : '所选范围尚无节点记录', 'empty-state'));
    return;
  }
  if (share) renderDonut(ranking, sorted, total, display, precise,
    '节点流量占比，分母为当前筛选下全部节点的合计；明细见下方列表');
  const max = metric(sorted[0]);
  const list = share ? element('div', '', 'share-legend') : ranking;
  if (share) ranking.append(list);
  sorted.forEach((node, index) => {
    const row = element('div', '', `rank-row ${share ? 'share-mode' : ''}`);
    const heading = element('div', '', 'rank-heading');
    const name = element('button', historyName(node.name) || '未归属', 'rank-node');
    name.type = 'button'; name.title = historyName(node.name) || '未归属';
    name.addEventListener('click', () => {
      nodeKey = provider ? node.name : node.key;
      el<HTMLSelectElement>('node-filter').value = nodeKey; page = 0; void refresh(true);
    });
    if (node.groups?.length) discloseGroups(name, node.groups, `rank-groups:${node.key}`);
    const value = metric(node);
    const shareText = value > 0n && percentage(value, total) < .01 ? '<0.01%' : `${percentage(value, total).toFixed(2)}%`;
    if (share) {
      const swatch = element('span', '', 'share-swatch');
      swatch.style.backgroundColor = shareColors[index % shareColors.length];
      heading.append(swatch, name, element('span', shareText, 'rank-index'));
      row.append(heading); list.append(row);
      return;
    }
    heading.append(element('span', String(index + 1).padStart(2, '0'), 'rank-index'), name);
    const recovery = node.recovered ?? 0n;
    const valueBox = element('span', '', 'rank-value-box');
    const marker = element('span', '', `rank-recovery-marker${recovery > 0n ? '' : ' vacant'}`);
    marker.setAttribute('aria-hidden', 'true');
    const known = node.upload !== undefined && node.download !== undefined;
    const amount = element('button', '', 'rank-value');
    amount.type = 'button';
    amount.setAttribute('aria-label', `${display(value)}${recovery > 0n ? '，含恢复量' : ''}，查看流量明细`);
    amount.append(marker, element('span', display(value), 'rank-total'));
    const exact = (known ? `上传 ${precise(node.upload!)}\n下载 ${precise(node.download!)}\n合计 ${precise(value)}` : `合计 ${precise(value)}\n方向未提供`) +
      (recovery > 0n ? `\n其中恢复量 ${exactBytes(recovery)}（已包含在合计中）` : '');
    detailPopover.connect(amount, { key: `${provider ? 'provider' : probeView() ? probeBasis : 'local'}:${node.key}`, total: display(value),
      upload: known ? display(node.upload!) : undefined, download: known ? display(node.download!) : undefined,
      recovery: recovery > 0n ? display(recovery) : undefined, exact });
    valueBox.append(amount);
    heading.append(valueBox);
    const track = element('div', '', 'rank-track');
    const bar = element('div', '', 'rank-bar');
    bar.style.width = `${percentage(value, max)}%`;
    if (known) {
      const down = element('span', '', 'rank-download'), up = element('span', '', 'rank-upload');
      down.style.width = `${percentage(node.download!, value)}%`; up.style.flex = '1';
      bar.append(down, up);
    } else bar.classList.add('rank-neutral');
    track.append(bar);
    row.append(heading, track);
    list.append(row);
  });
  detailPopover.finishRender();
}
function showExactValue(text: string): void {
  put('exact-value-text', text);
  put('copy-value-result', '');
  el<HTMLDialogElement>('exact-value-dialog').showModal();
}
function renderEstimate(display: TrafficDisplay | null | undefined): void {
  const covered = display?.estimateCoveredBytes ?? '0', unknown = display?.estimateUnknownBytes;
  put('billing-value', display?.estimatedBilledBytes == null ? '—' : formatProviderTotal(display.estimatedBilledBytes, unit));
  put('billing-exact', display?.estimatedBilledBytes == null ? '没有可估算的倍率快照' : exactProviderTotal(display.estimatedBilledBytes));
  put('billing-note', display?.estimatedBilledBytes == null ? '未估算，不表示计费为零' :
    `名称倍率估算 · 覆盖 ${formatBytes(covered, unit)}${unknown && bytes(unknown) > 0n ? ` · 未估算 ${formatBytes(unknown, unit)}` : ''} · 非服务商扣费`);
}
let displayedGaps: HistoryResult['gaps'];
let displayedGapZone = '';
function renderGapDetails(): void {
  const target = el('gap-list');
  if (!latestHistory || !el<HTMLDetailsElement>('gap-details').open) {
    target.replaceChildren(); displayedGaps = undefined; displayedGapZone = ''; return;
  }
  if (displayedGaps === latestHistory.gaps && displayedGapZone === settings.timeZoneId) return;
  const reasons: Record<string, string> = { uncollected_outbounds: '其他出站未采集，流量未知', long_interval: '采样间隔较长', ambiguous_instance: '实例归属核对', listener_unverified: '监听端口核对', snapshot_changed: '配置快照变化', identity_change: '会话或节点变化', counter_reset: '计数重置', mapping_changed: '节点映射变化', collector_stopped: '采集器已停止', collector_error: '采集或保存失败', unsupported_mode: '当时的模式不支持' };
  const rows = document.createDocumentFragment();
  for (const gap of latestHistory.gaps ?? []) rows.append(element('li', `${timestamp(gap.start, settings.timeZoneId)} → ${timestamp(gap.end, settings.timeZoneId)} · ${reasons[gap.reason] ?? gap.reason} · ${gap.isOpen ? '尚未结束' : '已结束（不代表流量全部恢复）'}`));
  target.replaceChildren(rows);
  displayedGaps = latestHistory.gaps; displayedGapZone = settings.timeZoneId;
}
function hideGapDetails(): void {
  el<HTMLDetailsElement>('gap-details').open = false;
  show('gap-details', false);
  renderGapDetails();
}
function overviewData({ records: _records, ...overview }: HistoryResult): string {
  return JSON.stringify(overview);
}

function renderHistory(history: HistoryResult, sameQuery = false): void {
  motion.cancel();
  // Always use the fresh API result. A changed gap, rate, node or series
  // invalidates the overview even when the byte totals stay unchanged.
  const previous = sameQuery ? latestHistory : null;
  latestHistory = history;
  latestProvider = null;
  if (!previous || overviewData(previous) !== overviewData(history)) renderLocalOverview(history);
  if (!previous || JSON.stringify(previous.records) !== JSON.stringify(history.records)) renderLocalRecords(history);
  pagination(history.recordCount, true);
  detailPopover.finishRender();
  el('summary').setAttribute('aria-busy', 'false');
}

function renderLocalOverview(history: HistoryResult): void {
  statisticLabels();
  const attribution = el('attribution-note');
  attribution.textContent = probeView()
    ? '探测流字节单独保存。成员和总量分别查看，不重复相加；Xray 原出站累计可能包含探测，不能与本页相加或直接相减。'
    : historyBasis !== 'local_proxy'
    ? `${historyBasisLabels[historyBasis]}，仅显示已保存的历史；各维度不相加，也不补当前核心未提供的计数。顶部实时速率仍为代理合计，不随历史筛选变化。`
    : history.basis === 'local_proxy'
    ? '合并显示 sing-box 成员、Xray 出站及旧 proxy 历史，切换核心不隐藏记录；同名记录仍按原身份分账。直连、汇总和独立探测不重复计入。Xray 出站可能含探测，与探测页数值不能相加或直接相减。'
    : '按已核实的节点或出站身份分账，名称和策略组仅用于展示。';
  const up = bytes(history.upload), down = bytes(history.download), total = up + down;
  renderEstimate(history.display);
  if (history.displayMetadataEnabled === false) put('billing-exact', '倍率快照未启用，原始量正常记录');
  if (aggregateHistory()) {
    put('billing-value', '—'); put('billing-exact', '此维度不提供节点倍率估算');
    put('billing-note', '仅看原始量，不推算服务商计费');
  }
  put('total-value', formatBytes(total, unit)); put('total-exact', exactBytes(total));
  put('download-value', formatBytes(down, unit)); put('download-exact', exactBytes(down));
  put('upload-value', formatBytes(up, unit)); put('upload-exact', exactBytes(up));
  if (history.nodes.length === 0) {
    for (const id of ['total-value', 'upload-value', 'download-value']) put(id, '—');
    for (const id of ['total-exact', 'upload-exact', 'download-exact']) put(id, history.recordCount ? '所选范围无已知量' : '所选范围无记录');
  }
  const recovered = bytes(history.recoveredUpload ?? '0') + bytes(history.recoveredDownload ?? '0');
  const partial = bytes(history.partialUpload ?? '0') + bytes(history.partialDownload ?? '0');
  const unbucketed = bytes(history.unbucketedUpload ?? '0') + bytes(history.unbucketedDownload ?? '0');
  const quality = ['首次采样仅记录累计起点，接入前累计不回填；缺失记录不等于零流量。'];
  if (probeView()) {
    quality.push('当前仅为所选 HTTP 探测维度，不与出站累计或服务商计费相加。');
    put('probe-coverage', history.earliestRecord
      ? `最早保存区间：${dateInZone(new Date(history.earliestRecord), settings.timeZoneId)} ${timestamp(history.earliestRecord, settings.timeZoneId).split(' ').at(-1)}（按分钟保存，并非精确的首次采样时间）。`
      : '所选维度及节点尚无探测记录；首次采样仅记录累计起点，不回填此前累计。');
  }
  if (history.basis === 'actual_member')
    quality.push('当前为实际成员维度，直连和汇总分别保存。');
  if ((history.gaps ?? []).some(gap => gap.origin === 'legacy' && gap.isOpen))
    quality.push('本范围仍有历史遗留开放缺口。');
  if (history.partialCoverage || (history.gaps ?? []).some(gap => gap.reason === 'uncollected_outbounds') || history.records.some(record => record.partialCoverage))
    quality.push('本范围包含其他出站未采集的区间；未覆盖范围的流量未知，合计仅包含已核实的计量范围。');
  if (recovered > 0n) quality.push(`合计及节点排行已包含恢复量 ${formatBytes(recovered, unit)}（${exactBytes(recovered)}）。`);
  if (unbucketed > 0n) quality.push(`其中 ${formatBytes(unbucketed, unit)} 跨越多个时间桶，已计入合计，尚未分配到当前趋势图。`);
  if (partial > 0n) quality.push(`另有部分重叠的恢复区间，共 ${formatBytes(partial, unit)}（${exactBytes(partial)}）；本范围内用量未知，未计入合计，不能跨日期相加。`);
  if (history.gapCount) quality.push(`本范围有 ${history.gapCount} 段历史采集间断，当前采集状态见上方。`);
  put('quality-notice', quality.join(' '));
  put('quality-summary', recovered > 0n ? `已知合计包含 ${formatBytes(recovered, unit)} 恢复量` : history.gapCount ? `本范围有 ${history.gapCount} 段历史采集间断` : '统计说明');
  show('gap-details', history.gapCount > 0);
  put('gap-summary', `查看历史间断与覆盖缺口（${history.gapCount} 段）`);
  renderGapDetails();
  put('trend-subtitle', `${({ hour: '小时', day: '日', week: '周', month: '月', year: '年' } as const)[bucket]}分桶 · ${settings.timeZoneId}`);
  renderChart(history);
  const nodes = displayNodes(history.nodes);
  put('node-count', String(nodes.length));
  renderRanking(nodes.map(node => ({ key: node.key, name: node.name, groups: node.display?.groups, total: bytes(node.upload) + bytes(node.download),
    upload: bytes(node.upload), download: bytes(node.download), recovered: bytes(node.recoveredUpload ?? '0') + bytes(node.recoveredDownload ?? '0') })));
}

function renderLocalRecords(history: HistoryResult): void {
  const records = el('records');
  detailPopover.beforeReplace(records);
  const body = document.createDocumentFragment();
  const labels: Record<string, string> = { exact: '已记录', normal: '已记录', measured: '已记录', approximate: '分时近似', 'recovered-contained': '恢复量 · 已计入', 'recovered-partial': '部分重叠 · 未计入', 'recovered-unallocated': '恢复未分时', estimated: '分时近似', interpolated: '分时近似', apportioned: '分时近似', unallocated: '恢复未分时', recovered_unallocated: '恢复未分时', unknown: '未归属', gap: '采集缺口', synthetic: '合成演示' };
  if (!history.records.length) { const row = element('tr'), cell = element('td', undefined, 'empty-state'); cell.append(element('p', '这个区间没有非零采集明细。零字节记录已隐藏，采集缺口仍单独显示。')); cell.colSpan = 9; row.append(cell); body.append(row); }
  for (const record of history.records) {
    const row = element('tr');
    const time = element('td', timestamp(record.start, settings.timeZoneId)); time.title = `${record.start} → ${record.end}`;
    const name = element('td', historyName(record.display?.originalName ?? record.nodeName ?? '未归属'), 'node-cell'); name.title = historyName(record.nodeName || '未归属');
    if (record.display?.groups.length) {
      const label = element('button', name.textContent!, 'node-name'); label.type = 'button';
      discloseGroups(label, record.display.groups, `record-groups:${JSON.stringify([record.nodeKey, record.start, record.end, record.upload, record.download, record.display])}`);
      name.removeAttribute('title'); name.replaceChildren(label);
    }
    const download = recordTrafficCell(record.download);
    const upload = recordTrafficCell(record.upload);
    const approximate = ['approximate', 'estimated', 'interpolated', 'apportioned'].includes(record.quality);
    const qualityCell = element('td'); const label = element('span', (labels[record.quality] || record.quality) + (record.partialCoverage ? ' · 部分出站' : ''), `quality-pill ${record.partialCoverage ? 'warning' : ['exact', 'normal', 'measured'].includes(record.quality) ? '' : approximate ? 'approximate' : 'warning'}`);
    if (approximate) label.title = '区间流量按分钟分配，分时用量为近似值；原始总量保持不变。';
    if (record.quality === 'recovered-partial') label.title = '恢复区间仅与当前查询范围部分重叠，范围内用量未知，未计入本范围合计。';
    qualityCell.append(label);
    const multiplier = element('td', record.display?.rate ?? '—', 'numeric');
    multiplier.title = record.display?.rate ? '采集时节点名或明确倍率组的标记，仅用于估算' : '此历史记录没有保存可核实的倍率，不按当前名称推算';
    const estimated = record.display?.estimatedBilledBytes == null ? element('td', '—', 'numeric') :
      recordTrafficCell(record.display.estimatedBilledBytes, true);
    row.append(time, name, element('td', '无'), upload, download,
      recordTrafficCell((bytes(record.upload) + bytes(record.download)).toString()), multiplier,
      estimated, qualityCell); body.append(row);
  }
  records.replaceChildren(body);
}
function pagination(count: number, nonZeroRecords = false): void {
  const pages = Math.max(1, Math.ceil(count / pageSize));
  put('record-count', `${count.toLocaleString('zh-CN')} 条${nonZeroRecords ? '非零' : ''}记录`); put('page-label', `第 ${page + 1} / ${pages} 页 · 每页 ${pageSize} 条`);
  el<HTMLButtonElement>('previous-page').disabled = page === 0;
  el<HTMLButtonElement>('next-page').disabled = (page + 1) * pageSize >= count;
}
function statisticLabels(): void {
  const provider = statisticsSource !== '';
  const probe = probeView();
  const dimension = !provider && !probe && historyBasis !== 'local_proxy';
  const aggregate = aggregateHistory();
  updateHistoryBasisControl();
  show('source-controls', !probe); show('probe-controls', probe); show('probe-notice', probe);
  put('statistics-title', probe ? '探测流量' : '流量统计');
  put('statistics-subtitle', probe ? '按成员和日期查看探测流量。' : '按节点和日期查看已记录流量。');
  el('records').closest('.records-panel')?.classList.toggle('local-records', !provider);
  const metric = providerMetric === 'raw' ? '服务商原始量' : '服务商计费量';
  put('provider-metric-caption', comparison ? '对比口径' : '排行与趋势');
  el<HTMLSelectElement>('provider-metric').options[0]!.text = comparison ? '原始量对比' : '服务商原始量';
  el<HTMLSelectElement>('provider-metric').options[1]!.text = comparison ? '计费量对比' : '服务商计费量';
  show('provider-metric-control', provider); show('upload-legend', !provider);
  show('compare-control', provider); show('comparison-view', comparison);
  el('overview-view').classList.toggle('comparison-mode', comparison);
  show('export-button', !comparison);
  show('attribution-note', !provider);
  show('retention-note', !!el('retention-note').textContent && (!provider || comparison));
  el('summary').classList.toggle('provider-summary', provider);
  show('raw-card', true); show('billed-card', true);
  put('source-caption', provider ? `服务商：${statisticsSource} · 与本机分别统计` : dimension ? `本机历史 · ${historyBasisLabels[historyBasis]}` : '本机采集 · 含恢复量');
  put('total-title', provider ? '原始量' : probe ? '所选维度探测量' : dimension ? '所选维度合计' : '区间已知合计');
  put('total-note', provider ? '仅当前来源 · 不与本机流量相加' : probe ? '上传 + 下载 · 与业务分别保存' : '上传 + 下载 · 包含区间内恢复量');
  put('download-title', '下载'); put('upload-title', '上传');
  put('download-note', provider ? '不从原始总量推算' : probe ? '从探测目标接收的流字节' : dimension ? '本维度接收' : '从代理节点接收');
  put('upload-note', provider ? '不从原始总量推算' : probe ? '发往探测目标的流字节' : dimension ? '本维度发送' : '通过代理节点发送');
  put('billing-title', provider ? '计费量' : '估算计费量');
  put('billing-value', '—'); put('billing-exact', provider ? '等待记录' : '历史倍率未核实');
  put('billing-note', provider ? 'CSV 精确值 · 不重新乘倍率' : '未估算，不表示计费为零');
  put('download-legend', provider ? metric : '下载');
  put('ranking-title', aggregate ? '范围汇总' : '节点排行');
  put('node-filter-label', aggregate ? '范围' : '节点');
  put('node-column', aggregate ? '范围' : '节点');
  put('ranking-caption', provider ? `按${metric}排序` : '按区间已知合计排序');
  put('records-heading', provider ? '服务商记录' : probe ? '探测明细' : '采集明细');
  put('records-caption', provider ? '方向、设备和 IP 未提供 · 点击数值查看精确值' : aggregate ? '仅此维度的非零明细 · 不与其他维度相加 · 点击数值查看精确值' : '仅非零明细 · 点击数值查看精确值 · 按采集时倍率估算，旧记录保持未知');
  put('billing-column', provider ? '计费量' : '估算计费量');
}
function comparisonValues(row: ComparisonRow): [string | null, string | null] {
  return providerMetric === 'raw' ? [row.local, row.raw] : [row.localEstimate, row.billed];
}
function comparisonCoverage(row: Pick<ComparisonRow, 'estimateCoveredBytes' | 'estimateUnknownBytes'>): string {
  return `已估算覆盖原始量 ${exactBytes(row.estimateCoveredBytes)}；未估算原始量 ${exactBytes(row.estimateUnknownBytes)}`;
}
function renderComparisonShares(section: 'nodes' | 'buckets', rows: ComparisonRow[]): void {
  const target = el(`comparison-${section}-shares`);
  target.replaceChildren();
  const share = comparisonModes[section] === 'share';
  if (section === 'nodes') show('comparison-node-sort-control', !share);
  show(`comparison-${section}-list`, !share); show(`comparison-${section}-shares`, share);
  for (const button of document.querySelectorAll<HTMLButtonElement>(`[data-comparison-section="${section}"]`)) {
    const selected = button.dataset.comparisonMode === comparisonModes[section];
    button.classList.toggle('selected', selected); button.setAttribute('aria-pressed', String(selected));
  }
  if (!share) return;
  const category = section === 'nodes' ? '节点' : '时间桶';
  for (const source of ['local', 'provider'] as const) {
    const title = source === 'local' ? providerMetric === 'raw' ? '本机原始量' : '本机估算计费量' : providerMetric === 'raw' ? '服务商原始量' : '服务商计费量';
    const group = element('section', '', 'comparison-share-source'); group.dataset.source = source;
    group.append(element('h3', title));
    const note = (section === 'nodes' ? '分母为当前筛选下此来源的全部节点合计。' : '分母为当前筛选下此来源的全部已记录时间桶合计；不受翻页影响，不含未分时恢复量。') +
      (source === 'local' && providerMetric === 'billed' ? ' 仅包含有倍率快照的估算量，未估算部分不参与占比。' : '');
    group.append(element('p', note, 'comparison-share-note'));
    const content = element('div', '', 'ranking show-shares');
    const items = rows.flatMap((row, colorIndex) => {
      const value = comparisonValues(row)[source === 'local' ? 0 : 1];
      return value === null ? [] : [{ name: row.name, total: providerUnits(value), colorIndex }];
    }).sort((a, b) => a.total > b.total ? -1 : a.total < b.total ? 1 : a.name.localeCompare(b.name));
    const total = items.reduce((sum, item) => sum + item.total, 0n);
    const display = (value: bigint): string => formatProviderTotal(providerUnitsText(value), unit);
    const precise = (value: bigint): string => exactProviderTotal(providerUnitsText(value));
    if (!items.length || total === 0n) {
      content.classList.remove('show-shares');
      content.append(element('p', !items.length ? source === 'local' && providerMetric === 'billed' && rows.some(row => row.local !== null)
        ? '没有可估算的倍率快照，不能视为零计费量' : '此来源无记录，不能视为零流量' : '此来源只有零值记录，暂无占比', 'empty-state'));
    } else {
      renderDonut(content, items, total, display, precise, `${title}的${category}占比。${note} 缺失记录不补零，与另一来源分别统计。`);
      const legend = element('div', '', 'share-legend');
      for (const item of items) {
        const row = element('div', '', 'rank-row share-mode'), heading = element('div', '', 'rank-heading');
        const swatch = element('span', '', 'share-swatch'); swatch.style.backgroundColor = shareColors[item.colorIndex % shareColors.length];
        const name = element('button', item.name, 'rank-node'); name.type = 'button';
        name.title = `${item.name} · ${precise(item.total)}`;
        name.setAttribute('aria-label', name.title);
        name.addEventListener('click', () => showExactValue(name.title));
        const percent = percentage(item.total, total);
        heading.append(swatch, name, element('span', item.total > 0n && percent < .01 ? '<0.01%' : `${percent.toFixed(2)}%`, 'rank-index'));
        row.append(heading); legend.append(row);
      }
      content.append(legend);
    }
    group.append(content); target.append(group);
  }
}
function renderComparison(local: HistoryResult, provider: ProviderHistory): void {
  motion.cancel();
  if (latestComparison?.local !== local || latestComparison?.provider !== provider) { comparisonBucketPage = 0; comparisonNodePage = 0; }
  latestComparison = { local, provider }; latestProvider = null; latestHistory = null; statisticLabels();
  const card = (id: string, value: string | null, empty = '所选范围无记录'): void => {
    put(`comparison-${id}`, value === null ? '—' : formatProviderTotal(value, unit));
    put(`comparison-${id}-exact`, value === null ? empty : exactProviderTotal(value));
  };
  const billed = providerMetric === 'billed';
  put('comparison-local-title', billed ? '本机估算计费量' : '本机原始量');
  put('comparison-local-note', billed ? '仅采集时倍率快照覆盖部分' : '上传 + 下载 · 当前范围');
  card('local', billed ? local.display?.estimatedBilledBytes ?? null : local.nodes.length ? (bytes(local.upload) + bytes(local.download)).toString() : null,
    billed ? '没有可估算的倍率快照' : '所选范围无已知量');
  card('raw', provider.recordCount ? provider.rawBytes : null); card('billed', provider.recordCount ? provider.billedBytes : null);
  show('comparison-estimate-note', billed);
  put('comparison-estimate-note', `${comparisonCoverage({
    estimateCoveredBytes: local.display?.estimateCoveredBytes ?? '0',
    estimateUnknownBytes: local.display?.estimateUnknownBytes ?? (bytes(local.upload) + bytes(local.download)).toString()
  })}。仅对已知倍率片段估算，不等同服务商实际扣费。`);
  show('comparison-local-legend', billed); show('comparison-upload-legend', !billed); show('comparison-download-legend', !billed);
  const unbucketed = bytes(local.unbucketedUpload ?? '0') + bytes(local.unbucketedDownload ?? '0');
  const partial = bytes(local.partialUpload ?? '0') + bytes(local.partialDownload ?? '0');
  put('comparison-recovery', `本机历史间断 ${local.gapCount} 段。已计入总量但未分配到当前时间桶：${exactBytes(unbucketed)}；部分重叠恢复区间（未计入）：${exactBytes(partial)}。`);
  put('quality-summary', '同名汇总对照 · 两边数值分别计量');
  put('quality-notice', '名称相同仅用于展示对照，不证明节点身份相同；服务商记录范围可能不同。缺口不是零，不把差额归因于设备或漏计。');
  hideGapDetails();
  const table = (id: string, rows: ComparisonRow[], scaleRows = rows): void => {
    const body = el(id); detailPopover.beforeReplace(body); body.replaceChildren();
    const maximum = scaleRows.reduce((max, row) => {
      for (const value of comparisonValues(row))
        if (value !== null && providerUnits(value) > max) max = providerUnits(value);
      return max;
    }, 0n);
    for (const row of rows) {
      comparisonValues(row).forEach((value, index) => {
        const unknownEstimate = index === 0 && billed && row.local !== null && value === null;
        const tr = element('tr', '', `comparison-pair ${value === null ? 'missing' : ''}`);
        tr.dataset.motionKey = JSON.stringify([row.name, index]);
        if (index === 0) {
          const name = element('td', row.name, 'comparison-name'); name.rowSpan = 2;
          if (id === 'comparison-nodes') {
            const groups = [...new Set(local.nodes.filter(node => node.display?.originalName === row.name).flatMap(node => node.display?.groups ?? []))];
            if (groups.length) {
              const label = element('button', row.name, 'node-name'); label.type = 'button';
              discloseGroups(label, groups, `comparison-groups:${row.name}`, '来自本机记录的策略组；同名不表示身份已验证。');
              name.replaceChildren(label);
            }
          }
          tr.append(name);
        }
        tr.append(element('td', index === 0 ? billed ? '本机估算' : '本机' : '服务商'));
        const cell = element('td', '', 'paired-traffic');
        const amount = element('button', unknownEstimate ? '—' : formatProviderTotal(value ?? '0', unit), 'paired-value');
        amount.type = 'button';
        amount.title = unknownEstimate ? `没有可估算的倍率快照\n${comparisonCoverage(row)}` :
          value === null ? '此来源没有记录，显示零仅为占位，不代表实际零流量' :
          index === 0 ? billed ? `估算计费量 ${exactProviderTotal(value)}\n${comparisonCoverage(row)}\n非服务商实际扣费` :
            `上传 ${exactBytes(row.upload!)}\n下载 ${exactBytes(row.download!)}\n合计 ${exactProviderTotal(value)}` :
            `${providerMetric === 'raw' ? '原始量' : '计费量'} ${exactProviderTotal(value)}\n方向未提供`;
        amount.setAttribute('aria-label', amount.title);
        detailPopover.connect(amount, { key: `comparison:${id}:${index}:${row.name}`, total: amount.textContent!,
          upload: index === 0 && !billed && value !== null ? formatBytes(row.upload!, unit) : undefined,
          download: index === 0 && !billed && value !== null ? formatBytes(row.download!, unit) : undefined,
          exact: amount.title, note: value === null ? amount.title : index === 0 ?
            billed ? comparisonCoverage(row) + '。仅倍率已知部分，不等同服务商实际扣费。' : '本机已知量，与服务商分别计量。' : '服务商未提供上下行方向，与本机分别计量。' });
        const track = element('div', '', 'paired-track'), bar = element('div', '', 'paired-bar');
        bar.style.width = `${percentage(value === null ? 0n : providerUnits(value), maximum)}%`;
        if (index === 0 && !billed && value !== null) {
          const down = element('span', '', 'rank-download'), up = element('span', '', 'rank-upload');
          down.style.width = `${percentage(bytes(row.download!), bytes(value))}%`; up.style.flex = '1';
          bar.append(down, up);
        } else bar.classList.add(index === 0 ? 'local-estimate' : 'rank-neutral');
        track.append(bar); cell.append(amount, track); tr.append(cell); body.append(tr);
      });
    }
    if (!rows.length) { const row = element('tr'), cell = element('td', '所选范围没有可对照记录', 'empty-state'); cell.colSpan = 3; row.append(cell); body.append(row); }
  };
  const names = compareNames(local, provider);
  const sortSource = el<HTMLSelectElement>('comparison-node-sort').value;
  const valueForSort = (row: ComparisonRow): string | null => comparisonValues(row)[sortSource === 'local' ? 0 : 1];
  const sortedNames = [...names].sort((a, b) => {
    const x = valueForSort(a), y = valueForSort(b);
    if (x === null || y === null) return x === y ? a.name.localeCompare(b.name) : x === null ? 1 : -1;
    return providerUnits(x) > providerUnits(y) ? -1 : providerUnits(x) < providerUnits(y) ? 1 : a.name.localeCompare(b.name);
  });
  comparisonNodeCount = sortedNames.length;
  const nodePages = Math.max(1, Math.ceil(comparisonNodeCount / pageSize));
  comparisonNodePage = Math.min(comparisonNodePage, nodePages - 1);
  table('comparison-nodes', sortedNames.slice(comparisonNodePage * pageSize, (comparisonNodePage + 1) * pageSize), sortedNames);
  put('comparison-node-page', `共 ${comparisonNodeCount.toLocaleString('zh-CN')} 个节点 · 第 ${comparisonNodePage + 1} / ${nodePages} 页 · 每页 ${pageSize} 个`);
  el<HTMLButtonElement>('comparison-node-previous').disabled = comparisonNodePage === 0;
  el<HTMLButtonElement>('comparison-node-next').disabled = comparisonNodePage + 1 >= nodePages;
  renderComparisonShares('nodes', names);
  const buckets = compareBuckets(local, provider);
  renderComparisonShares('buckets', buckets);
  comparisonBucketCount = buckets.length;
  const pages = Math.max(1, Math.ceil(buckets.length / pageSize));
  comparisonBucketPage = Math.min(comparisonBucketPage, pages - 1);
  table('comparison-buckets', buckets.slice(comparisonBucketPage * pageSize, (comparisonBucketPage + 1) * pageSize), buckets);
  detailPopover.finishRender();
  put('comparison-bucket-page', `共 ${buckets.length.toLocaleString('zh-CN')} 个已记录桶 · 第 ${comparisonBucketPage + 1} / ${pages} 页 · 每页 ${pageSize} 个`);
  el<HTMLButtonElement>('comparison-bucket-previous').disabled = comparisonBucketPage === 0;
  el<HTMLButtonElement>('comparison-bucket-next').disabled = comparisonBucketPage + 1 >= pages;
  put('comparison-trend-caption', `${({ hour: '小时', day: '日', week: '周一开始的周', month: '月', year: '年' })[bucket]} · ${settings.timeZoneId}`);
  put('comparison-metric-label', providerMetric === 'raw' ? '服务商原始量' : '服务商计费量');
  const chart = el('comparison-chart'); chart.replaceChildren(); chart.classList.remove('empty');
  const slots = chartSlots(buckets.map(row => ({ label: row.name, upload: '0', download: '0' })), range, bucket, settings.timeZoneId,
    Math.max(31, Math.floor((chart.clientWidth || 600) / 12)));
  if (!buckets.length || !slots) {
    chart.classList.add('empty'); chart.append(element('p', !buckets.length ? '没有已记录的时间桶，请调整范围或导入 CSV。' : '当前宽度无法清楚展示全部时间桶。\n请缩小日期范围或选择周/月；完整总量保留，分桶表可翻页查看。'));
  } else {
    const byLabel = new Map(buckets.map(row => [row.name, row]));
    const scale = buckets.reduce((max, row) => {
      for (const value of comparisonValues(row)) {
        if (value !== null && providerUnits(value) > max) max = providerUnits(value);
      }
      return max;
    }, 0n);
    const every = Math.max(1, Math.ceil(slots.length / Math.max(2, Math.floor((chart.clientWidth || 600) / 65))));
    slots.forEach(({ label }, index) => {
      const row = byLabel.get(label), column = trendColumn(label, !!row, 'chart-column comparison-column'), bars = element('span', '', 'comparison-bars');
      const values = row ? comparisonValues(row) : [null, null];
      column.title = `${label}\n${billed ? '本机估算' : '本机'}：${values[0] == null ? billed && row?.local !== null ? '倍率未知或无记录' : '无记录' : exactProviderTotal(values[0])}\n服务商：${values[1] == null ? '无记录' : exactProviderTotal(values[1])}`;
      if (billed && row?.local !== null && row) column.title += `\n${comparisonCoverage(row)}`;
      values.forEach((value, i) => {
        const bar = element('span', '', value === null ? 'chart-missing' : providerUnits(value) === 0n ? 'chart-zero' : i === 0 ? 'comparison-bar local' : 'comparison-bar provider');
        if (value !== null && providerUnits(value) > 0n) bar.style.height = `${percentage(providerUnits(value), scale)}%`;
        if (i === 0 && !billed && value !== null && bytes(value) > 0n && row) {
          const down = element('span', '', 'rank-download'), up = element('span', '', 'rank-upload');
          down.style.height = `${percentage(bytes(row.download!), bytes(value))}%`;
          up.style.flex = '1'; bar.append(down, up);
          column.title += `\n本机上传 ${exactBytes(row.upload!)} · 下载 ${exactBytes(row.download!)}`;
        }
        if (i === 0 && billed) bar.classList.add('local-estimate');
        bars.append(bar);
      });
      column.append(bars);
      if (index === 0 || index === slots.length - 1 || (index % every === 0 && slots.length - 1 - index >= every / 2))
        column.append(element('span', shortLabel(label, bucket), 'chart-label'));
      chart.append(column);
    });
  }
  el('summary').setAttribute('aria-busy', 'false');
}
function renderProviderHistory(history: ProviderHistory): void {
  motion.cancel();
  latestProvider = history; latestHistory = null; statisticLabels();
  const metric = (value: { rawBytes: string; billedBytes: string }): string => providerMetric === 'raw' ? value.rawBytes : value.billedBytes;
  put('total-value', formatBytes(history.rawBytes, unit)); put('total-exact', exactBytes(history.rawBytes));
  put('download-value', '—'); put('download-exact', 'CSV 未提供方向');
  put('upload-value', '—'); put('upload-exact', 'CSV 未提供方向');
  put('billing-value', formatProviderTotal(history.billedBytes, unit)); put('billing-exact', exactProviderTotal(history.billedBytes));
  if (history.recordCount === 0) {
    for (const id of ['total-value', 'billing-value']) put(id, '—');
    for (const id of ['total-exact', 'billing-exact']) put(id, '所选范围无记录');
  }
  put('quality-notice', '仅统计所选服务商的已导入记录，不代表完整使用量。上下行方向、设备和 IP 未知；不与本机流量相加。');
  put('quality-summary', '服务商独立记录 · 与本机分别统计');
  hideGapDetails();
  put('trend-subtitle', `${providerMetric === 'raw' ? '原始量' : '计费量'} · ${settings.timeZoneId}`);
  renderChart({ series: history.series.map(point => ({ label: point.label, upload: '0', download: providerUnits(metric(point)).toString() })) }, true);
  put('node-count', String(history.nodes.length));
  renderRanking(history.nodes.map(node => ({ key: node.name, name: node.name, total: providerUnits(metric(node)) })), true);
  const records = el('records'); records.replaceChildren();
  if (!history.records.length) { const row = element('tr'), cell = element('td', undefined, 'empty-state'); cell.append(element('p', '这个范围没有已导入记录，请调整日期或来源。')); cell.colSpan = 9; row.append(cell); records.append(row); }
  for (const record of history.records) {
    const row = element('tr'), name = element('td', record.nodeName, 'node-cell'); name.title = record.nodeName;
    const quality = element('td'); quality.append(element('span', '服务商导入', 'quality-pill'));
    row.append(element('td', timestamp(record.at, settings.timeZoneId)), name, element('td', '无'),
      element('td', '—', 'numeric'), element('td', '—', 'numeric'), recordTrafficCell(record.rawBytes),
      element('td', record.rate, 'numeric'), recordTrafficCell(record.billedBytes, true), quality);
    records.append(row);
  }
  pagination(history.recordCount); el('summary').setAttribute('aria-busy', 'false');
}
async function loadSources(): Promise<void> {
  const sources = await api<string[]>('/api/provider/sources');
  if (statisticsSource && !sources.includes(statisticsSource)) chooseSource('');
  const select = el<HTMLSelectElement>('statistics-source');
  select.replaceChildren(element('option', '本机采集'));
  select.options[0].value = '';
  for (const source of sources) { const option = element('option', `服务商 · ${source}`); option.value = source; select.append(option); }
  select.value = statisticsSource;
}
function statisticsVisible(): boolean { return activeView === 'overview' || probeView(); }
function directoryContext(): string { return JSON.stringify([probeView() ? probeBasis : statisticsSource ? '' : historyBasis, statisticsSource, comparison]); }
function renderNodeCatalog(): void {
  if (!nodeCatalog) return;
  if (comparison) {
    const names = [...new Set([...nodeCatalog, ...(latestComparison?.local.comparisonNodes ?? [])].map(node => node.name))].sort();
    renderNodes(names.map(name => ({ key: name, name })));
  } else renderNodes(nodeCatalog);
  updateFilterDisclosure();
}
function setHistoryBusy(busy: boolean): void {
  const button = el<HTMLButtonElement>('refresh-note');
  button.disabled = busy || expired || !ready;
  button.setAttribute('aria-busy', String(busy));
}
function pauseRefresh(): void {
  refreshController?.abort(); refreshController = null;
  setHistoryBusy(false);
  statusController?.abort(); statusController = null; statusRequest = null;
  nodesController?.abort(); nodesController = null;
  if (refreshTimer) clearTimeout(refreshTimer);
  refreshTimer = null;
  if (statusTimer) clearTimeout(statusTimer);
  statusTimer = null;
}
function scheduleHistoryRefresh(delay = 30000): void {
  if (refreshTimer) clearTimeout(refreshTimer);
  refreshTimer = null;
  if (!ready || expired || document.hidden) return;
  refreshTimer = setTimeout(() => {
    refreshTimer = null;
    scheduleHistoryRefresh();
    void refresh(false, true);
  }, delay);
}
function scheduleHistoryRetry(): number | null {
  if (statisticsSource || historyRetryCount >= 2) return null;
  const delay = historyRetryCount++ === 0 ? 2000 : 5000;
  scheduleHistoryRefresh(delay);
  return delay;
}
function scheduleRefresh(): void {
  if (refreshTimer) clearTimeout(refreshTimer);
  if (statusTimer) clearTimeout(statusTimer);
  refreshTimer = null;
  statusTimer = null;
  if (!ready || expired || document.hidden) return;
  const statusTick = (): void => {
    if (!ready || expired || document.hidden) return;
    statusTimer = setTimeout(statusTick, 2000);
    void refreshStatus();
  };
  statusTimer = setTimeout(statusTick, 2000);
  scheduleHistoryRefresh();
}
function refreshStatus(): Promise<CollectorStatus | undefined> {
  if (statusRequest) return statusRequest;
  const controller = new AbortController(); statusController = controller;
  statusRequest = api<CollectorStatus>('/api/status', { signal: controller.signal }).then(status => {
    if (controller.signal.aborted || statusController !== controller) return undefined;
    const probeChanged = probeView() && latestStatus !== null &&
      !!latestStatus.probes?.historyEnabled !== !!status.probes?.historyEnabled;
    renderStatus(status);
    if (probeChanged) void refresh(true);
    return status;
  }).catch(error => {
    if (!controller.signal.aborted && !expired) fail(`暂时无法读取采集状态。${errorText(error)}`);
    return undefined;
  }).finally(() => {
    if (statusController === controller) { statusController = null; statusRequest = null; }
  });
  return statusRequest;
}
async function refreshNodes(poll: boolean): Promise<void> {
  const context = directoryContext();
  if (nodesContext === context && (nodesController || (nodeCatalog && !poll))) return;
  nodesController?.abort();
  if (nodesContext !== context) nodeCatalog = null;
  nodesContext = context;
  const controller = new AbortController(); nodesController = controller;
  try {
    const paths = comparison ? ['/api/nodes', `/api/provider/nodes?source=${encodeURIComponent(statisticsSource)}`] :
      [statisticsSource ? `/api/provider/nodes?source=${encodeURIComponent(statisticsSource)}` :
        `/api/nodes${probeView() ? `?basis=${probeBasis}` : historyBasis !== 'local_proxy' ? `?basis=${historyBasis}` : ''}`];
    const catalogs = await Promise.all(paths.map(path => api<NodeInfo[]>(path, { signal: controller.signal })));
    if (controller.signal.aborted || nodesController !== controller || context !== directoryContext()) return;
    nodeCatalog = catalogs.flat(); renderNodeCatalog();
  } catch (error) {
    if (!controller.signal.aborted && !expired) { controller.abort(); fail(`暂时无法更新节点目录。${errorText(error)}`); }
  } finally {
    if (nodesController === controller) nodesController = null;
  }
}
async function refresh(force = false, auxiliary = false): Promise<void> {
  if (expired || !ready || !range || document.hidden) return;
  const status = auxiliary || !latestStatus ? refreshStatus() : Promise.resolve(latestStatus);
  if (!statisticsVisible()) return;
  // A period/filter change needs history only. Collector ticks update the directory independently.
  if (!probeView()) void refreshNodes(auxiliary && !statisticsSource);
  if (refreshController && !force) return;
  refreshController?.abort();
  const controller = new AbortController(); refreshController = controller;
  setHistoryBusy(true);
  const hasResult = !!(latestHistory || latestProvider || latestComparison);
  if (force) {
    historyRetryCount = 0;
    detailPopover.close();
    show('global-error', false);
    el('summary').setAttribute('aria-busy', 'true');
    put('refresh-note', hasResult ? '正在更新 · 显示上次结果' : '正在读取…');
  }
  try {
    if (probeView()) {
      const probeStatus = await status;
      if (controller.signal.aborted || refreshController !== controller) return;
      if (!probeStatus) { el('summary').setAttribute('aria-busy', 'false'); return; }
      if (!probeStatus.probes?.historyEnabled) {
        latestHistory = null; statisticLabels();
        for (const id of ['total-value', 'upload-value', 'download-value', 'node-count']) put(id, '—');
        for (const id of ['total-exact', 'upload-exact', 'download-exact']) put(id, '探测量未知');
        for (const id of ['records', 'ranking', 'chart']) el(id).replaceChildren();
        detailPopover.finishRender();
        put('probe-coverage', '尚未启用探测历史；现有业务历史继续保留。');
        put('quality-notice', '探测量未知，不能记为零。首次接入仅记录累计起点，不能追记此前探测流量。');
        put('quality-summary', '探测历史未启用');
        put('attribution-note', '探测量与业务分别保存。当前实例未启用探测历史，不以业务量推算探测量。');
        el('chart').classList.add('empty');
        el('chart').append(element('p', '探测历史尚未启用，流量未知。'));
        el('chart').setAttribute('aria-label', '探测量未知');
        hideGapDetails(); pagination(0);
        el('summary').setAttribute('aria-busy', 'false');
        el<HTMLButtonElement>('export-button').disabled = true;
        put('refresh-note', '探测未启用 · 2 秒检查');
        return;
      }
      el<HTMLButtonElement>('export-button').disabled = false;
      void refreshNodes(auxiliary);
    }
    // Imported history changes only on an explicit operation, not each collector tick.
    if (statisticsSource && (latestProvider || latestComparison) && !force) return;
    if (comparison) {
      const [local, provider] = await Promise.all([
        api<HistoryResult>(`/api/history?${query(true)}`, { signal: controller.signal }),
        api<ProviderHistory>(`/api/provider/history?${query()}`, { signal: controller.signal })
      ]);
      if (controller.signal.aborted || refreshController !== controller) return;
      trendDataContext = trendContext();
      renderComparison(local, provider);
      renderNodeCatalog();
      put('refresh-note', `已更新 ${timestamp(new Date().toISOString(), settings.timeZoneId).split(' ').at(-1)} · 对照按操作刷新`);
      return;
    }
    const prepare = !statisticsSource && !probeView() && !hasResult && page === 0 ? '&prepareFilter=1' : '';
    const history = await api<HistoryResult | ProviderHistory>(`${statisticsSource ? '/api/provider/history' : '/api/history'}?${query(false, !statisticsSource)}${prepare}`, { signal: controller.signal });
    if (controller.signal.aborted || refreshController !== controller) return;
    // Retention can remove the entire page between requests. Re-read the
    // first page once, retaining the interval and filters.
    if (!statisticsSource && page > 0 && page * pageSize >= history.recordCount) {
      page = 0;
      return refresh(true);
    }
    const local = history as HistoryResult;
    const initialEmpty = !statisticsSource && initialHistoryPending && history.recordCount === 0 &&
      !history.series.length && !history.nodes.length && local.upload === '0' && local.download === '0' &&
      local.unallocatedUpload === '0' && local.unallocatedDownload === '0';
    const context = trendContext();
    const sameQuery = context === trendDataContext;
    trendDataContext = context;
    if (statisticsSource) renderProviderHistory(history as ProviderHistory); else renderHistory(local, sameQuery);
    show('global-error', false);
    if (!statisticsSource && !initialEmpty) initialHistoryPending = false;
    if (!initialEmpty) historyRetryCount = 0;
    scheduleHistoryRefresh();
    const retryDelay = initialEmpty ? scheduleHistoryRetry() : null;
    put('refresh-note', `已更新 ${timestamp(new Date().toISOString(), settings.timeZoneId).split(' ').at(-1)}${statisticsSource ? ' · 导入或筛选后刷新' : ' · 30 秒'}`);
    if (retryDelay !== null) put('refresh-note', `暂无本机记录 · ${retryDelay / 1000} 秒后重新检查`);
  } catch (error) {
    if (!controller.signal.aborted && !expired) {
      controller.abort();
      fail(`暂时无法刷新。${errorText(error)}${hasResult ? ' 当前显示上次成功读取的结果，可能已过期。' : ''}`);
      scheduleHistoryRefresh();
      const retryDelay = error instanceof ApiError && error.status < 500 ? null : scheduleHistoryRetry();
      put('refresh-note', retryDelay === null ? '更新失败 · 请重试' : `更新失败 · ${retryDelay / 1000} 秒后重试`);
    }
  } finally {
    updateFilterDisclosure();
    if (refreshController === controller) { refreshController = null; setHistoryBusy(false); el('summary').setAttribute('aria-busy', 'false'); }
  }
}
function navigate(view: string): void {
  motion.cancel();
  detailPopover.close();
  const wasProbe = probeView();
  activeView = view;
  updateHistoryBasisControl();
  unit = pageUnits[probeView() ? 'probes' : 'overview'];
  el<HTMLSelectElement>('unit').value = unit;
  updateFilterDisclosure();
  for (const id of ['overview', 'settings', 'provider']) show(`${id}-view`, id === view || (id === 'overview' && probeView()));
  for (const nav of document.querySelectorAll<HTMLButtonElement>('.nav-item')) { const active = nav.dataset.view === view; nav.classList.toggle('active', active); if (active) nav.setAttribute('aria-current', 'page'); else nav.removeAttribute('aria-current'); }
  put('page-name', ({ overview: '流量统计', probes: '探测流量', settings: '采集与设置', provider: '导入记录' } as Record<string, string>)[view]);
  if (wasProbe !== probeView()) {
    chooseSource(probeView() ? '' : statisticsSource);
    el<HTMLButtonElement>('export-button').disabled = expired || !ready;
  }
  if (!statisticsVisible()) { refreshController?.abort(); refreshController = null; setHistoryBusy(false); nodesController?.abort(); nodesController = null; }
  if (ready && !statisticsVisible()) void loadTimeZones();
  if (ready && view === 'settings') void retention.load();
  if (ready) void refresh(true, true);
  if (view === 'provider' && ready) void loadBatches();
}
async function loadBatches(): Promise<void> {
  const revision = ++batchesRevision;
  try {
    const [batches, features] = await Promise.all([api<ImportBatch[]>('/api/imports'),
      api<{ trackingAvailable: boolean; upgradeAvailable: boolean }>('/api/imports/features')]);
    if (expired || revision !== batchesRevision) return;
    lastBatchList = batches;
    trackingFeatures = { trackingAvailable: features.trackingAvailable === true, upgradeAvailable: features.upgradeAvailable === true };
    put('import-tracking-status', trackingFeatures.trackingAvailable ? '批次引用已启用。旧批次的未知引用不补造，仍不可撤销。'
      : '批次引用尚未启用或不可用。升级需 Host 原生最终确认，先备份旧库；不会自动升级。');
    renderBatches(); updateProviderControls();
  } catch (error) { if (!expired && revision === batchesRevision) put('import-result', errorText(error)); }
}
function renderBatches(): void {
  const body = el('import-batches'); body.replaceChildren();
  if (!lastBatchList.length) { const row = element('tr'), cell = element('td', '尚未导入服务商账单。本机自动采集无需导入 CSV。', 'empty-state'); cell.colSpan = 7; row.append(cell); body.append(row); }
  for (const batch of lastBatchList) {
    const row = element('tr'), billed = element('td', undefined, 'numeric');
    const amount = element('button', formatProviderBytes(batch.billedBytes, unit), 'traffic-amount');
    amount.type = 'button'; amount.title = exactProviderBytes(batch.billedBytes);
    amount.addEventListener('click', () => showExactValue(amount.title));
    billed.append(amount, element('small', exactProviderBytes(batch.billedBytes), 'sr-only'));
    const source = element('td'), group = element('div', '', 'batch-source'), view = element('button', '查看来源统计 →', 'text-button');
    view.type = 'button'; view.setAttribute('aria-label', `按当前日期范围查看来源 ${batch.source} 的统计`);
    view.addEventListener('click', async () => {
      try {
        await loadSources(); chooseSource(batch.source);
        navigate('overview');
      } catch (error) { formResult('import-result', errorText(error), true); }
    });
    group.append(element('span', batch.source), view); source.append(group);
    const file = element('td', `记录：${batch.fileRowCount == null ? '未知' : batch.fileRowCount.toLocaleString('zh-CN')}\n原始量：${batch.fileRawBytes == null ? '未知' : exactBytes(batch.fileRawBytes)}\n计费量：${batch.fileBilledBytes == null ? '未知' : exactProviderBytes(batch.fileBilledBytes)}`, 'batch-file-meta');
    const action = element('td');
    if (batch.referencesComplete && trackingFeatures.trackingAvailable) {
      const preview = element('button', '预览撤销', 'button small secondary');
      preview.type = 'button'; preview.dataset.revokePreview = 'true'; preview.disabled = expired || providerBusy;
      preview.addEventListener('click', () => { void previewRevoke(batch); }); action.append(preview);
    } else action.append(element('span', '引用未知，不可撤销', 'muted'));
    row.append(source, element('td', String(batch.rowCount)), element('td', formatBytes(batch.rawBytes, unit), 'numeric'), billed, element('td', timestamp(batch.importedAt || null, settings.timeZoneId)), file, action); body.append(row);
  }
}
function chooseSource(source: string): void {
  nodesController?.abort(); nodesController = null; nodesContext = ''; nodeCatalog = null;
  statisticsSource = source; el<HTMLSelectElement>('statistics-source').value = source;
  if (!source) comparison = false;
  el<HTMLInputElement>('compare-toggle').checked = comparison;
  const select = el<HTMLSelectElement>('bucket');
  const options: [Bucket, string][] = comparison ? [['hour', '按小时'], ['day', '按日'], ['week', '按周'], ['month', '按月']] :
    [['hour', '按小时'], ['day', '按日'], ['week', '按周'], ['month', '按月'], ['year', '按年']];
  if (!options.some(([value]) => value === bucket)) bucket = period === 'day' ? 'hour' : period === 'year' ? 'month' : 'day';
  select.replaceChildren(...options.map(([value, label]) => { const option = element('option', label); option.value = value; return option; }));
  select.value = bucket;
  nodeKey = ''; page = 0; latestHistory = null; latestProvider = null; latestComparison = null; statisticLabels();
  comparisonBucketPage = 0; comparisonBucketCount = 0;
  comparisonNodePage = 0; comparisonNodeCount = 0;
  put('comparison-node-page', '正在读取…');
  el<HTMLButtonElement>('comparison-node-previous').disabled = true;
  el<HTMLButtonElement>('comparison-node-next').disabled = true;
  put('comparison-bucket-page', '正在读取…');
  el<HTMLButtonElement>('comparison-bucket-previous').disabled = true;
  el<HTMLButtonElement>('comparison-bucket-next').disabled = true;
  const allNodes = element('option', aggregateHistory() ? '全部范围' : '全部节点'); allNodes.value = '';
  el<HTMLSelectElement>('node-filter').replaceChildren(allNodes);
  for (const id of ['total-value', 'total-exact', 'upload-value', 'upload-exact', 'download-value', 'download-exact', 'node-count']) put(id, '—');
  for (const id of ['records', 'ranking', 'chart']) el(id).replaceChildren();
  for (const id of ['comparison-nodes', 'comparison-buckets', 'comparison-chart', 'comparison-nodes-shares', 'comparison-buckets-shares']) el(id).replaceChildren();
  for (const id of ['local', 'raw', 'billed']) { put(`comparison-${id}`, '—'); put(`comparison-${id}-exact`, '正在读取…'); }
  pagination(0); put('chart-scale', ''); hideGapDetails();
  put('quality-notice', '正在读取所选来源…'); put('quality-summary', '正在读取所选来源…');
  if (probeView()) put('probe-coverage', '正在读取所选探测维度及节点的历史起点…');
}
function renderImportPreview(preview: ImportPreview, source: string, zone: string): void {
  const target = el('preview-details'); target.replaceChildren();
  target.append(element('p', `来源：${source}`, 'preview-source'));
  const counts = element('div', '', 'preview-counts');
  for (const [label, count] of [['文件记录：', preview.rowCount], ['本次新增：', preview.newRowCount], ['跳过已存在：', preview.skippedRowCount]] as const) {
    const item = element('div', '', 'preview-count');
    item.append(element('span', label), element('strong', `${count.toLocaleString('zh-CN')} 条`)); counts.append(item);
  }
  const meta = element('dl', '', 'preview-meta');
  for (const [label, formatted, precise] of [
    ['新增原始量：', formatBytes(preview.newRawBytes, unit), exactBytes(preview.newRawBytes)],
    ['新增计费量：', formatProviderBytes(preview.newBilledBytes, unit), exactProviderBytes(preview.newBilledBytes)],
    ['文件原始量：', formatBytes(preview.rawBytes, unit), exactBytes(preview.rawBytes)],
    ['文件计费量：', formatProviderBytes(preview.billedBytes, unit), exactProviderBytes(preview.billedBytes)],
    ['最早记录：', timestamp(preview.firstTime, zone), ''], ['最晚记录：', timestamp(preview.lastTime, zone), '']]) {
    const description = element('dd');
    if (precise) {
      const amount = element('button', formatted, 'traffic-amount'); amount.type = 'button'; amount.title = precise;
      amount.addEventListener('click', () => showExactValue(precise));
      description.append(amount, element('span', precise, 'sr-only'));
    } else description.textContent = formatted;
    meta.append(element('dt', label), description);
  }
  target.append(counts, meta);
  show('import-preview-placeholder', false);
}
function invalidateRevoke(): void {
  revokeRevision++; revokeController?.abort(); revokeController = null; revokeRequest = null;
  show('revoke-preview', false); el('revoke-details').replaceChildren();
  el<HTMLButtonElement>('confirm-revoke').disabled = true;
}
function invalidateImport(): void {
  importRevision++; importRequest = null; importFile = null; importArchiveRequested = false;
  archiveRevision++; archiveFile = null; show('archive-original', false); put('archive-result', '');
  show('import-preview', false); show('import-preview-placeholder', true); put('import-result', '');
  invalidateRevoke();
}
function updateProviderControls(): void {
  el<HTMLButtonElement>('enable-import-tracking').disabled = !ready || expired || providerBusy || !trackingFeatures.upgradeAvailable || trackingFeatures.trackingAvailable;
  el<HTMLButtonElement>('preview-import').disabled = !ready || expired || providerBusy;
  el<HTMLButtonElement>('commit-import').disabled = !ready || expired || providerBusy || !importRequest;
  el<HTMLButtonElement>('confirm-revoke').disabled = !ready || expired || providerBusy || !revokeRequest?.canRevoke;
  el<HTMLButtonElement>('cancel-revoke').disabled = expired || providerBusy;
  el<HTMLButtonElement>('save-original-csv').disabled = expired || archiveBusy || !archiveFile;
  for (const id of ['provider-source', 'import-zone', 'csv-file', 'archive-csv'])
    el<HTMLInputElement | HTMLSelectElement>(id).disabled = expired || providerBusy;
  for (const button of document.querySelectorAll<HTMLButtonElement>('[data-revoke-preview]')) button.disabled = expired || providerBusy;
}
async function refreshProviderData(): Promise<void> {
  await loadBatches(); await loadSources();
  nodesContext = ''; nodeCatalog = null; latestProvider = null; latestComparison = null;
  await refresh(true, true);
}
async function previewRevoke(batch: ImportBatch): Promise<void> {
  if (expired || providerBusy || !batch.referencesComplete || !trackingFeatures.trackingAvailable) return;
  invalidateImport(); const revision = revokeRevision, controller = new AbortController(); revokeController = controller;
  formResult('revoke-result', '正在只读预览撤销影响…');
  try {
    const result = await api<ProviderRevokePreview>('/api/imports/revoke-preview', {
      method: 'POST', body: JSON.stringify({ source: batch.source, hash: batch.hash }), signal: controller.signal
    });
    if (expired || revision !== revokeRevision) return;
    const complete = [result.rowCount, result.deletedRowCount, result.retainedRowCount, result.deletedRawBytes,
      result.deletedBilledBytes, result.retainedRawBytes, result.retainedBilledBytes].every(value => value != null);
    revokeRequest = result.canRevoke && complete && result.token ? result : null;
    const details = el('revoke-details'); details.replaceChildren();
    const count = (value: number | null): string => value == null ? '未知' : value.toLocaleString('zh-CN');
    for (const text of [`来源：${result.source}`, `文件摘要：${result.hash}`, `本批引用 ${count(result.rowCount)} 条；将删除 ${count(result.deletedRowCount)} 条，保留共享记录 ${count(result.retainedRowCount)} 条。`,
      `将删除原始量：${result.deletedRawBytes == null ? '未知' : exactBytes(result.deletedRawBytes)}；计费量：${result.deletedBilledBytes == null ? '未知' : exactProviderBytes(result.deletedBilledBytes)}`,
      `保留原始量：${result.retainedRawBytes == null ? '未知' : exactBytes(result.retainedRawBytes)}；计费量：${result.retainedBilledBytes == null ? '未知' : exactProviderBytes(result.retainedBilledBytes)}`])
      details.append(element('p', text));
    show('revoke-preview', true);
    formResult('revoke-result', revokeRequest ? '仅预览，尚未撤销。核对后再确认；已归档的原 CSV 不会删除。' : result.reason || '引用不完整或影响未知，不能撤销。', !revokeRequest);
    updateProviderControls();
  } catch (error) { if (revision === revokeRevision && !expired) formResult('revoke-result', `${errorText(error)} 请重新预览。`, true); }
  finally { if (revokeController === controller) revokeController = null; }
}
function formResult(id: string, value: string, isError = false): void { put(id, value); el(id).classList.toggle('error', isError); }

for (const button of document.querySelectorAll<HTMLButtonElement>('[data-view]')) button.addEventListener('click', () => navigate(button.dataset.view!));
document.querySelector('.brand')?.addEventListener('click', event => { event.preventDefault(); navigate('overview'); });
for (const button of document.querySelectorAll<HTMLButtonElement>('[data-period]')) button.addEventListener('click', () => selectPeriod(button.dataset.period as Period));
el('refresh-note').addEventListener('click', () => { if (!refreshController) void refresh(true, true); });
el('custom-range').addEventListener('submit', event => { event.preventDefault(); selectRange(); });
el('gap-details').addEventListener('toggle', renderGapDetails);
el('previous-period').addEventListener('click', () => { if (period !== 'custom') { anchor = shiftAnchor(period, anchor, -1); selectRange(); } });
el('next-period').addEventListener('click', () => { if (period !== 'custom') { anchor = shiftAnchor(period, anchor, 1); selectRange(); } });
el('today-button').addEventListener('click', () => { anchor = dateInZone(new Date(), settings.timeZoneId); if (period === 'custom') selectPeriod('day'); else selectRange(); });
el('node-filter').addEventListener('change', () => { nodeKey = el<HTMLSelectElement>('node-filter').value; page = 0; void refresh(true); });
el('bucket').addEventListener('change', () => { bucket = el<HTMLSelectElement>('bucket').value as Bucket; page = 0; void refresh(true); });
el('unit').addEventListener('change', () => {
  detailPopover.close();
  unit = el<HTMLSelectElement>('unit').value as Unit;
  const view = probeView() ? 'probes' : 'overview';
  pageUnits[view] = unit;
  try { localStorage.setItem(`v2rayn-monitor-unit-${view}`, unit); } catch { /* Session-only preference. */ }
  if (latestHistory) renderHistory(latestHistory);
  if (latestProvider) renderProviderHistory(latestProvider);
  if (latestComparison) renderComparison(latestComparison.local, latestComparison.provider);
  if (latestStatus) renderStatus(latestStatus);
  renderBatches();
});
el('previous-page').addEventListener('click', () => { if (page > 0) { page--; void refresh(true); } });
el('next-page').addEventListener('click', () => { if ((page + 1) * pageSize < (latestProvider?.recordCount ?? latestHistory?.recordCount ?? 0)) { page++; void refresh(true); } });
el('filter-disclosure').addEventListener('click', () => {
  const control = el('filter-disclosure');
  motion.disclose(el('filter-extra'), control, control.getAttribute('aria-expanded') !== 'true');
});
function updateFilterDisclosure(): void {
  const option = (id: string): string => el<HTMLSelectElement>(id).selectedOptions[0]?.textContent ?? '';
  const dimension = !probeView() && !statisticsSource && historyBasis !== 'local_proxy' ? ` · ${historyBasisLabels[historyBasis]}` : '';
  put('filter-disclosure', `更多筛选${dimension} · ${option('node-filter')} · ${option('bucket')} · ${unit}`);
}
for (const id of ['node-filter', 'bucket', 'unit']) el(id).addEventListener('change', updateFilterDisclosure);
el('comparison-node-sort').addEventListener('change', () => {
  comparisonNodePage = 0;
  detailPopover.close();
  motion.reorder(el('comparison-nodes'), () => {
    if (latestComparison) renderComparison(latestComparison.local, latestComparison.provider);
  });
});
for (const button of document.querySelectorAll<HTMLButtonElement>('[data-comparison-mode]')) {
  button.addEventListener('click', () => {
    const section = button.dataset.comparisonSection === 'nodes' ? 'nodes' : 'buckets';
    comparisonModes[section] = button.dataset.comparisonMode === 'share' ? 'share' : 'list';
    detailPopover.close();
    const panel = el(`comparison-${section}-list`).closest<HTMLElement>('.comparison-panel')!;
    motion.crossfade(panel, () => {
      if (latestComparison) renderComparison(latestComparison.local, latestComparison.provider);
    });
  });
}
function changeComparisonNodePage(offset: number): void {
  const next = comparisonNodePage + offset;
  if (!latestComparison || next < 0 || next * pageSize >= comparisonNodeCount) return;
  comparisonNodePage = next;
  detailPopover.close();
  renderComparison(latestComparison.local, latestComparison.provider);
  el('comparison-nodes-list').querySelector('.table-scroll')!.scrollTop = 0;
}
el('comparison-node-previous').addEventListener('click', () => changeComparisonNodePage(-1));
el('comparison-node-next').addEventListener('click', () => changeComparisonNodePage(1));
el('comparison-bucket-previous').addEventListener('click', () => {
  if (latestComparison && comparisonBucketPage > 0) { comparisonBucketPage--; renderComparison(latestComparison.local, latestComparison.provider); }
});
el('comparison-bucket-next').addEventListener('click', () => {
  if (latestComparison && (comparisonBucketPage + 1) * pageSize < comparisonBucketCount) { comparisonBucketPage++; renderComparison(latestComparison.local, latestComparison.provider); }
});
el('statistics-source').addEventListener('change', () => {
  chooseSource(el<HTMLSelectElement>('statistics-source').value);
  void refresh(true);
});
el('probe-basis').addEventListener('change', () => {
  probeBasis = el<HTMLSelectElement>('probe-basis').value;
  chooseSource(''); void refresh(true);
});
el('history-basis').addEventListener('change', () => {
  const basis = el<HTMLSelectElement>('history-basis').value;
  if (basis === historyBasis || !latestStatus?.historyBases?.includes(basis)) return;
  historyBasis = basis;
  chooseSource(''); void refresh(true);
});
el('provider-metric').addEventListener('change', () => {
  providerMetric = el<HTMLSelectElement>('provider-metric').value as 'raw' | 'billed';
  comparisonNodePage = 0;
  if (latestProvider) renderProviderHistory(latestProvider);
  if (latestComparison) renderComparison(latestComparison.local, latestComparison.provider);
});
for (const button of document.querySelectorAll<HTMLButtonElement>('[data-ranking-mode]')) {
  button.addEventListener('click', () => {
    detailPopover.close();
    rankingMode = button.dataset.rankingMode === 'share' ? 'share' : 'ranking';
    for (const peer of document.querySelectorAll<HTMLButtonElement>('[data-ranking-mode]')) {
      const selected = peer.dataset.rankingMode === rankingMode;
      peer.classList.toggle('selected', selected);
      peer.setAttribute('aria-pressed', String(selected));
    }
    motion.crossfade(el('ranking'), () => {
      if (latestHistory) renderHistory(latestHistory);
      else if (latestProvider) renderProviderHistory(latestProvider);
    });
  });
}
el('compare-toggle').addEventListener('change', () => {
  comparison = el<HTMLInputElement>('compare-toggle').checked && statisticsSource !== '';
  chooseSource(statisticsSource); void refresh(true);
});
el('copy-exact-value').addEventListener('click', async () => {
  try { await navigator.clipboard.writeText(el('exact-value-text').textContent ?? ''); put('copy-value-result', '已复制'); }
  catch { put('copy-value-result', '复制未完成，可选中文本复制'); }
});
for (const button of document.querySelectorAll<HTMLButtonElement>('[data-exact]')) {
  button.addEventListener('pointerenter', () => { button.title = el(button.dataset.exact!).textContent ?? ''; });
  button.addEventListener('click', () => showExactValue(el(button.dataset.exact!).textContent ?? ''));
}
el('check-core-capabilities').addEventListener('click', () => { void checkCoreCapabilities(); });
el('prepare-core-install').addEventListener('click', () => { void prepareCoreAction('install'); });
el('prepare-core-restore').addEventListener('click', () => { void prepareCoreAction('restore'); });
el('prepare-core-sidecar').addEventListener('click', () => { void prepareCoreAction('prepare-sidecar'); });
el('apply-core-sidecar').addEventListener('click', () => { void prepareCoreAction('apply-sidecar'); });
el('restore-core-sidecar').addEventListener('click', () => { void prepareCoreAction('restore-sidecar'); });
el('verify-core-runtime').addEventListener('click', () => { void prepareCoreAction('verify-runtime'); });
for (const event of ['input', 'change']) el('v2rayn-path').addEventListener(event, () => {
  invalidateCoreCapabilities();
  invalidateCoreAction('目录已修改，旧操作结果已清除。请保存设置后再发起操作；若有待确认操作，请先核对 Host。');
});
el('time-zone').addEventListener('change', () => invalidateCoreAction('设置已修改，旧操作结果已清除。请保存设置后再发起操作。'));
el('core-action-component').addEventListener('change', () => invalidateCoreAction());
el('core-restore-operation').addEventListener('input', () => invalidateCoreAction(undefined, false));
el('settings-form').addEventListener('submit', async event => {
  event.preventDefault();
  if (coreActionController) { formResult('settings-result', '请先完成或取消 Host 中的配套核心确认，操作结束后再保存设置。', true); return; }
  const button = el<HTMLButtonElement>('save-settings'); button.disabled = true; formResult('settings-result', '正在保存…');
  savingSettings = true; invalidateCoreCapabilities('正在保存设置，保存后请重新检查配套核心。');
  invalidateCoreAction('设置保存后请重新确认目标，再明确发起安装或恢复。');
  try {
    const next = { ...settings, v2rayNPath: el<HTMLInputElement>('v2rayn-path').value.trim(), timeZoneId: el<HTMLSelectElement>('time-zone').value };
    // Validate that the chosen IANA timezone can be interpreted before persisting it.
    dateInZone(new Date(), next.timeZoneId);
    await post('/api/settings', next); settings = next; anchor = dateInZone(new Date(), settings.timeZoneId);
    el<HTMLSelectElement>('import-zone').value = settings.timeZoneId; invalidateImport();
    updateRange(); page = 0; void refresh(true, true);
    formResult('settings-result', '设置已保存，采集器将重新检查连接。');
  } catch (error) { formResult('settings-result', errorText(error), true); } finally {
    savingSettings = false; button.disabled = expired;
    if (!expired) invalidateCoreCapabilities();
  }
});
el('export-button').addEventListener('click', async () => {
  const button = el<HTMLButtonElement>('export-button'); button.disabled = true;
  try {
    const fileBasis = !statisticsSource && !probeView() && historyBasis !== 'local_proxy' ? `-${historyBasis}` : '';
    const filename = `v2rayN-${statisticsSource ? 'provider' : 'local'}${fileBasis}-${range.from}-${range.through}.csv`;
    const response = await fetch(`${statisticsSource ? '/api/provider/export' : '/api/export'}?${query()}`, { credentials: 'same-origin', cache: 'no-store', headers: { 'x-monitor-request': '1' } });
    if (response.status === 401 || response.status === 403) { expireSession(); return; }
    if (!response.ok) { const error = await response.json().catch(() => null) as { error?: string } | null; throw new Error(error?.error || `导出失败（${response.status}）。`); }
    const blob = await response.blob(), url = URL.createObjectURL(blob), link = element('a');
    link.href = url; link.download = filename; document.body.append(link); link.click(); link.remove(); setTimeout(() => URL.revokeObjectURL(url), 1000);
  } catch (error) { fail(errorText(error)); } finally { button.disabled = expired; }
});
for (const id of ['provider-source', 'import-zone', 'csv-file', 'archive-csv']) el(id).addEventListener('change', invalidateImport);
el('provider-source').addEventListener('input', invalidateImport);
el('import-form').addEventListener('submit', async event => {
  event.preventDefault(); if (expired || providerBusy) return;
  invalidateImport(); const revision = importRevision; const button = el<HTMLButtonElement>('preview-import'); button.disabled = true; formResult('import-result', '正在校验文件…');
  try {
    const file = el<HTMLInputElement>('csv-file').files?.[0]; if (!file) throw new Error('请先选择 CSV 文件。');
    if (file.size > 4_000_000) throw new Error('CSV 文件超过 4 MB，请使用较小的导出文件。');
    const request = { source: el<HTMLInputElement>('provider-source').value.trim(), timeZoneId: el<HTMLSelectElement>('import-zone').value, csv: await file.text() };
    if (!request.source) throw new Error('请填写来源名称。');
    const preview = await post<ImportPreview>('/api/imports/preview', request);
    if (revision !== importRevision) return;
    importRequest = preview.duplicate || preview.warnings.length ? null : request;
    importFile = file; importArchiveRequested = el<HTMLInputElement>('archive-csv').checked;
    renderImportPreview(preview, request.source, request.timeZoneId);
    el('import-warnings').replaceChildren(...(preview.warnings || []).map(warning => element('li', warning)));
    show('import-preview', true); el<HTMLButtonElement>('commit-import').disabled = preview.duplicate || preview.warnings.length > 0;
    formResult('import-result', preview.duplicate ? '全部记录已存在，不会重复记账。' : preview.warnings.length ?
      '发现计费记录冲突，请核对后重新预览；本批不会导入。' : preview.newRowCount === 0
        ? '预览完成。文件记录已被覆盖，但可新增本批引用，不重复记账；请核对后确认导入。' : '预览完成。请核对来源、时区和新增记录后确认导入。');
  } catch (error) { if (revision === importRevision) formResult('import-result', errorText(error), true); } finally { button.disabled = expired; }
});
el('commit-import').addEventListener('click', async () => {
  if (!importRequest || providerBusy || expired) return;
  invalidateRevoke();
  const request = importRequest, file = importFile, archive = importArchiveRequested;
  const revision = importRevision;
  providerBusy = true; updateProviderControls();
    try {
      const result = await post<ImportPreview>('/api/imports/commit', request);
      if (expired || revision !== importRevision) return;
      invalidateImport();
      formResult('import-result', `导入完成：新增 ${result.newRowCount.toLocaleString('zh-CN')} 条，跳过 ${result.skippedRowCount.toLocaleString('zh-CN')} 条。${result.duplicate ?
        '全部记录已存在，未新增批次。' : `新增原始量 ${exactBytes(result.newRawBytes)}，新增计费量 ${exactProviderBytes(result.newBilledBytes)}。${result.newRowCount === 0 ? '已保存批次引用，未新增流量记录。' : '已保存到独立服务商账本。'}`}可在统计来源中选择查看节点历史。`);
      if (archive && file) { archiveFile = file; show('archive-original', true); put('archive-result', '原 CSV 尚未保存，请点击另存。'); }
      await refreshProviderData();
    }
  catch (error) { if (!expired) formResult('import-result', errorText(error), true); }
  finally { providerBusy = false; updateProviderControls(); }
});
el('cancel-revoke').addEventListener('click', () => { invalidateRevoke(); put('revoke-result', '已取消预览，未撤销批次。'); });
el('confirm-revoke').addEventListener('click', async () => {
  if (expired || providerBusy || !revokeRequest) return;
  const request = revokeRequest; invalidateImport(); const revision = revokeRevision;
  providerBusy = true; updateProviderControls(); formResult('revoke-result', '正在撤销已确认的批次引用…');
  try {
    await post('/api/imports/revoke', { source: request.source, hash: request.hash, token: request.token });
    if (expired || revision !== revokeRevision) return;
    formResult('revoke-result', '批次已撤销，共享记录按预览保留。已归档的原 CSV 未删除。');
    await refreshProviderData();
  } catch (error) {
    if (!expired && revision === revokeRevision) formResult('revoke-result', `${errorText(error)} 请重新预览后再确认。`, true);
  } finally { providerBusy = false; updateProviderControls(); }
});
el('enable-import-tracking').addEventListener('click', async () => {
  if (expired || providerBusy || !trackingFeatures.upgradeAvailable || trackingFeatures.trackingAvailable) return;
  invalidateImport(); providerBusy = true; updateProviderControls();
  formResult('tracking-result', '等待 Host 原生确认：先备份旧服务商账本，再启用批次引用…');
  try {
    const result = await api<{ state: string; backupPath?: string; preservedBatches?: number; preservedRecords?: number }>('/api/imports/enable-tracking', { method: 'POST', body: '{}' }, 390000);
    if (expired) return;
    const labels: Record<string, string> = { Enabled: '批次引用已启用。', AlreadyEnabled: '批次引用已启用，无需重复升级。', Cancelled: '已取消升级。', Unavailable: '当前环境不提供升级入口。', Busy: '账本正在使用，请稍后明确重试。', Failed: '升级失败，请核对 Host 提示。' };
    formResult('tracking-result', (labels[result.state] ?? '升级结果未知，请核对 Host。') +
      (result.backupPath ? `\n备份：${result.backupPath}` : '') +
      (result.preservedBatches == null ? '' : `\n保留批次：${result.preservedBatches.toLocaleString('zh-CN')}`) +
      (result.preservedRecords == null ? '' : `；保留记录：${result.preservedRecords.toLocaleString('zh-CN')}`));
    await loadBatches();
  } catch (error) { if (!expired) formResult('tracking-result', errorText(error), true); }
  finally { providerBusy = false; updateProviderControls(); }
});
type CsvWritable = { write(data: Blob): Promise<void>; close(): Promise<void>; abort?(): Promise<void> };
type CsvSaveWindow = Window & { showSaveFilePicker?: (options: { suggestedName: string; types: { description: string; accept: Record<string, string[]> }[] }) => Promise<{ createWritable(): Promise<CsvWritable> }> };
el('save-original-csv').addEventListener('click', async () => {
  const file = archiveFile, revision = archiveRevision;
  if (!file || expired || archiveBusy) return;
  const picker = (window as CsvSaveWindow).showSaveFilePicker;
  if (!picker) { formResult('archive-result', '此浏览器不支持原位归档，原 CSV 未保存；已导入账本不受影响。', true); return; }
  archiveBusy = true;
  const button = el<HTMLButtonElement>('save-original-csv'); button.disabled = true;
  let writable: CsvWritable | undefined;
  try {
    const handle = await picker.call(window, { suggestedName: file.name || 'original.csv', types: [{ description: 'CSV', accept: { 'text/csv': ['.csv'] } }] });
    writable = await handle.createWritable(); await writable.write(file); await writable.close();
    if (!expired && revision === archiveRevision) formResult('archive-result', '原 CSV 已保存，保留原始字节及 BOM。');
  } catch (error) {
    try { await writable?.abort?.(); } catch { /* Preserve the original write/cancel outcome. */ }
    if (!expired && revision === archiveRevision) formResult('archive-result', `原 CSV 未保存；已导入账本不受影响。${errorText(error)}`, true);
  } finally { archiveBusy = false; updateProviderControls(); }
});
el('seed-demo').addEventListener('click', async () => {
  const button = el<HTMLButtonElement>('seed-demo'); button.disabled = true;
  try { await post('/api/demo', {}); put('demo-result', '已生成合成记录，可在「统计」页查看。'); nodesContext = ''; await refresh(true, true); }
  catch (error) { put('demo-result', errorText(error)); } finally { button.disabled = expired; }
});
window.addEventListener('pagehide', pauseRefresh);
function resumeRefresh(): void {
  // Back/forward cache restoration can emit both pageshow and visibilitychange.
  // Share the pending read and start a fresh interval, even after a long pause.
  if (expired || !ready || document.hidden || !range || refreshController) return;
  scheduleRefresh();
  void refresh(true, true);
}
window.addEventListener('pageshow', event => { if (event.persisted) resumeRefresh(); });
let resizePending = false;
window.addEventListener('resize', () => {
  if (resizePending) return;
  resizePending = true;
  requestAnimationFrame(() => {
    resizePending = false;
    if (latestComparison) renderComparison(latestComparison.local, latestComparison.provider);
    else if (latestProvider) renderProviderHistory(latestProvider); else if (latestHistory) renderChart(latestHistory);
  });
});
document.addEventListener('visibilitychange', () => {
  if (document.hidden) pauseRefresh();
  else resumeRefresh();
});

type TimeZoneOption = { id: string; name: string };
let zoneListState: 'idle' | 'loading' | 'loaded' = 'idle';

function populateTimeZones(zones: TimeZoneOption[], notice?: string): void {
  for (const id of ['time-zone', 'import-zone']) {
    const select = el<HTMLSelectElement>(id);
    const selected = select.value || settings.timeZoneId;
    const options = zones.map(zone => new Option(`${zone.name} · ${zone.id}`, zone.id));
    if (!zones.some(zone => zone.id === selected)) options.unshift(new Option(selected, selected));
    if (notice) options.push(Object.assign(new Option(notice, ''), { disabled: true }));
    select.replaceChildren(...options);
    select.value = selected;
  }
}

// The dashboard only needs the saved zone. Enumerating all system zones can
// take longer than the first history query, so defer it to the two editors.
async function loadTimeZones(): Promise<void> {
  if (expired || zoneListState !== 'idle') return;
  zoneListState = 'loading';
  populateTimeZones([], '正在加载其他时区…');
  try {
    const zones = await api<TimeZoneOption[]>('/api/timezones');
    if (expired) return;
    const valid = zones.filter(zone => { try { dateInZone(new Date(), zone.id); return true; } catch { return false; } });
    populateTimeZones(valid);
    zoneListState = 'loaded';
  } catch {
    zoneListState = 'idle';
    if (!expired) populateTimeZones([], '时区列表加载失败，重新进入此页重试');
  }
}

async function start(): Promise<void> {
  // A launch credential is used once, kept out of storage, and removed before any async work.
  const token = location.hash.slice(1); history.replaceState(null, '', location.pathname + location.search);
  try {
    if (token) await post('/api/session', { token });
    settings = await api<Settings>('/api/settings');
    dateInZone(new Date(), settings.timeZoneId);
    el<HTMLInputElement>('v2rayn-path').value = settings.v2rayNPath || '';
    populateTimeZones([]);
    ready = true; for (const id of writeControls) el<HTMLButtonElement>(id).disabled = false;
    updateCoreControls();
    updateProviderControls();
    if (!statisticsVisible()) void loadTimeZones();
    if (activeView === 'settings') void retention.load();
    anchor = dateInZone(new Date(), settings.timeZoneId); updateRange(); show('demo-notice', settings.demo); show('demo-controls', settings.demo);
    scheduleRefresh(); await refresh(true, true);
    await loadSources();
    if (activeView === 'provider') await loadBatches();
  } catch (error) { if (!expired) fail(`无法连接本机采集器。${errorText(error)} 请确认托盘仍在运行，并从托盘重新打开页面。`); }
}
void start();

