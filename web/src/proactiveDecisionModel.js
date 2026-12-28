import { SECRET_MASK } from './aiConnections.js'

export const DEFAULT_DECISION_MODEL = 'typesafe/jev-latest'
export const DECISION_PROVIDER_LABEL = 'JEV / System One 决策协议'
export const MAX_DECISION_KEY_CHARS = 512
const decisionSourceLabels = { llm_judge: 'LLM 判定', decision_model: '决策模型', llm_fallback: '退回 LLM', shadow: '影子对照' }
export const decisionSourceLabel = source => decisionSourceLabels[source] || source || '-'

// 临界值保留原始精度，避免把低于阈值的概率显示成恰好达标。
export function formatDecisionProbability(value, threshold) {
  if (value == null || !Number.isFinite(Number(value))) return '—'
  const p = Number(value), t = Number(threshold), text = p.toFixed(2)
  return threshold != null && p !== t && text === t.toFixed(2) ? String(p) : text
}

export function originOf(value) {
  try {
    const url = new URL(String(value ?? '').trim())
    return url.protocol && url.host ? `${url.protocol}//${url.host}` : ''
  } catch { return '' }
}

export function isHttpEndpoint(value) {
  try {
    const url = new URL(String(value ?? '').trim())
    return (url.protocol === 'http:' || url.protocol === 'https:') && !!url.host
  } catch { return false }
}

export function decisionModelView(data) {
  const source = data && typeof data === 'object' ? data : {}
  const threshold = Number(source.threshold)
  const timeout = Number(source.timeoutSeconds)
  return {
    revision: typeof source.revision === 'string' ? source.revision : null,
    path: typeof source.path === 'string' && source.path ? source.path : 'llm',
    threshold: Number.isFinite(threshold) ? threshold : 0.5,
    provider: typeof source.provider === 'string' && source.provider ? source.provider : 'jev',
    endpoint: typeof source.endpoint === 'string' ? source.endpoint : '',
    apiKey: typeof source.apiKey === 'string' ? source.apiKey : '',
    model: typeof source.model === 'string' && source.model ? source.model : DEFAULT_DECISION_MODEL,
    timeoutSeconds: Number.isInteger(timeout) ? Math.min(15, Math.max(1, timeout)) : 5,
    onFailure: source.onFailure === 'skip' ? 'skip' : 'fallback_llm',
    includeImages: source.includeImages === true,
    verifiedAt: source.verifiedAt || null,
    configured: !!source.configured
  }
}

export function decisionModelFormFrom(view) {
  return {
    provider: view.provider, endpoint: view.endpoint, apiKey: view.apiKey, model: view.model,
    timeoutSeconds: view.timeoutSeconds, onFailure: view.onFailure, includeImages: view.includeImages
  }
}

export function normalizeDecisionForm(form) {
  const source = form || {}
  return {
    provider: source.provider || 'jev',
    endpoint: String(source.endpoint ?? '').trim(),
    apiKey: String(source.apiKey ?? '').trim(),
    model: String(source.model ?? '').trim(),
    timeoutSeconds: Number(source.timeoutSeconds),
    onFailure: source.onFailure || 'fallback_llm',
    includeImages: source.includeImages === true
  }
}

export function decisionModelDirty(form, view) {
  if (!view) return false
  return JSON.stringify(normalizeDecisionForm(form)) !== JSON.stringify(normalizeDecisionForm(view))
}

export function decisionModelTargetChanged(form, view) {
  if (!view) return false
  const saved = normalizeDecisionForm(view), current = normalizeDecisionForm(form)
  return saved.provider !== current.provider || saved.endpoint !== current.endpoint
    || saved.model !== current.model || saved.apiKey !== current.apiKey
    || saved.includeImages !== current.includeImages
}

export function sameDecisionOrigin(form, view) {
  return originOf(form?.endpoint) === originOf(view?.endpoint)
}

