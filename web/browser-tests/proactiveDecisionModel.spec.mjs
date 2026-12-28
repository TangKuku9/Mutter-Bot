import { test, expect } from '@playwright/test'
import { defaultProactiveConfig } from '../src/proactiveParameters.js'

const ENDPOINT = 'https://decision.example.invalid/api/v1/decisions'

function setupState() {
  return {
    global: { ...defaultProactiveConfig(), enabled: true, updatedAt: '2026-12-15T08:00:00.1234567Z' },
    decision: {
      revision: 'initial', path: 'llm', threshold: 0.5, provider: 'jev', endpoint: ENDPOINT, apiKey: '********',
      model: 'typesafe/jev-latest', timeoutSeconds: 5, onFailure: 'fallback_llm', includeImages: false,
      verifiedAt: null, configured: true
    },
    rawKey: 'synthetic-decision-key',
    writes: [], tests: [], reveals: 0, failModelLoad: false
  }
}

async function mockApi(page, state) {
  await page.route('**/hub/**', route => route.fulfill({ status: 503, body: '' }))
  await page.route('**/api/**', async route => {
    const request = route.request(), path = new URL(request.url()).pathname, method = request.method()
    if (path === '/api/status') return route.fulfill({ json: { isConnected: false } })
    if (path === '/api/groups') return route.fulfill({ json: [{ groupOpenId: 'synthetic-group', name: '回归测试群', addedAt: '2026-12-01T00:00:00Z' }] })
    if (path === '/api/config/characters') return route.fulfill({ json: [] })
    if (path === '/api/proactive/config') {
      if (method === 'PUT') {
        const body = request.postDataJSON()
        if (body.updatedAt !== state.global.updatedAt)
          return route.fulfill({ status: 409, json: { error: '全局择机参数已更新' } })
        state.decision.path = body.decisionPath
        state.decision.threshold = body.decisionThreshold
        state.global = { ...body, updatedAt: '2026-12-15T08:00:00.1234568Z' }
        return route.fulfill({ json: { message: '配置已保存', config: state.global } })
      }
      return route.fulfill({ json: {
        ...state.global, decisionPath: state.decision.path, decisionThreshold: state.decision.threshold
      } })
    }
    if (path === '/api/proactive/status') {
      return route.fulfill({ json: {
        enabled: true, participatingGroups: 1, todaySent: 2, todayDecisions: 5,
        todayDecisionModelDeclined: 3, todayMemoryInjections: 1, pendingWindows: [], quotas: [],
        decisionPath: 'decision_model', decisionThreshold: 0.8, decisionModelConfigured: true
      } })
    }
    if (path === '/api/proactive/presets') return route.fulfill({ json: [] })
    if (path === '/api/proactive/groups/synthetic-group/config') {
      return route.fulfill({ json: { revision: 0, isEnabled: true, enabled: true, memoryAllowed: true, overrides: {} } })
    }
    if (path === '/api/proactive/logs') {
      return route.fulfill({ json: { totalCount: 2, items: [
        {
          evaluatedAt: '2026-12-15T08:30:00Z', groupId: 'synthetic-group', groupName: '回归测试群',
          messageCount: 2, imageCount: 0, memoryCount: 0, outcome: 'skipped_decision_declined',
          decisionSource: 'decision_model', decisionModel: 'jev-test', decisionProbability: 0.32,
          decisionThreshold: 0.5, decisionPromptTokens: 120, decisionCompletionTokens: 20,
          promptTokens: 0, completionTokens: 0, speechPromptTokens: 0, speechCompletionTokens: 0,
          decisionJson: JSON.stringify({
            source: 'decision_model', model: 'jev-test', images: 2, probability: 0.32, threshold: 0.5,
            valueExpected: 1.2, blocker: 'low_value', passed: false, latencyMs: 420
          }),
          reason: '决策模型：只能说出附和、+1、哈哈等没有信息量的话（p=0.32 < 0.50）'
        },
        {
          evaluatedAt: '2026-12-15T07:30:00Z', groupId: 'synthetic-group', groupName: '回归测试群',
          messageCount: 1, imageCount: 0, memoryCount: 0, outcome: 'sent_active', line: '合成回复',
          decisionSource: 'llm_judge', model: 'daily-model', promptTokens: 100, completionTokens: 25,
          speechPromptTokens: 0, speechCompletionTokens: 0
        }
      ] } })
    }
    if (path === '/api/proactive/decision-model') {
      if (method === 'GET') {
        if (state.failModelLoad) return route.fulfill({ status: 503, json: { error: '合成决策模型读取失败' } })
        return route.fulfill({ json: state.decision })
      }
      if (method === 'PUT') {
        const body = request.postDataJSON()
        if (body.revision !== state.decision.revision) {
          return route.fulfill({
            status: 409, json: { error: '决策模型连接已更新，请重新读取后再保存' }
          })
        }
        state.writes.push(body)
        if (!body.endpoint && !body.apiKey) state.rawKey = ''
        if (body.apiKey !== '********' && body.apiKey !== '') state.rawKey = body.apiKey
        state.decision = {
          ...state.decision, ...body, apiKey: state.rawKey ? '********' : '', configured: !!state.rawKey,
          revision: `saved-${state.writes.length}`
        }
        return route.fulfill({ json: { message: '决策模型配置已保存', config: state.decision } })
      }
    }
    if (path === '/api/proactive/decision-model/test' && method === 'POST') {
      const body = request.postDataJSON()
      state.tests.push(body)
      return route.fulfill({ json: {
        ok: true, model: 'jev-test', latencyMs: 420, probability: 0.8, threshold: 0.5, wouldSpeak: true,
        valueExpected: 2.6, blocker: 'none', blockerLabel: null, inputTokens: 120, outputTokens: 30,
        images: body.includeImages ? 1 : 0
      } })
    }
    if (path === '/api/proactive/decision-model/reveal-key' && method === 'POST') {
      state.reveals++
      return route.fulfill({ json: { value: state.rawKey } })
    }
    return route.fulfill({ status: 404, json: { error: `未处理的合成请求 ${method} ${path}` } })
  })
}

