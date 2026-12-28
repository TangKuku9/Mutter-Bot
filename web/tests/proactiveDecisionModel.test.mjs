import test from 'node:test'
import assert from 'node:assert/strict'
import { runtimeLabel } from '../src/runtimeLabels.js'
import { SECRET_MASK } from '../src/aiConnections.js'
import {
  decisionModelConnectionError, decisionModelDirty, decisionModelFormFrom, decisionModelPayload,
  decisionModelSaveError, decisionModelTargetChanged, decisionModelTestDetail, decisionModelTestTitle,
  decisionModelView, formatDecisionProbability, hasSavedDecisionConnection, MAX_DECISION_KEY_CHARS, originOf, sameDecisionOrigin
} from '../src/proactiveDecisionModel.js'

test('运行面板能区分决策、写话、影子和对应的结果', () => {
  const stages = ['decision', 'shadow', 'write', 'skipped_decision_declined', 'skipped_decision_unavailable',
    'failed_decision_call', 'skipped_writer_declined']
  const labels = stages.map(runtimeLabel)
  assert.equal(labels.includes('其他结果'), false)
  assert.equal(new Set(labels).size, stages.length)
})

const savedView = () => decisionModelView({
  revision: 'saved-revision', path: 'decision_model', threshold: 0.7, provider: 'jev',
  endpoint: 'https://router.example.invalid/api/v1/decisions', apiKey: SECRET_MASK,
  model: 'typesafe/jev-latest', timeoutSeconds: 4, onFailure: 'skip', includeImages: false,
  verifiedAt: '2026-12-15T08:00:00Z', configured: true
})

test('决策模型视图归一化默认值、钳制超时并容忍空响应', () => {
  assert.deepEqual(decisionModelView(null), {
    revision: null, path: 'llm', threshold: 0.5, provider: 'jev', endpoint: '', apiKey: '',
    model: 'typesafe/jev-latest', timeoutSeconds: 5, onFailure: 'fallback_llm', includeImages: false,
    verifiedAt: null, configured: false
  })
  const messy = decisionModelView({
    path: '', threshold: 'bad', endpoint: 123, apiKey: null, model: '', timeoutSeconds: 99,
    onFailure: 'explode', includeImages: 'true', configured: 1
  })
  assert.equal(messy.path, 'llm')
  assert.equal(messy.threshold, 0.5)
  assert.equal(messy.endpoint, '')
  assert.equal(messy.apiKey, '')
  assert.equal(messy.timeoutSeconds, 15)
  assert.equal(messy.onFailure, 'fallback_llm')
  assert.equal(messy.includeImages, false)
  assert.equal(messy.configured, true)
  assert.equal(decisionModelView({ timeoutSeconds: 0 }).timeoutSeconds, 1)
  assert.equal(decisionModelView({ includeImages: true }).includeImages, true)
  assert.equal(decisionModelView({ revision: '' }).revision, '')
  assert.equal(savedView().revision, 'saved-revision')
})

test('脏检查与目标变化忽略首尾空白，只改超时/策略不算目标变化', () => {
  const view = savedView()
  const form = decisionModelFormFrom(view)
  assert.equal(decisionModelDirty(form, view), false)
  assert.equal(decisionModelTargetChanged(form, view), false)
  assert.equal(decisionModelDirty({ ...form, endpoint: ` ${form.endpoint} ` }, view), false)
  assert.equal(decisionModelDirty({ ...form, timeoutSeconds: 5 }, view), true)
  assert.equal(decisionModelDirty({ ...form, includeImages: true }, view), true)
  assert.equal(decisionModelTargetChanged({ ...form, timeoutSeconds: 5 }, view), false)
  assert.equal(decisionModelTargetChanged({ ...form, onFailure: 'fallback_llm' }, view), false)
  assert.equal(decisionModelTargetChanged({ ...form, includeImages: true }, view), true)
  assert.equal(decisionModelTargetChanged({ ...form, endpoint: `${form.endpoint}/v2` }, view), true)
  assert.equal(decisionModelTargetChanged({ ...form, model: 'typesafe/jev-other' }, view), true)
  assert.equal(decisionModelTargetChanged({ ...form, apiKey: 'synthetic-new-key' }, view), true)
  assert.equal(decisionModelDirty(form, null), false)
  assert.equal(decisionModelTargetChanged(form, null), false)
})

