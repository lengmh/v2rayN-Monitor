interface Policy { enabled: boolean; maxMiB: number; keepDays: number; hour: number }
interface Preview {
  usage: { usedBytes: number; freeBytes: number; incremental: boolean; overLimit: boolean };
  today: string; oldestDay: string | null; keepFrom: string | null; wouldDelete: boolean;
}
interface Snapshot { preview: Preview; timeZoneId: string }
interface Status extends Snapshot {
  policy: Policy; revision: string; running: boolean; error: string | null;
  removedThrough: string | null; checkedAt: string | null;
  last: { days: number; after: { overLimit: boolean } } | null;
}

export function setupRetention(api: <T>(path: string, options?: RequestInit) => Promise<T>) {
  const find = <T extends HTMLElement = HTMLElement>(name: string) => document.getElementById('retention-' + name) as T;
  const fields = find<HTMLFieldSetElement>('fields'), form = find<HTMLFormElement>('form');
  const enabled = find<HTMLInputElement>('enabled'), confirm = find<HTMLInputElement>('confirm');
  const size = find<HTMLInputElement>('size'), days = find<HTMLInputElement>('days'), hour = find<HTMLInputElement>('hour');
  const save = find<HTMLButtonElement>('save'), preview = find<HTMLButtonElement>('preview');
  const result = find('result'), message = find('preview-text'), reload = find('reload');
  const path = '/api/retention';
  let status: Status | undefined;
  let approved = '', expired = false, sequence = 0, poll = 0;
  function policy(): Policy {
    return { enabled: enabled.checked, maxMiB: size.valueAsNumber, keepDays: days.valueAsNumber, hour: hour.valueAsNumber };
  }
  function update() {
    const valid = approved === JSON.stringify(policy());
    find('confirm-row').hidden = !enabled.checked || !valid;
    preview.disabled = !enabled.checked || !!status?.running;
    save.disabled = !status || expired || (enabled.checked && (!valid || !confirm.checked || status.running));
    save.textContent = enabled.checked ? '保存并立即检查' : '保存并停用';
  }
  function reset() {
    approved = '';
    confirm.checked = false;
    message.textContent = '';
    update();
  }
  function fail(error: unknown) {
    fields.disabled = true;
    result.textContent = error instanceof Error ? error.message : '读取清理策略失败。';
    result.classList.add('error');
    reload.hidden = expired;
  }
  async function load(saved = false): Promise<void> {
    if (expired) return;
    clearTimeout(poll);
    const id = ++sequence;
    fields.disabled = true;
    reload.hidden = true;
    try {
      const data = await api<Status>(path);
      if (expired || id !== sequence) return;
      if (!data?.policy || !data.preview) throw new Error('本机服务未提供历史清理策略。');
      status = data;
      const { usage, oldestDay } = data.preview;
      const mib = (bytes: number) => (bytes / 1048576).toFixed(1) + ' MiB';
      find('usage').textContent = `已用 ${mib(usage.usedBytes)} · 可复用 ${mib(usage.freeBytes)} · ${oldestDay ? '最早记录 ' + oldestDay : '暂无可清理历史'} · ${data.timeZoneId}。按有效页计算，不含临时日志。${usage.incremental ? '空闲页分批归还磁盘。' : '空闲页留待复用，文件可能不会缩小。'}`;
      enabled.checked = data.policy.enabled;
      size.value = String(data.policy.maxMiB);
      days.value = String(data.policy.keepDays);
      hour.value = String(data.policy.hour);
      fields.disabled = false;
      reset();
      result.classList.toggle('error', !!data.error);
      const last = data.checkedAt && data.last ? `上次检查 ${new Date(data.checkedAt).toLocaleString('zh-CN', { timeZone: data.timeZoneId })}，清理 ${data.last.days} 天。` : '';
      result.textContent = data.error || (data.running ? '正在按天清理，可取消勾选并保存以停止。' :
        (saved ? '已保存。' : '') + (data.policy.enabled ? '自动清理已启用。' : '自动清理已停用。') + last +
        (data.removedThrough ? `已清理至 ${data.removedThrough}（含）。` : '') +
        (data.policy.enabled && data.last?.after.overLimit ? '仍超出上限，当天或受保护的数据已保留。' : ''));
      if (data.running) poll = window.setTimeout(() => void load(saved), 1500);
    } catch (error) { if (id === sequence) fail(error); }
  }
  for (const field of [enabled, size, days, hour]) {
    field.addEventListener('input', () => { clearTimeout(poll); reset(); });
    field.addEventListener('change', reset);
  }
  confirm.addEventListener('change', update);
  reload.addEventListener('click', () => void load());
  preview.addEventListener('click', async () => {
    if (!status || expired || !form.reportValidity()) return;
    reset();
    const body = JSON.stringify(policy());
    if (days.valueAsNumber === 0 && size.valueAsNumber === 0) {
      message.textContent = '请至少设置一项非零规则。';
      return;
    }
    const id = ++sequence;
    fields.disabled = true;
    try {
      const data = await api<Snapshot>(path + '/preview', { method: 'POST', body });
      if (expired || id !== sequence) return;
      if (data.timeZoneId !== status.timeZoneId) throw new Error('统计时区已改变，请重新读取策略。');
      const p = data.preview;
      message.textContent = (p.wouldDelete ? `将从 ${p.oldestDay} 开始按整日清理。` : '当前没有需要删除的完整日期。') +
        (p.keepFrom ? `按天数清理 ${p.keepFrom} 之前的历史。` : '') +
        (size.valueAsNumber ? `超过 ${size.value} MiB 时会继续删除最早的日期，直至达标或仅剩受保护数据。` : '') +
        `保留当天（${p.today}）。保存后立即检查，不自动备份。`;
      approved = body;
      fields.disabled = false;
      update();
    } catch (error) { if (id === sequence) fail(error); }
  });
  form.addEventListener('submit', async event => {
    event.preventDefault();
    if (!status || expired || fields.disabled || !form.reportValidity()) return;
    update();
    if (save.disabled) return;
    const id = ++sequence;
    fields.disabled = true;
    clearTimeout(poll);
    try {
      await api(path, { method: 'POST', body: JSON.stringify({ policy: policy(), confirm: confirm.checked,
        revision: status.revision, timeZoneId: status.timeZoneId }) });
      if (!expired && id === sequence) await load(true);
    } catch (error) { if (id === sequence) fail(error); }
  });
  return { load, expire() { expired = true; sequence++; clearTimeout(poll); fields.disabled = true; reload.hidden = true; } };
}