test('决策模型卡片支持查看、测试、保存与换源重填，日志与概览展示决策信息', async ({ page }) => {
  const state = setupState()
  await mockApi(page, state)
  await page.goto('/#/proactive')

  // 概览：新指标与决策通路摘要。
  const overview = page.locator('.proactive-overview')
  await expect(overview.locator('.overview-metrics')).toContainText('决策模型拦截')
  await expect(overview.locator('.overview-metrics > div').filter({ hasText: '决策模型拦截' })).toContainText('3')
  await expect(overview.locator('.overview-context')).toContainText('决策模型先判（阈值 0.80）')

  // 日志：决策列与决策模型 tokens 计入总数。
  const rows = page.locator('.el-table__row')
  await expect(rows).toHaveCount(2)
  const decisionRow = rows.filter({ hasText: '决策模型未通过' })
  await expect(decisionRow).toContainText('决策模型')
  await expect(decisionRow).toContainText('p=0.32 / 阈值 0.50')
  await expect(decisionRow).toContainText('140')
  await decisionRow.locator('.decision-cell').hover()
  await expect(page.locator('.el-popper').filter({ hasText: '价值分 1.20' })).toBeVisible()
  await expect(page.locator('.el-popper').filter({ hasText: '决策附图 2 张' })).toBeVisible()

  // 卡片读取与显式查看密钥。
  const card = page.locator('.proactive-decision-card')
  await expect(card).toContainText('已保存全局设置')
  await expect(card).toContainText('只用 LLM')
  await expect(card.locator('.decision-tags')).toContainText('连接已就绪')
  await expect(card.locator('.decision-tags')).toContainText('尚未测试')
  const apiKeyInput = card.locator('#decision-api-key')
  await expect(apiKeyInput).toHaveValue('********')
  await expect(apiKeyInput).toHaveAttribute('type', 'password')
  await card.getByRole('button', { name: '查看已保存值' }).click()
  await expect(apiKeyInput).toHaveValue('synthetic-decision-key')
  await expect(apiKeyInput).toHaveAttribute('type', 'text')
  expect(state.reveals).toBe(1)
  await card.getByRole('button', { name: '隐藏' }).click()
  await expect(apiKeyInput).toHaveAttribute('type', 'password')

  // 修改后开启图片输入并测试：只提交连接字段，测试结果保留在卡片内。
  const imageSwitch = card.getByRole('switch', { name: '决策模型图片输入' })
  await expect(imageSwitch).toHaveAttribute('aria-checked', 'false')
  await card.locator('#decision-model-name').fill('typesafe/jev-other')
  await imageSwitch.locator('..').click()
  await expect(imageSwitch).toHaveAttribute('aria-checked', 'true')
  await expect(card.locator('.decision-status')).toContainText('当前连接有修改未保存')
  await card.getByRole('button', { name: '测试决策模型', exact: true }).click()
  await expect(card.locator('.decision-test-result')).toContainText('测试通过')
  await expect(card.locator('.decision-test-result')).toContainText('p=0.80 / 阈值 0.50')
  await expect(card.locator('.decision-test-result')).toContainText('含 1 张测试图')
  await expect(card.locator('.decision-test-result')).not.toContainText('未达发言阈值')
  expect(state.tests[0]).toEqual({
    provider: 'jev', endpoint: ENDPOINT, apiKey: '********', model: 'typesafe/jev-other',
    timeoutSeconds: 5, onFailure: 'fallback_llm', includeImages: true
  })
  expect('path' in state.tests[0]).toBe(false)
  expect('threshold' in state.tests[0]).toBe(false)

  // 保存连接。
  await card.getByRole('button', { name: '保存连接', exact: true }).click()
  await expect(page.getByText('决策模型配置已保存', { exact: true })).toBeVisible()
  await expect(card.locator('.decision-status')).toContainText('连接设置已保存')
  expect(state.writes).toHaveLength(1)
  expect(state.writes[0]).toMatchObject({ revision: 'initial', model: 'typesafe/jev-other', apiKey: '********', includeImages: true })
  expect('path' in state.writes[0]).toBe(false)
  expect('threshold' in state.writes[0]).toBe(false)

  // 换源后掩码自动清空并提示重填，填新 Key 后可保存。
  const endpointInput = card.locator('#decision-endpoint')
  await endpointInput.fill('https://other.example.invalid/api/v1/decisions')
  await expect(apiKeyInput).toHaveValue('')
  await expect(card.locator('.decision-validation')).toContainText('决策模型地址已变更，请重新填写 API Key')
  await expect(card.getByRole('button', { name: '保存连接', exact: true })).toBeDisabled()
  await apiKeyInput.fill('synthetic-new-key')
  await expect(card.locator('.decision-validation')).toHaveCount(0)
  await card.getByRole('button', { name: '保存连接', exact: true }).click()
  await expect.poll(() => state.writes.length).toBe(2)
  expect(state.writes[1]).toMatchObject({
    endpoint: 'https://other.example.invalid/api/v1/decisions', apiKey: 'synthetic-new-key'
  })
  await expect(card.locator('#decision-api-key')).toHaveValue('********')
  await card.getByRole('button', { name: '查看已保存值' }).click()
  await expect(card.locator('#decision-api-key')).toHaveValue('synthetic-new-key')
})