test('同源沿用掩码/空密钥，跨源必须重新填写 Key', () => {
  const view = savedView()
  const form = decisionModelFormFrom(view)
  assert.equal(originOf(form.endpoint), 'https://router.example.invalid')
  assert.equal(sameDecisionOrigin(form, view), true)
  assert.equal(hasSavedDecisionConnection(form, view), true)
  assert.equal(decisionModelConnectionError(form, view), '')
  assert.equal(decisionModelConnectionError({ ...form, endpoint: 'https://router.example.invalid/api/v1/decisions/v2' }, view), '')
  assert.equal(decisionModelConnectionError({ ...form, apiKey: '' }, view), '')
  assert.equal(decisionModelConnectionError({ ...form, endpoint: 'http://router.example.invalid/api/v1/decisions' }, view),
    '决策模型地址已变更，请重新填写 API Key')
  assert.equal(sameDecisionOrigin({ ...form, endpoint: 'http://router.example.invalid/x' }, view), false)
  const otherOrigin = 'https://other.example.invalid/api/v1/decisions'
  assert.equal(hasSavedDecisionConnection({ ...form, endpoint: otherOrigin }, view), false)
  assert.equal(decisionModelConnectionError({ ...form, endpoint: otherOrigin }, view), '决策模型地址已变更，请重新填写 API Key')
  assert.equal(decisionModelConnectionError({ ...form, endpoint: otherOrigin, apiKey: '' }, view), '决策模型地址已变更，请重新填写 API Key')
  assert.equal(decisionModelConnectionError({ ...form, endpoint: otherOrigin, apiKey: 'synthetic-new-key' }, view), '')
  assert.equal(decisionModelConnectionError({ ...form, apiKey: SECRET_MASK }, { ...view, apiKey: '' }),
    '请填写决策模型 API Key')
})

test('连接校验覆盖地址、模型、超时、失败策略与未保存密钥', () => {
  const view = savedView()
  const base = decisionModelFormFrom(view)
  assert.equal(decisionModelConnectionError({ ...base, endpoint: 'ftp://router.example.invalid/decisions' }, view),
    '决策模型地址需为 http/https 绝对地址')
  assert.equal(decisionModelConnectionError({ ...base, endpoint: 'not-a-url' }, view),
    '决策模型地址需为 http/https 绝对地址')
  assert.equal(decisionModelConnectionError({ ...base, model: '  ' }, view), '请填写决策模型名称')
  assert.equal(decisionModelConnectionError({ ...base, timeoutSeconds: 0 }, view), '单次超时需为 1–15 秒的整数')
  assert.equal(decisionModelConnectionError({ ...base, timeoutSeconds: 16 }, view), '单次超时需为 1–15 秒的整数')
  assert.equal(decisionModelConnectionError({ ...base, timeoutSeconds: 1.5 }, view), '单次超时需为 1–15 秒的整数')
  assert.equal(decisionModelConnectionError({ ...base, provider: 'other' }, view), '未知的决策模型协议')
  assert.equal(decisionModelConnectionError({ ...base, onFailure: 'explode' }, view), '未知的失败策略')
  const fresh = decisionModelView(null)
  assert.equal(decisionModelConnectionError(decisionModelFormFrom(fresh), fresh), '决策模型地址需为 http/https 绝对地址')
  assert.equal(decisionModelConnectionError({
    ...decisionModelFormFrom(fresh), endpoint: 'https://router.example.invalid/api/v1/decisions'
  }, fresh), '请填写决策模型 API Key')
})