export function hasSavedDecisionConnection(form, view) {
  return (view?.apiKey || '').length > 0 && sameDecisionOrigin(form, view)
}

export function decisionModelConnectionError(form, view) {
  const source = form || {}
  if ((source.provider || 'jev') !== 'jev') return '未知的决策模型协议'
  const timeout = Number(source.timeoutSeconds)
  if (!Number.isInteger(timeout) || timeout < 1 || timeout > 15) return '单次超时需为 1–15 秒的整数'
  if (!['fallback_llm', 'skip'].includes(source.onFailure || 'fallback_llm')) return '未知的失败策略'
  if (!isHttpEndpoint(source.endpoint)) return '决策模型地址需为 http/https 绝对地址'
  if (!String(source.model ?? '').trim()) return '请填写决策模型名称'
  const key = String(source.apiKey ?? '').trim()
  if (key.length > MAX_DECISION_KEY_CHARS) return `决策模型 API Key 不能超过 ${MAX_DECISION_KEY_CHARS} 个字符`
  const savedHasKey = (view?.apiKey || '').length > 0
  const sameOrigin = sameDecisionOrigin(source, view)
  if (!key) {
    if (savedHasKey && !sameOrigin) return '决策模型地址已变更，请重新填写 API Key'
    return savedHasKey && sameOrigin ? '' : '请填写决策模型 API Key'
  }
  if (key === SECRET_MASK) {
    if (savedHasKey && sameOrigin) return ''
    return savedHasKey ? '决策模型地址已变更，请重新填写 API Key' : '请填写决策模型 API Key'
  }
  return ''
}

export function isClearingDecisionConnection(form) {
  return !String(form?.endpoint ?? '').trim() && !String(form?.apiKey ?? '').trim()
}

export function decisionModelSaveError(form, view) {
  if (isClearingDecisionConnection(form)) {
    const timeout = Number(form?.timeoutSeconds)
    if (!Number.isInteger(timeout) || timeout < 1 || timeout > 15) return '单次超时需为 1–15 秒的整数'
    return view?.path && view.path !== 'llm'
      ? '当前全局通路已选用决策模型，请先改回 LLM 通路或填写连接配置' : ''
  }
  return decisionModelConnectionError(form, view)
}

export function decisionModelPayload(form) {
  const source = form || {}
  return {
    provider: source.provider || 'jev',
    endpoint: String(source.endpoint ?? '').trim(),
    apiKey: String(source.apiKey ?? '').trim(),
    model: String(source.model ?? '').trim(),
    timeoutSeconds: Number(source.timeoutSeconds),
    onFailure: source.onFailure || 'fallback_llm',
    includeImages: source.includeImages === true
  }
}

export function decisionModelTestTitle(result) {
  if (!result) return ''
  if (!result.ok) return `测试失败：${result.error || '未知错误'}`
  return result.wouldSpeak ? '测试通过 · 概率达到阈值，会交给 LLM 写话' : '测试完成 · 概率低于阈值，会跳过发言'
}

export function decisionModelTestDetail(result) {
  if (!result?.ok) return ''
  const probability = formatDecisionProbability(result.probability, result.threshold)
  const threshold = formatDecisionProbability(result.threshold)
  const parts = [`p=${probability} / 阈值 ${threshold}`]
  if (Number(result.images) > 0) parts.push(`含 ${Number(result.images)} 张测试图`)
  if (result.valueExpected != null && Number.isFinite(Number(result.valueExpected))) parts.push(`价值分 ${Number(result.valueExpected).toFixed(2)}`)
  if (result.blocker !== 'none' && result.blockerLabel) parts.push(`阻断项 ${result.blockerLabel}`)
  const tokens = (Number(result.inputTokens) || 0) + (Number(result.outputTokens) || 0)
  parts.push(`${tokens} tokens`, `${Number(result.latencyMs) || 0} ms`)
  if (result.model) parts.push(`模型 ${result.model}`)
  return parts.join(' · ')
}
