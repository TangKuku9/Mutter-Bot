export const kinds = { text: '固定消息', ai: 'AI 生成', search: 'AI 联网生成' }
export const frequencies = { daily: '每天', workdays: '周一至周五', weekly: '每周', once: '仅一次' }
export const weekdays = ['日', '一', '二', '三', '四', '五', '六']
export const states = {
  queued: '等待执行', generating: '准备内容', sending: '发送中', sent: '已发送', skipped: '已跳过',
  failed: '失败', unknown: '回执待核查', missed: '错过时段', interrupted: '执行中断'
}
export const stateType = state => state === 'sent' ? 'success' : ['failed', 'unknown', 'interrupted'].includes(state) ? 'danger'
  : ['missed', 'skipped'].includes(state) ? 'warning' : 'info'

export function newTask(groupId = '') {
  return { name: '', groupId, enabled: false, kind: 'text', prompt: '', systemPrompt: '', template: '{content}',
    frequency: 'daily', times: ['08:00'], weekdays: [1], date: '', graceMinutes: 10,
    modelName: '', providerConnectionId: '', strict: true, range: 'any', queries: [], counts: [] }
}

export function scheduleText(options) {
  const rule = options.frequency === 'once' ? options.date || '仅一次' : frequencies[options.frequency] +
    (options.frequency === 'weekly' ? options.weekdays.map(d => weekdays[d]).join('、') : '')
  return rule + ' · ' + options.times.join('、')
}

export function localTime(value) {
  if (!value) return '—'
  // SQLite 反序列化时会丢失 UTC 标记。
  const time = new Date(/[zZ]|[+-]\d\d:\d\d$/.test(value) ? value : value + 'Z')
  return time.toLocaleString('zh-CN', { timeZone: 'Asia/Shanghai', hour12: false, year: 'numeric', month: '2-digit',
    day: '2-digit', hour: '2-digit', minute: '2-digit' })
}

export function taskOptions(form, customModel, forTemplate = false) {
  const options = { ...form }
  if (!customModel || options.kind === 'text') { options.providerConnectionId = ''; options.modelName = '' }
  if (options.kind !== 'search') { options.queries = []; options.counts = [] }
  if (forTemplate) { options.groupId = ''; options.date = ''; options.enabled = false }
  return options
}

export function taskError(form, customModel, forTemplate = false) {
  if (forTemplate && !form.name.trim()) return '请填写模板名称'
  if (!forTemplate && (!form.groupId || !form.name.trim())) return '请填写任务名称并选择目标群'
  if (!forTemplate && form.frequency === 'once' && !form.date) return '请选择执行日期'
  return taskContentError(form, customModel)
}

export function taskContentError(form, customModel) {
  if (!form.times.length || form.times.some(t => !/^([01]\d|2[0-3]):[0-5]\d$/.test(t))) return '请设置有效时刻'
  if (!Number.isInteger(form.graceMinutes) || form.graceMinutes < 0 || form.graceMinutes > 60) return '允许延迟需要填写 0 至 60 分钟'
  if (form.frequency === 'weekly' && !form.weekdays.length) return '请选择星期'
  if (!form.prompt.trim()) return '请填写消息或任务提示词'
  if (form.kind !== 'text' && !form.template.includes('{content}')) return '输出模板需要包含 {content}'
  if (form.kind !== 'text' && customModel && !(form.providerConnectionId && form.modelName)) return '请指定连接和模型'
  if (form.kind === 'search' && form.queries.some((q, i) => !q.trim() || !(form.counts[i] >= 1 && form.counts[i] <= 10))) return '请填写每组检索词和条数'
  return ''
}