test('保存和测试共用密钥长度限制，禁止静默截断', () => {
  const view = savedView()
  const form = { ...decisionModelFormFrom(view), apiKey: 'k'.repeat(MAX_DECISION_KEY_CHARS) }
  for (const validate of [decisionModelConnectionError, decisionModelSaveError]) {
    assert.equal(validate(form, view), '')
    assert.match(validate({ ...form, apiKey: form.apiKey + 'x' }, view), /API Key 不能超过 512/)
  }
})

test('临界概率与阈值的显示能够区分低于、等于和高于', () => {
  assert.equal(formatDecisionProbability(null, 0.5), '—')
  assert.equal(formatDecisionProbability(0.5, 0.5), '0.50')
  assert.equal(formatDecisionProbability(0.50001, 0.5), '0.50001')
  assert.match(decisionModelTestDetail({ ok: true, probability: 0.4999, threshold: 0.5 }),
    /^p=0\.4999 \/ 阈值 0\.50/)
})

test('LLM 通路允许留空清除连接；启用决策模型时必须填写完整', () => {
  const llmView = decisionModelView({ path: 'llm', endpoint: '', apiKey: '', model: '', configured: false })
  const cleared = { ...decisionModelFormFrom(llmView), endpoint: '  ', apiKey: ' ', timeoutSeconds: 5 }
  assert.equal(decisionModelSaveError(cleared, llmView), '')
  const modelView = savedView()
  const clearedOnModel = { ...cleared, model: 'typesafe/jev-latest' }
  assert.equal(decisionModelSaveError(clearedOnModel, modelView),
    '当前全局通路已选用决策模型，请先改回 LLM 通路或填写连接配置')
  assert.equal(decisionModelSaveError({ ...clearedOnModel, timeoutSeconds: 99 }, modelView), '单次超时需为 1–15 秒的整数')
  assert.equal(decisionModelSaveError({ ...decisionModelFormFrom(modelView), endpoint: 'bad' }, modelView),
    '决策模型地址需为 http/https 绝对地址')
})

test('保存载荷只提交连接字段（不覆盖参数面板的通路/阈值），测试文案可读', () => {
  const view = savedView()
  const payload = decisionModelPayload({ ...decisionModelFormFrom(view), endpoint: ' https://x.invalid/d ', apiKey: '  key  ', model: ' m ' })
  assert.deepEqual(payload, {
    provider: 'jev', endpoint: 'https://x.invalid/d', apiKey: 'key', model: 'm',
    timeoutSeconds: 4, onFailure: 'skip', includeImages: false
  })
  assert.equal(decisionModelPayload({ ...decisionModelFormFrom(view), includeImages: true }).includeImages, true)
  assert.equal('path' in payload, false)
  assert.equal('threshold' in payload, false)
  assert.equal(decisionModelTestTitle(null), '')
  assert.equal(decisionModelTestTitle({ ok: false, error: 'auth(http 401)：bad key' }), '测试失败：auth(http 401)：bad key')
  assert.equal(decisionModelTestTitle({ ok: true, wouldSpeak: true }), '测试通过 · 概率达到阈值，会交给 LLM 写话')
  assert.equal(decisionModelTestTitle({ ok: true, wouldSpeak: false }), '测试完成 · 概率低于阈值，会跳过发言')
  assert.equal(decisionModelTestDetail({
    ok: true, probability: 0.8, threshold: 0.5, valueExpected: 2.5, blocker: 'none', blockerLabel: '未达发言阈值',
    inputTokens: 120, outputTokens: 30, latencyMs: 420, model: 'jev-test'
  }), 'p=0.80 / 阈值 0.50 · 价值分 2.50 · 150 tokens · 420 ms · 模型 jev-test')
  assert.equal(decisionModelTestDetail({
    ok: true, probability: 0.8, threshold: 0.5, images: 1, inputTokens: 120, outputTokens: 30, latencyMs: 420
  }), 'p=0.80 / 阈值 0.50 · 含 1 张测试图 · 150 tokens · 420 ms')
  assert.equal(decisionModelTestDetail({ ok: false, error: 'x' }), '')
})