test('切换图片输入会提示重新测试并随连接一起保存', async ({ page }) => {
  const state = setupState()
  state.decision = { ...state.decision, path: 'decision_model', verifiedAt: '2026-12-15T08:00:00Z' }
  await mockApi(page, state)
  await page.goto('/#/proactive')
  const card = page.locator('.proactive-decision-card')
  await expect(card.locator('.decision-tags')).toContainText('已验证')
  await expect(card.locator('.decision-alert')).toHaveCount(0)
  const imageSwitch = card.getByRole('switch', { name: '决策模型图片输入' })
  await imageSwitch.locator('..').click()
  await expect(card.locator('.decision-alert')).toContainText('连接目标已修改但尚未保存')
  await card.getByRole('button', { name: '保存连接', exact: true }).click()
  await expect.poll(() => state.writes.length).toBe(1)
  expect(state.writes[0]).toMatchObject({ includeImages: true, provider: 'jev', endpoint: ENDPOINT })
  expect('path' in state.writes[0]).toBe(false)
  expect('threshold' in state.writes[0]).toBe(false)
})

test('读取失败可重试，已启用决策模型但连接不完整时给出提示', async ({ page }) => {
  const state = setupState()
  state.failModelLoad = true
  await mockApi(page, state)
  await page.goto('/#/proactive')
  const card = page.locator('.proactive-decision-card')
  await expect(card.locator('.decision-alert')).toContainText('决策模型连接暂时无法读取')
  state.failModelLoad = false
  state.decision = { ...state.decision, path: 'decision_model', configured: false, endpoint: '', apiKey: '', model: '' }
  await card.getByRole('button', { name: '重试', exact: true }).click()
  await expect(card.locator('.decision-alert')).toContainText('当前全局通路已选用决策模型，但连接配置不完整')
  await expect(card.locator('.decision-meta')).toContainText('决策模型先判')
  await expect(card.locator('.decision-validation')).toHaveCount(0)
})

test('切回 LLM 时同步全局通路，保留清空连接的草稿并允许保存', async ({ page }) => {
  const state = setupState()
  state.decision.path = 'decision_model'
  await mockApi(page, state)
  await page.goto('/#/proactive')
  const card = page.locator('.proactive-decision-card')
  const endpoint = card.locator('#decision-endpoint')
  await expect(endpoint).toHaveValue(ENDPOINT)
  await endpoint.fill('')
  await expect(card.locator('.decision-validation')).toContainText('请先改回 LLM')
  await page.getByText('更多判定与通道设置').click()
  await page.locator('.proactive-parameters').getByText('只用 LLM', { exact: true }).click()
  await page.getByRole('button', { name: '保存全局默认' }).click()
  await expect(card.locator('.decision-meta')).toContainText('只用 LLM')
  await expect(endpoint).toHaveValue('')
  await expect(card.locator('#decision-api-key')).toHaveValue('')
  await card.getByRole('button', { name: '保存连接' }).click()
  await expect.poll(() => state.writes.length).toBe(1)
  expect(state.writes[0]).toMatchObject({ endpoint: '', apiKey: '', revision: 'initial' })
  expect(state.decision.configured).toBe(false)
})

test('全局版本冲突阻止两个保存入口，重读只丢弃全局草稿', async ({ page }) => {
  const state = setupState()
  state.decision.path = 'decision_model'
  await mockApi(page, state)
  await page.goto('/#/proactive')
  const card = page.locator('.proactive-decision-card')
  const model = card.locator('#decision-model-name')
  const daily = page.locator('#proactive-global-daily')
  const save = page.getByRole('button', { name: '保存全局默认' })
  await expect(model).toHaveValue(state.decision.model)
  await model.fill('my-draft')
  await daily.fill('88')
  await daily.press('Tab')
  state.global = { ...state.global, updatedAt: '2026-12-15T08:00:00.1234568Z', maxGlobalPerDay: 99 }
  state.decision.path = 'llm'
  await save.click()
  const conflict = page.locator('.global-conflict')
  await expect(conflict).toBeVisible()
  await expect(save).toBeDisabled()
  await expect(page.getByRole('button', { name: '保存配置', exact: true })).toBeDisabled()
  await expect(daily).toHaveValue('88')
  await conflict.getByRole('button', { name: '重新读取全局参数' }).click()
  await expect(conflict).toHaveCount(0)
  await expect(daily).toHaveValue('99')
  await expect(card.locator('.decision-meta')).toContainText('只用 LLM')
  await expect(model).toHaveValue('my-draft')
  expect(state.decision.path).toBe('llm')
})

test('超长密钥在页面上阻止测试与保存', async ({ page }) => {
  const state = setupState()
  await mockApi(page, state)
  await page.goto('/#/proactive')
  const card = page.locator('.proactive-decision-card')
  await card.locator('#decision-api-key').fill('k'.repeat(513))
  await expect(card.locator('.decision-validation')).toContainText('API Key 不能超过 512')
  for (const name of ['保存连接', '测试决策模型'])
    await expect(card.getByRole('button', { name, exact: true })).toBeDisabled()
})

test('聊天决策详情保留临界概率并区分各阶段用量', async ({ page }) => {
  await mockApi(page, setupState())
  const item = {
    kind: 'decision', id: 77, decisionId: 77, createdAt: '2026-12-15T08:00:00Z',
    groupId: 'synthetic-group', outcome: 'skipped_decision_declined', reason: '概率低于阈值'
  }
  await page.route('**/api/chat/timeline/latest*', route => route.fulfill({ json: {
    items: [item], snapshot: '0:77', page: 1, hasMore: false, totalCount: 1
  } }))
  await page.route('**/api/chat/timeline/count*', route => route.fulfill({ json: { totalCount: 1 } }))
  await page.route('**/api/chat/timeline/decisions/77', route => route.fulfill({ json: {
    ...item, evaluatedAt: item.createdAt, messageCount: 2, decisionSource: 'decision_model',
    decisionModel: 'jev-test', decisionPromptTokens: 123, decisionCompletionTokens: 45,
    decisionProbability: 0.4999, decisionThreshold: 0.5, promptTokens: 0, completionTokens: 0,
    speechPromptTokens: 0, speechCompletionTokens: 0
  } }))
  await page.goto('/#/chat')
  await page.getByRole('button', { name: '查看原因' }).click()
  const usage = page.locator('.chat-decision-drawer .detail-disclosure').filter({ hasText: '请求与用量' })
  await usage.locator('summary').click()
  await expect(usage).toContainText('jev-test')
  await expect(usage).toContainText('0.4999 / 0.50')
  await expect(usage).toContainText('123 Token / 45 Token')
  for (const stage of ['写话', '改写'])
    await expect(usage.locator('div').filter({ hasText: stage + '输入 / 输出' })).toContainText('0 Token / 0 Token')
})

for (const action of ['保存连接', '测试决策模型']) {
  test(`${action}遇到新版连接时保留旧草稿，重新读取后才能保存`, async ({ page }) => {
    const state = setupState()
    state.decision.includeImages = true
    await mockApi(page, state)
    await page.goto('/#/proactive')
    const card = page.locator('.proactive-decision-card')
    const imageSwitch = card.getByRole('switch', { name: '决策模型图片输入' })
    const timeout = card.locator('#decision-timeout')
    const save = card.getByRole('button', { name: '保存连接', exact: true })
    await expect(imageSwitch).toHaveAttribute('aria-checked', 'true')
    await timeout.fill('8')
    await timeout.press('Tab')
    await expect(save).toBeEnabled()

    state.decision = { ...state.decision, revision: 'other-editor', includeImages: false }
    await card.getByRole('button', { name: action, exact: true }).click()
    const conflict = card.locator('.decision-alert').filter({ hasText: '决策模型连接已更新' })
    await expect(conflict).toBeVisible()
    await expect(save).toBeDisabled()
    await expect(timeout).toHaveValue('8')
    expect(state.writes).toHaveLength(0)
    expect(state.decision.includeImages).toBe(false)

    await conflict.getByRole('button', { name: '重新读取连接' }).click()
    await expect(conflict).toHaveCount(0)
    await expect(imageSwitch).toHaveAttribute('aria-checked', 'false')
    await expect(timeout).toHaveValue('5')
    await timeout.fill('8')
    await timeout.press('Tab')
    await save.click()
    await expect.poll(() => state.writes.length).toBe(1)
    expect(state.writes[0]).toMatchObject({ revision: 'other-editor', timeoutSeconds: 8, includeImages: false })
  })
}
