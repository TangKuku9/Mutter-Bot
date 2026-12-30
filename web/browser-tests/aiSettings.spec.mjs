import { test, expect } from '@playwright/test'
import { normalizeAiSettings } from '../src/aiSettings.js'

test('AI 设置跨分区共用草稿并一次保存', async ({ page }) => {
  const state = await setup(page)
  await page.getByText('人设与上下文', { exact: true }).click()
  const temperature = page.getByLabel('回复随机度', { exact: true })
  await temperature.fill('0.2')
  await page.getByText('联网检索', { exact: true }).click()
  await expect(temperature).toBeHidden()
  await expect(page.locator('.ai-search-card')).toBeVisible()
  await page.getByRole('button', { name: '保存配置', exact: true }).click()
  await expect(page.locator('.ai-save-status')).toHaveText('当前设置已保存')
  expect(state.writes[0].body.temperature).toBe(0.2)
})

async function setup(page, { failLoad = false, initialTemperature = 0.7, emptyConnections = false, webSearchShape = '' } = {}) {
  const state = {
    config: normalizeAiSettings({
      providerConnectionId: 'primary',
      connections: [
        { id: 'primary', name: '主账号', protocol: 'openai', apiBaseUrl: 'https://model.example.test/v1', apiKey: '********', hasApiKey: true, defaultModel: 'daily-model', timeoutSeconds: 60,
          headers: { 'X-Saved': '********' },
          models: ['daily-model', 'draft-model', 'keep-draft', 'snapshot-model', 'preset-model', 'library-draft', 'unsaved-model'].map(id => ({ id, name: id, isManual: true })) },
        { id: 'alternate', name: '示例服务商', protocol: 'openai', apiBaseUrl: 'https://other.example.test/v1', apiKey: '********', hasApiKey: true, defaultModel: 'other-model', timeoutSeconds: 90,
          models: ['other-model', 'draft-model'].map(id => ({ id, name: id, isManual: true })) }
      ],
      apiBaseUrl: 'https://model.example.test/v1', apiKey: 'sk-****', modelName: 'daily-model', personality: 'helper',
      defaultSystemPrompt: '内置提示词示例', webSearchEnabled: true, webSearchShape,
      webSearchVerifiedAt: webSearchShape ? '2026-11-13T00:00:00Z' : null,
      webSearchImageCapable: null, temperature: initialTemperature,
      availableProviders: [
        { id: 'example', name: '示例服务商', category: 'china', apiBaseUrl: 'https://other.example.test/v1', defaultModel: 'other-model', keyHelpText: '服务商提供的密钥' },
        { id: 'deepseek', name: 'DeepSeek', category: 'china', protocol: 'openai', apiBaseUrl: 'https://api.deepseek.com/v1', defaultModel: 'deepseek-flash', models: ['deepseek-flash', 'deepseek-v4-pro'], modelsUpdatedAt: '2026-11-13', documentationUrl: 'https://api-docs.deepseek.com/quick_start/pricing/' },
        { id: 'gemini', name: 'Google Gemini', category: 'international', protocol: 'gemini', apiBaseUrl: 'https://generativelanguage.googleapis.com/v1beta', defaultModel: 'gemini-4-hydrogen', models: ['gemini-4-hydrogen', 'gemini-4-argon'], modelsUpdatedAt: '2026-11-13' },
        { id: 'custom', name: '自定义服务商', category: 'custom', models: [] }
      ],
      availableCharacters: [{ name: 'helper', displayName: '默认助手', isCustom: false, description: '内置人设', systemPrompt: '友好回答' }],
      externalSearch: { baseUrl: 'https://search.example.test', apiKey: 'search-****' }
    }),
    presets: [{ id: 'daily', providerConnectionId: 'primary', name: '日常配置', description: '日常对话', modelName: 'preset-model', apiBaseUrl: 'https://model.example.test/v1', isValid: true, hasApiKey: false, updatedAt: '2026-11-11T00:00:00Z' }],
    writes: [], probes: [], failSave: false, failDiscover: false, failLoad, allowSystemProxy: false, failNetwork: false, probeImageStatus: 'not_tested',
    failReveal: false, reveals: [], revealDelay: 0,
    secrets: {
      primary: 'sk-synthetic-primary-secret', alternate: 'sk-synthetic-alternate-secret',
      search: 'synthetic-saved-search-secret',
      headers: { primary: { 'X-Saved': 'synthetic-saved-header-secret' }, alternate: {} }
    }
  }
  if (emptyConnections) Object.assign(state.config, { connections: [], providerConnectionId: '', modelName: '', apiBaseUrl: '', apiKey: '' })
  for (const connection of state.config.connections) connection.updatedAt = '2026-11-13T00:00:00.000Z'
  await page.route('**/hub/**', route => route.fulfill({ status: 503, body: '' }))
  await page.route('**/api/**', async route => {
    const req = route.request(), path = new URL(req.url()).pathname, method = req.method()
    const body = () => req.postDataJSON()
    if (path === '/api/config/ai/connections') {
      if (method === 'GET') return route.fulfill({ json: state.config.connections })
      state.writes.push({ path, body: body() })
      const added = { ...body(), id: `connection-${state.config.connections.length}`, updatedAt: '2026-11-13T00:00:00.000Z', hasApiKey: !!body().apiKey, apiKey: body().apiKey ? '********' : '' }
      state.config.connections.push(added)
      return route.fulfill({ json: added })
    }
    if (path === '/api/config/ai/connections/discover') {
      if (state.failDiscover) return route.fulfill({ status: 502, json: { error: '测试：模型列表获取失败，已有模型已保留' } })
      return route.fulfill({ json: [{ id: 'discovered-model', name: 'discovered-model', isManual: false }] })
    }
    if (path.startsWith('/api/config/ai/connections/') && method === 'PUT') {
      state.writes.push({ path, body: body() })
      const existing = state.config.connections.find(c => c.id === path.split('/').at(-1))
      if (body().updatedAt !== existing.updatedAt) return route.fulfill({ status: 409, json: { error: '连接已被其他会话修改，请重新读取连接后再保存' } })
      const updatedAt = new Date(new Date(existing.updatedAt).getTime() + 1).toISOString()
      const submittedKey = body().apiKey || ''
      Object.assign(existing, body(), { updatedAt, apiKey: submittedKey ? '********' : '', hasApiKey: !!submittedKey })
      if (submittedKey && submittedKey !== '********') state.secrets[existing.id] = submittedKey
      return route.fulfill({ json: existing })
    }
    if (path.startsWith('/api/config/ai/connections/') && path.endsWith('/reveal-secret')) {
      if (state.failReveal) return route.fulfill({ status: 503, json: { error: '测试：读取已保存值失败' } })
      if (state.revealDelay) await new Promise(resolve => setTimeout(resolve, state.revealDelay))
      const id = path.split('/').at(-2), requestBody = body()
      const value = requestBody.headerName
        ? state.secrets.headers[id]?.[requestBody.headerName]
        : state.secrets[id]
      state.reveals.push({ path, body: requestBody })
      return value
        ? route.fulfill({ json: { value } })
        : route.fulfill({ status: 404, json: { error: '没有可查看的已保存值' } })
    }
    if (path === '/api/config/ai/reveal-search-key') {
      if (state.failReveal) return route.fulfill({ status: 503, json: { error: '测试：读取已保存值失败' } })
      state.reveals.push({ path, body: body() })
      return route.fulfill({ json: { value: state.secrets.search } })
    }
    if (path === '/api/config/ai/connections/test') return route.fulfill({ json: { message: '模型调用成功', model: body().defaultModel, elapsedMs: 12 } })
    if (path === '/api/config/network') {
      if (method === 'GET') return state.failNetwork
        ? route.fulfill({ status: 503, json: { error: '测试：网络出口读取失败' } })
        : route.fulfill({ json: { allowSystemProxy: state.allowSystemProxy } })
      state.writes.push({ path, body: body() })
      state.allowSystemProxy = !!body().allowSystemProxy
      return route.fulfill({ status: 204, body: '' })
    }
    if (path === '/api/config/ai') {
      if (method === 'GET') {
        if (state.failLoad) return route.fulfill({ status: 503, json: { error: '测试：读取失败' } })
        return route.fulfill({ json: state.config })
      }
      if (method === 'PUT') {
        state.writes.push({ path, body: body() })
        if (state.failSave) return route.fulfill({ status: 503, json: { error: '测试：保存失败' } })
        state.config = { ...state.config, ...body() }
        if (body().externalSearch) {
          const submittedKey = body().externalSearch.apiKey
          // 模拟服务端只回显“已保存”状态，不把表单明文送回 GET。
          state.config.externalSearch = { ...body().externalSearch, apiKey: submittedKey ? '********' : '', enabled: true }
          if (submittedKey && submittedKey !== '********') state.secrets.search = submittedKey
        }
        return route.fulfill({ json: { message: '已保存' } })
      }
    }
    if (path === '/api/config/ai/presets') {
      if (method === 'GET') return route.fulfill({ json: state.presets })
      state.writes.push({ path, body: body() })
      const added = { ...state.presets[0], id: 'new-preset', name: body().name, description: body().description, hasApiKey: body().includeApiKey }
      state.presets.push(added)
      return route.fulfill({ json: added })
    }
    if (path.endsWith('/daily/apply')) {
      state.writes.push({ path })
      state.config = { ...state.config, modelName: 'preset-model' }
      return route.fulfill({ json: state.config })
    }
    if (path === '/api/config/ai/presets/daily' && method === 'PUT') {
      state.writes.push({ path, body: body() })
      Object.assign(state.presets[0], body(), body().config ? { modelName: body().config.modelName } : {})
      return route.fulfill({ json: state.presets[0] })
    }
    if (path === '/api/config/ai/presets/daily' && method === 'GET') return route.fulfill({ json: { ...state.presets[0], config: { ...state.config, modelName: state.presets[0].modelName, webSearchEndpoint: 'openai', webSearchShape: 'enable_search' } } })
    if (path.endsWith('/daily/duplicate')) {
      const copy = { ...state.presets[0], id: 'daily-copy', name: `${state.presets[0].name}副本` }
      state.presets.push(copy)
      return route.fulfill({ json: copy })
    }
    if (path.endsWith('/daily-copy') && method === 'DELETE') {
      state.presets = state.presets.filter(preset => preset.id !== 'daily-copy')
      return route.fulfill({ json: {} })
    }
    if (path === '/api/config/ai/probe-search') {
      state.probes.push(body())
      state.config.externalSearchStatus = { verifiedAt: '2026-11-11T01:00:00Z' }
      return route.fulfill({ json: { verdict: 'verified', detail: '测试成功', hits: [{ title: '合成检索结果', url: 'https://result.example.test' }] } })
    }
    if (path === '/api/config/ai/probe-websearch/stream') {
      const target = body()
      state.probes.push(target)
      const results = state.probeResults ?? [
        { shape: 'enable_search', description: '示例策略', status: 'verified', imageStatus: state.probeImageStatus, note: '合成验证结果' },
        { shape: 'web_search_options', status: target.stopOnVerified ? 'not_tested' : 'no_evidence', imageStatus: 'not_tested' }
      ]
      return route.fulfill({
        contentType: 'application/x-ndjson',
        body: JSON.stringify({ type: 'done', report: { reachable: true, results } }) + '\n'
      })
    }
    if (path === '/api/config/characters' && method === 'GET') return route.fulfill({ json: [] })
    if (path === '/api/status') return route.fulfill({ json: { isConnected: false } })
    // 未列出的路径必须显式失败，避免 200 空响应掩盖错误端点或漏掉的 mock
    return route.fulfill({ status: 404, json: { error: `测试：未处理的 API 请求 ${method} ${path}` } })
  })
  await page.goto('/#/ai-settings')
  if (!failLoad && !emptyConnections) await expectModel(page, 'daily-model')
  return state
}

const connectionSelect = page => page.getByTestId('connection-select')
const modelSelect = page => page.getByTestId('model-select')
async function expectModel(page, id) { await expect(modelSelect(page)).toContainText(id) }
async function selectModel(page, id) {
  await modelSelect(page).click()
  await page.getByRole('option', { name: new RegExp(id) }).click()
}

test('当前内建策略检测成功后立即同步文字与带图状态，不需要切换面板或保存', async ({ page }) => {
  const state = await setup(page, { webSearchShape: 'enable_search' })
  const card = page.locator('.ai-builtin-search')
  await expect(card).toContainText('文字已验证 · 带图未确认')
  state.probeImageStatus = 'verified'
  await page.getByRole('button', { name: '检测联网搜索', exact: true }).click()
  const dialog = page.getByRole('dialog', { name: '联网搜索探测报告' })
  await expect(dialog).toContainText('enable_search')
  await expect(card).toContainText('文字已验证 · 带图已验证')
  expect(state.writes.filter(write => write.path === '/api/config/ai')).toEqual([])
  await dialog.getByRole('button', { name: '关闭', exact: true }).click()
  await selectModel(page, 'draft-model')
  await expect(card).toContainText('尚未选用实测策略，当前按 API 地址推断。')
})

test('网络设置读取失败明确提示且禁止保存，重新读取后恢复真实状态', async ({ page }) => {
  const state = await setup(page)
  state.failNetwork = true
  state.allowSystemProxy = true
  await page.reload()
  const outlet = page.locator('.ai-network-outlet')
  const toggle = outlet.getByRole('switch', { name: '允许使用系统代理' })
  await expect(outlet).toContainText('当前开关不代表真实状态')
  await expect(toggle).toBeDisabled()
  await expect(outlet.getByRole('button', { name: '保存网络设置' })).toBeDisabled()
  expect(state.writes.filter(write => write.path === '/api/config/network')).toEqual([])
  state.failNetwork = false
  await outlet.getByRole('button', { name: '重新读取' }).click()
  await expect(outlet.getByRole('alert')).toHaveCount(0)
  await expect(toggle).toBeEnabled()
  await expect(toggle).toHaveAttribute('aria-checked', 'true')
})

test('自定义服务商保存、模型获取失败保留手动目录、选用与测试', async ({ page }) => {
  const state = await setup(page)
  await page.getByRole('button', { name: '添加服务商', exact: true }).click()
  const dialog = page.getByRole('dialog', { name: '管理服务商', exact: true })
  await dialog.getByLabel('连接名称', { exact: true }).fill('自建中转')
  await dialog.getByLabel('API 地址', { exact: true }).fill('https://custom.example.test/v1')
  await dialog.getByLabel('API Key', { exact: true }).fill('synthetic-key')
  await dialog.getByLabel('新增模型 ID', { exact: true }).fill('manual-model')
  await dialog.getByRole('button', { name: '添加模型', exact: true }).click()
  state.failDiscover = true
  await dialog.getByRole('button', { name: '获取模型列表', exact: true }).click()
  await expect(dialog.getByRole('alert')).toContainText('已有模型已保留')
  await expect(dialog.locator('.connection-models')).toContainText('manual-model')
  state.failDiscover = false
  await dialog.getByRole('button', { name: '获取模型列表', exact: true }).click()
  await expect(dialog.locator('.connection-models')).toContainText('discovered-model')
  await dialog.getByRole('button', { name: '保存连接', exact: true }).click()
  await expect(dialog.locator('.connection-list')).toContainText('自建中转')
  expect(state.writes.filter(w => w.path === '/api/config/ai')).toHaveLength(0)
  await dialog.getByRole('button', { name: '关闭', exact: true }).click()
  await connectionSelect(page).click()
  await page.getByRole('option', { name: /自建中转/ }).click()
  await selectModel(page, 'discovered-model')
  await page.getByRole('button', { name: '测试当前模型', exact: true }).click()
  await expect(page.locator('[data-section="connection"]')).toContainText('模型调用成功')
  await page.getByRole('button', { name: '保存配置', exact: true }).click()
  expect(state.writes.at(-1).body).toMatchObject({ providerConnectionId: 'connection-2', modelName: 'discovered-model', apiKey: '' })
})

test('首次添加无密钥本地连接会填入主配置，仍需明确保存生效', async ({ page }) => {
  const state = await setup(page, { emptyConnections: true })
  await page.getByRole('button', { name: '添加服务商', exact: true }).click()
  const dialog = page.getByRole('dialog', { name: '管理服务商', exact: true })
  await dialog.getByLabel('连接名称', { exact: true }).fill('本机模型')
  await dialog.getByLabel('API 地址', { exact: true }).fill('http://127.0.0.1:1234/v1')
  await dialog.getByLabel('新增模型 ID', { exact: true }).fill('local-model')
  await dialog.getByRole('button', { name: '添加模型', exact: true }).click()
  await dialog.getByRole('button', { name: '保存连接', exact: true }).click()
  await expect(dialog.locator('.connection-list')).toContainText('本机模型')
  await dialog.getByRole('button', { name: '关闭', exact: true }).click()
  await expectModel(page, 'local-model')
  expect(state.writes.filter(w => w.path === '/api/config/ai')).toHaveLength(0)
  await page.getByRole('button', { name: '保存配置', exact: true }).click()
  expect(state.writes.at(-1).body).toMatchObject({ providerConnectionId: 'connection-0', modelName: 'local-model', apiKey: '' })
})

test('中国与国际模板可搜索选用，Gemini 自动填入原生协议且不沿用上一模板密钥', async ({ page }) => {
  const state = await setup(page)
  await page.getByRole('button', { name: '添加服务商', exact: true }).click()
  const dialog = page.getByRole('dialog', { name: '管理服务商', exact: true })
  const template = dialog.getByRole('combobox', { name: '服务商模板', exact: true })
  await template.click()
  await expect(page.getByText('中国服务商', { exact: true })).toBeVisible()
  await expect(page.getByText('国际服务商', { exact: true })).toBeVisible()
  await page.getByRole('option', { name: 'DeepSeek', exact: true }).click()
  await expect(dialog.getByLabel('API 地址', { exact: true })).toHaveValue('https://api.deepseek.com/v1')
  await expect(dialog.locator('.connection-models')).toContainText('deepseek-flash')
  await expect(dialog.getByRole('link', { name: '官方模型文档' })).toHaveAttribute('href', 'https://api-docs.deepseek.com/quick_start/pricing/')
  await dialog.getByLabel('API Key', { exact: true }).fill('previous-template-key')
  await template.click()
  await page.getByRole('option', { name: 'Google Gemini', exact: true }).click()
  await expect(dialog.getByLabel('API Key', { exact: true })).toHaveValue('')
  await expect(dialog.getByLabel('API 地址', { exact: true })).toHaveValue('https://generativelanguage.googleapis.com/v1beta')
  await expect(dialog.locator('.connection-form')).toContainText('Gemini 原生')
  await dialog.getByLabel('API Key', { exact: true }).fill('gemini-test-key')
  await dialog.getByRole('button', { name: '保存连接', exact: true }).click()
  await expect(dialog.locator('.connection-list')).toContainText('Google Gemini')
  expect(state.writes.at(-1).body).toMatchObject({ templateId: 'gemini', protocol: 'gemini', defaultModel: 'gemini-4-hydrogen' })
})

test('旧连接可补充新内置模型，保留旧模型、显示名、默认模型与密钥', async ({ page }) => {
  const state = await setup(page)
  state.config.connections[0].templateId = 'deepseek'
  state.config.connections[0].models[0].name = '我的日常模型'
  await page.reload()
  await page.getByRole('button', { name: '管理服务商', exact: true }).click()
  const dialog = page.getByRole('dialog', { name: '管理服务商', exact: true })
  await dialog.getByRole('button', { name: '补充最新内置模型', exact: true }).click()
  await expect(dialog.locator('.connection-models')).toContainText('deepseek-flash')
  await expect(dialog.getByLabel('模型 daily-model 的显示名称', { exact: true })).toHaveValue('我的日常模型')
  await expect(dialog.getByLabel('API Key', { exact: true })).toHaveValue('********')
  await dialog.getByRole('button', { name: '保存连接', exact: true }).click()
  await expect(dialog.locator('.connection-editor-heading')).not.toContainText('有未保存修改')
  expect(state.writes.at(-1).body.defaultModel).toBe('daily-model')
  expect(state.writes.at(-1).body.models.map(model => model.id)).toContain('deepseek-v4-pro')
  expect(state.writes.at(-1).body.models.map(model => model.id)).toContain('daily-model')
  expect(state.writes.filter(w => w.path === '/api/config/ai')).toHaveLength(0)
})

test('连接密钥取回期间保持掩码且不重复请求，目标变化后丢弃迟到响应', async ({ page }) => {
  const state = await setup(page)
  state.revealDelay = 500
  await page.getByRole('button', { name: '管理服务商', exact: true }).click()
  const dialog = page.getByRole('dialog', { name: '管理服务商', exact: true })
  const key = dialog.getByLabel('API Key', { exact: true })
  const address = dialog.getByLabel('API 地址', { exact: true })
  await dialog.getByRole('button', { name: '查看已保存值', exact: true }).click()
  await expect(dialog.getByRole('button', { name: '正在读取', exact: true })).toBeDisabled()
  await expect(key).toHaveValue('********')
  await expect(key).toHaveAttribute('type', 'password')
  await expect(dialog.getByRole('button', { name: '查看已保存值', exact: true })).toHaveCount(0)
  await address.fill('https://other.example.test/v1')
  await expect(key).toHaveValue('')
  await address.fill('https://model.example.test/v1')
  await expect(key).toHaveValue('********')
  await page.waitForTimeout(600)
  await expect(key).toHaveValue('********')
  await expect(key).toHaveAttribute('type', 'password')
  expect(state.reveals).toHaveLength(1)
  await dialog.getByRole('button', { name: '查看已保存值', exact: true }).click()
  await expect(key).toHaveValue('sk-synthetic-primary-secret')
})

test('连接密钥小眼睛取回真实值、收起恢复掩码，仅查看后保存仍提交掩码', async ({ page }) => {
  const state = await setup(page)
  await page.getByRole('button', { name: '管理服务商', exact: true }).click()
  const dialog = page.getByRole('dialog', { name: '管理服务商', exact: true })
  const key = dialog.getByLabel('API Key', { exact: true })
  await expect(key).toHaveValue('********')
  await expect(key).toHaveAttribute('type', 'password')
  expect(state.reveals).toEqual([])
  await dialog.getByRole('button', { name: '查看已保存值', exact: true }).click()
  await expect(key).toHaveValue('sk-synthetic-primary-secret')
  await expect(key).toHaveAttribute('type', 'text')
  expect(state.reveals).toMatchObject([{ path: '/api/config/ai/connections/primary/reveal-secret', body: {} }])
  await dialog.getByRole('button', { name: '隐藏', exact: true }).click()
  await expect(key).toHaveValue('********')
  await expect(key).toHaveAttribute('type', 'password')
  await dialog.getByRole('button', { name: '保存连接', exact: true }).click()
  await expect(page.locator('.el-message', { hasText: '连接已保存' })).toBeVisible()
  expect(state.writes.at(-1).body.apiKey).toBe('********')
})

test('连接密钥查看后继续输入提交新值；本地新输入不请求取回接口', async ({ page }) => {
  const state = await setup(page)
  await page.getByRole('button', { name: '管理服务商', exact: true }).click()
  const dialog = page.getByRole('dialog', { name: '管理服务商', exact: true })
  await dialog.getByRole('button', { name: '查看已保存值', exact: true }).click()
  const key = dialog.getByLabel('API Key', { exact: true })
  await expect(key).toHaveValue('sk-synthetic-primary-secret')
  await key.press('End')
  await key.pressSequentially('-rotated')
  await expect(key).toHaveValue('sk-synthetic-primary-secret-rotated')
  await expect(key).toHaveAttribute('type', 'text')
  await dialog.getByRole('button', { name: '保存连接', exact: true }).click()
  await expect(page.locator('.el-message', { hasText: '连接已保存' })).toBeVisible()
  expect(state.writes.at(-1).body.apiKey).toBe('sk-synthetic-primary-secret-rotated')
  await expect(key).toHaveValue('********')
  const revealsBefore = state.reveals.length
  await key.fill('brand-new-local-key')
  await dialog.getByRole('button', { name: '显示', exact: true }).click()
  await expect(key).toHaveAttribute('type', 'text')
  expect(state.reveals).toHaveLength(revealsBefore)
})

test('连接密钥查看后继续输入再换地址，不把已查看内容发往新目标', async ({ page }) => {
  const state = await setup(page)
  await page.getByRole('button', { name: '管理服务商', exact: true }).click()
  const dialog = page.getByRole('dialog', { name: '管理服务商', exact: true })
  const address = dialog.getByLabel('API 地址', { exact: true })
  const key = dialog.getByLabel('API Key', { exact: true })
  await dialog.getByRole('button', { name: '查看已保存值', exact: true }).click()
  await key.press('End')
  await key.pressSequentially('-derived')
  await expect(key).toHaveValue('sk-synthetic-primary-secret-derived')
  await address.fill('https://other.example.test/v1')
  await expect(key).toHaveValue('')
  await address.fill('https://model.example.test/v1')
  // 派生自已保存值得内容不再自动恢复：避免在目标往返间悄悄复用。
  await expect(key).toHaveValue('')
  await expect(key).toHaveAttribute('type', 'password')
})

test('查看连接密钥后切换到无密钥连接，不写入旧目标掩码', async ({ page }) => {
  const state = await setup(page)
  state.config.connections.push({ id: 'local', name: '本地连接', protocol: 'openai', apiBaseUrl: 'http://127.0.0.1:1234/v1', apiKey: '', hasApiKey: false, defaultModel: 'local-model', timeoutSeconds: 60, models: [{ id: 'local-model', name: 'local-model', isManual: true }], updatedAt: '2026-11-13T00:00:00.000Z' })
  await page.reload()
  await page.getByRole('button', { name: '管理服务商', exact: true }).click()
  const dialog = page.getByRole('dialog', { name: '管理服务商', exact: true })
  await dialog.getByRole('button', { name: '查看已保存值', exact: true }).click()
  await expect(dialog.getByLabel('API Key', { exact: true })).toHaveValue('sk-synthetic-primary-secret')
  await dialog.locator('.connection-row').filter({ hasText: '本地连接' }).click()
  await expect(dialog.getByLabel('API Key', { exact: true })).toHaveValue('')
  await expect(dialog.getByLabel('API Key', { exact: true })).toHaveAttribute('type', 'password')
})

test('连接密钥读取失败保持掩码，不把掩码当明文展示', async ({ page }) => {
  const state = await setup(page)
  state.failReveal = true
  await page.getByRole('button', { name: '管理服务商', exact: true }).click()
  const dialog = page.getByRole('dialog', { name: '管理服务商', exact: true })
  const key = dialog.getByLabel('API Key', { exact: true })
  await dialog.getByRole('button', { name: '查看已保存值', exact: true }).click()
  await expect(page.locator('.el-message', { hasText: '测试：读取已保存值失败' })).toBeVisible()
  await expect(key).toHaveValue('********')
  await expect(key).toHaveAttribute('type', 'password')
})

test('搜索密钥小眼睛查看真实值，仅查看保存不改写，编辑后保存新值', async ({ page }) => {
  const state = await setup(page)
  state.config.webSearchEnabled = true
  state.config.externalSearch = { enabled: true, provider: 'deepseek', baseUrl: '', apiKey: '********', maxResults: 5, timeoutSeconds: 8, fallbackToBuiltin: false }
  await page.reload()
  await page.getByRole('radio', { name: '独立搜索服务', exact: true }).locator('..').click()
  await page.getByLabel('回复随机度', { exact: true }).fill('0.8')
  await expect(page.getByRole('button', { name: '保存配置', exact: true })).toBeEnabled()
  const key = page.getByLabel('搜索 API Key', { exact: true })
  await expect(key).toHaveValue('********')
  await page.getByRole('button', { name: '查看已保存值', exact: true }).click()
  await expect(key).toHaveValue('synthetic-saved-search-secret')
  await expect(key).toHaveAttribute('type', 'text')
  expect(state.reveals).toMatchObject([{ path: '/api/config/ai/reveal-search-key', body: {} }])
  await page.getByRole('button', { name: '隐藏', exact: true }).click()
  await expect(key).toHaveValue('********')
  await page.getByRole('button', { name: '保存配置', exact: true }).click()
  await expect(page.locator('.ai-save-status')).toHaveText('当前设置已保存')
  expect(state.writes.at(-1).body.externalSearch.apiKey).toBe('********')
  await page.getByRole('button', { name: '查看已保存值', exact: true }).click()
  await key.press('End')
  await key.pressSequentially('-new')
  await expect(key).toHaveAttribute('type', 'text')
  await page.getByRole('button', { name: '保存配置', exact: true }).click()
  await expect(page.locator('.ai-save-status')).toHaveText('当前设置已保存')
  expect(state.writes.at(-1).body.externalSearch.apiKey).toBe('synthetic-saved-search-secret-new')
})

test('搜索地址或服务商变更后不允许查看旧配置的密钥', async ({ page }) => {
  const state = await setup(page)
  state.config.webSearchEnabled = true
  state.config.externalSearch = { enabled: true, provider: 'deepseek', baseUrl: '', apiKey: '********', maxResults: 5, timeoutSeconds: 8, fallbackToBuiltin: false }
  await page.reload()
  await page.getByLabel('服务地址', { exact: true }).fill('https://new-search.example.test')
  await page.getByRole('button', { name: '查看已保存值', exact: true }).click()
  await expect(page.locator('.el-message', { hasText: '搜索服务商或地址已变更' })).toBeVisible()
  await expect(page.getByLabel('搜索 API Key', { exact: true })).toHaveAttribute('type', 'password')
  await page.locator('.el-select').filter({ has: page.getByLabel('搜索服务商', { exact: true }) }).click()
  await page.getByRole('option', { name: 'Tavily', exact: true }).click()
  await expect(page.getByLabel('搜索 API Key', { exact: true })).toHaveValue('')
  expect(state.reveals).toEqual([])
})

test('连接编辑清理跨地址密钥，恢复原地址与默认超时后可保存', async ({ page }) => {
  const state = await setup(page)
  await page.getByRole('button', { name: '管理服务商', exact: true }).click()
  const dialog = page.getByRole('dialog', { name: '管理服务商', exact: true })
  const address = dialog.getByLabel('API 地址', { exact: true })
  const key = dialog.getByLabel('API Key', { exact: true })
  await expect(key).toHaveValue('********')
  await address.fill('https://other.example.test/v1')
  await expect(key).toHaveValue('')
  await expect(page.getByText('接口地址已更换，请重新填写 API Key 与自定义请求头')).toBeVisible()
  await address.fill('https://model.example.test/v1')
  await expect(key).toHaveValue('********')
  await dialog.getByRole('button', { name: '高级连接选项', exact: true }).click()
  const timeout = dialog.getByLabel('连接超时（秒）', { exact: true })
  await expect(timeout).toHaveValue('60')
  await timeout.fill('')
  await timeout.press('Tab')
  await expect(timeout).toHaveValue('60')
  await dialog.getByRole('button', { name: '保存连接', exact: true }).click()
  const saved = state.writes.filter(write => write.path === '/api/config/ai/connections/primary').at(-1)
  expect(saved.body.timeoutSeconds).toBe(60)
})

test('网络出口默认直连，开启系统代理后保存并回读', async ({ page }) => {
  const state = await setup(page)
  const toggle = page.getByRole('switch', { name: '允许使用系统代理', exact: true })
  const clickable = page.locator('.ai-network-outlet .el-switch')
  await expect(toggle).toHaveAttribute('aria-checked', 'false')
  await clickable.click()
  await expect(toggle).toHaveAttribute('aria-checked', 'true')
  await page.getByRole('button', { name: '保存网络设置', exact: true }).click()
  await expect(page.getByText('网络出口设置已保存')).toBeVisible()
  expect(state.writes.find(write => write.path === '/api/config/network').body).toEqual({ allowSystemProxy: true })
  expect(state.allowSystemProxy).toBe(true)
})

test('切回连接恢复上次模型，收藏按连接保存', async ({ page }) => {
  await setup(page)
  await selectModel(page, 'snapshot-model')
  await modelSelect(page).click()
  await page.getByRole('button', { name: '收藏 snapshot-model', exact: true }).click()
  await page.keyboard.press('Escape')
  const provider = connectionSelect(page)
  await provider.click()
  await page.getByRole('option', { name: /示例服务商/ }).click()
  await selectModel(page, 'draft-model')
  await provider.click()
  await page.getByRole('option', { name: /主账号/ }).click()
  await expectModel(page, 'snapshot-model')
  const preferences = await page.evaluate(() => JSON.parse(localStorage.getItem('mutter.ai-model-preferences.v1')))
  expect(preferences.favorites).toEqual([{ connectionId: 'primary', modelId: 'snapshot-model' }])
  expect(preferences.last).toMatchObject({ primary: 'snapshot-model', alternate: 'draft-model' })
})

test('编辑预设可以切换连接和模型，并清空旧搜索策略', async ({ page }) => {
  const state = await setup(page)
  await page.getByRole('button', { name: '预设库', exact: true }).click()
  const library = page.getByRole('dialog', { name: 'AI 配置预设', exact: true })
  await library.getByRole('button', { name: /更多操作/ }).click()
  await page.getByRole('menuitem', { name: '编辑预设', exact: true }).click()
  const dialog = page.getByRole('dialog', { name: '编辑预设', exact: true })
  await dialog.getByTestId('preset-edit-connection-select').click()
  await page.getByRole('option', { name: /示例服务商/ }).click()
  await expect(dialog.getByTestId('preset-edit-provider-model-summary')).toContainText('other-model')
  const preferences = await page.evaluate(() => JSON.parse(localStorage.getItem('mutter.ai-model-preferences.v1') || '{}'))
  expect(preferences.recent ?? []).toEqual([])
  expect(preferences.last ?? {}).toEqual({})
  await dialog.getByRole('button', { name: '保存', exact: true }).click()
  await expect(dialog).toBeHidden()
  expect(state.writes.at(-1).body.config).toMatchObject({
    providerConnectionId: 'alternate', modelName: 'other-model', temperature: 0.7, personality: 'helper',
    webSearchEndpoint: '', webSearchShape: ''
  })
  expect(state.writes.every(w => w.path !== '/api/config/ai')).toBe(true)
})

for (const width of [390, 1440]) {
  test(`服务商管理在 ${width}px 下可编辑且无横向溢出`, async ({ page }) => {
    await page.setViewportSize({ width, height: 1000 })
    await setup(page)
    await page.getByRole('button', { name: '管理服务商', exact: true }).click()
    const dialog = page.getByRole('dialog', { name: '管理服务商', exact: true })
    await expect(dialog.getByLabel('连接名称', { exact: true })).toHaveValue('主账号')
    expect(await dialog.locator('.el-dialog').evaluate(el => el.scrollWidth <= el.clientWidth + 1)).toBe(true)
    expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBeLessThanOrEqual(width)
    await expect(dialog.locator('.el-dialog')).toHaveCSS('opacity', '1')
    if (process.env.MUTTER_UI_SCREENSHOTS) await page.screenshot({ path: `../artifacts/ai-settings/connections-${width}.png`, animations: 'disabled' })
  })
}

test('服务商填入、零值、草稿保存和重新加载', async ({ page }) => {
  const state = await setup(page)
  await connectionSelect(page).click()
  await page.getByRole('option', { name: /示例服务商/ }).click()
  await expectModel(page, 'other-model')
  await expect(page.locator('.picker-summary')).toContainText('密钥已配置')
  await page.getByLabel('回复随机度', { exact: true }).fill('0')
  await page.getByLabel('附图张数', { exact: true }).fill('0')
  await page.getByLabel('群记忆用于回复', { exact: true }).locator('..').click()
  await page.getByRole('button', { name: '保存配置', exact: true }).click()
  await expect(page.locator('.ai-save-status')).toHaveText('当前设置已保存')
  expect(state.writes[0].body).toMatchObject({ providerConnectionId: 'alternate', modelName: 'other-model', apiKey: '', temperature: 0, maxAttachedImages: 0, groupMemoryInjectionEnabled: false })
  expect(state.writes[0].body).not.toHaveProperty('availableProviders')
  await selectModel(page, 'draft-model')
  await page.getByRole('button', { name: '重新加载', exact: true }).click()
  await page.locator('.el-message-box').getByRole('button', { name: '继续编辑', exact: true }).click()
  await expectModel(page, 'draft-model')
  await page.getByRole('button', { name: '重新加载', exact: true }).click()
  await page.locator('.el-message-box').getByRole('button', { name: '放弃修改', exact: true }).click()
  await expectModel(page, 'other-model')
})

test('界面精度调整后显示待保存，允许确认并保存调整值', async ({ page }) => {
  const state = await setup(page, { initialTemperature: 0.75 })
  await expect(page.getByLabel('回复随机度', { exact: true })).toHaveValue('0.8')
  await expect(page.locator('.ai-save-status')).toHaveText('有修改未保存')
  await expect(page.getByRole('button', { name: '保存配置', exact: true })).toBeEnabled()
  await page.getByRole('button', { name: '重新加载', exact: true }).click()
  await page.locator('.el-message-box').getByRole('button', { name: '继续编辑', exact: true }).click()
  expect(state.config.temperature).toBe(0.75)
  await page.getByRole('button', { name: '保存配置', exact: true }).click()
  await expect(page.locator('.ai-save-status')).toHaveText('当前设置已保存')
  expect(state.writes[0].body.temperature).toBe(0.8)
})

test('读取失败阻止空表单覆盖，保存失败保留草稿', async ({ page }) => {
  const state = await setup(page, { failLoad: true })
  await expect(page.locator('.ai-load-error')).toBeVisible()
  await expect(page.getByLabel('模型名称', { exact: true })).toBeDisabled()
  await expect(page.getByRole('button', { name: '保存配置', exact: true })).toBeDisabled()
  state.failLoad = false
  await page.getByRole('button', { name: '重新读取', exact: true }).click()
  await expect(page.getByLabel('模型名称', { exact: true })).toBeEnabled()
  await selectModel(page, 'keep-draft')
  state.failSave = true
  await page.getByRole('button', { name: '保存配置', exact: true }).click()
  await expect(page.getByText('测试：保存失败', { exact: true })).toBeVisible()
  await expectModel(page, 'keep-draft')
  await expect(page.locator('.ai-save-status')).toHaveText('有修改未保存')
  state.failSave = false
  await page.getByRole('button', { name: '保存配置', exact: true }).click()
  await expect(page.locator('.ai-save-status')).toHaveText('当前设置已保存')
})

test('预算冲突自动展开，空数字不允许保存', async ({ page }) => {
  const state = await setup(page)
  await page.getByLabel('回复随机度', { exact: true }).fill('')
  await page.getByLabel('模型名称', { exact: true }).click()
  await expect(page.locator('.ai-form-error')).toContainText('回复随机度')
  await expect(page.getByRole('button', { name: '保存配置', exact: true })).toBeDisabled()
  await page.getByLabel('回复随机度', { exact: true }).fill('0.7')
  await page.getByLabel('回复输出上限', { exact: true }).fill('32768')
  await page.getByLabel('模型名称', { exact: true }).click()
  await expect(page.getByLabel('输入预算', { exact: true })).toBeVisible()
  await expect(page.locator('.ai-form-error')).toContainText('模型上下文容量不足')
  expect(state.writes).toHaveLength(0)
})

test('保存预设记录草稿；应用预设确认后立即保存', async ({ page }) => {
  const state = await setup(page)
  await selectModel(page, 'snapshot-model')
  await page.getByRole('button', { name: '存为预设', exact: true }).click()
  const dialog = page.getByRole('dialog', { name: '保存为预设', exact: true })
  await dialog.getByLabel('名称', { exact: true }).fill('我的配置')
  await dialog.getByRole('button', { name: '保存', exact: true }).click()
  await expect(dialog).toBeHidden()
  expect(state.writes).toHaveLength(1)
  expect(state.writes[0]).toMatchObject({ path: '/api/config/ai/presets', body: { name: '我的配置', includeApiKey: false, config: { modelName: 'snapshot-model' } } })
  await expect(page.locator('.ai-save-status')).toHaveText('有修改未保存')
  await page.locator('.el-select').filter({ has: page.getByLabel('配置预设', { exact: true }) }).click()
  await page.getByRole('option', { name: /日常配置/ }).click()
  await page.locator('.ai-preset-toolbar').getByRole('button', { name: '应用并保存', exact: true }).click()
  await expect(page.locator('.el-message-box')).toContainText('未保存修改')
  await page.locator('.el-message-box').getByRole('button', { name: '取消', exact: true }).click()
  expect(state.writes).toHaveLength(1)
  await page.locator('.ai-preset-toolbar').getByRole('button', { name: '应用并保存', exact: true }).click()
  await page.locator('.el-message-box').getByRole('button', { name: '应用并保存', exact: true }).click()
  await expectModel(page, 'preset-model')
  await expect(page.locator('.picker-summary')).toContainText('密钥已配置')
  await expect(page.locator('.ai-save-status')).toHaveText('当前设置已保存')
})

test('预设库的编辑、覆盖、复制和删除保留各自的保存范围', async ({ page }) => {
  const state = await setup(page)
  await selectModel(page, 'library-draft')
  await page.getByRole('button', { name: '预设库', exact: true }).click()
  const library = page.getByRole('dialog', { name: 'AI 配置预设', exact: true })
  const item = library.locator('article').first()
  const command = async name => {
    await item.getByRole('button', { name: /更多操作/ }).click()
    const menuItem = page.getByRole('menuitem', { name, exact: true })
    await menuItem.click()
    await expect(menuItem).toBeHidden()
  }
  await command('编辑预设')
  const edit = page.getByRole('dialog', { name: '编辑预设', exact: true })
  await edit.getByLabel('名称', { exact: true }).fill('改名后的预设')
  await edit.getByLabel('备注', { exact: true }).fill('新的备注')
  await edit.getByRole('button', { name: '保存', exact: true }).click()
  await expect(edit).toBeHidden()
  await expect(item).toContainText('改名后的预设')
  await command('用当前表单覆盖')
  await expect(page.locator('.el-message-box')).toContainText('未保存修改')
  await page.locator('.el-message-box').getByRole('button', { name: '覆盖', exact: true }).click()
  await expect(item).toContainText('library-draft')
  expect(state.writes.at(-1).body.config.modelName).toBe('library-draft')
  expect(state.writes.every(write => write.path !== '/api/config/ai')).toBe(true)
  await command('复制预设')
  const copy = library.locator('article').filter({ hasText: '改名后的预设副本' })
  await expect(copy).toBeVisible()
  await copy.getByRole('button', { name: /更多操作/ }).click()
  await page.getByRole('menuitem', { name: '删除预设', exact: true }).click()
  await page.locator('.el-message-box').getByRole('button', { name: '删除', exact: true }).click()
  await expect(copy).toHaveCount(0)
  await library.getByRole('button', { name: '关闭', exact: true }).click()
  await expectModel(page, 'library-draft')
  await expect(page.locator('.ai-save-status')).toHaveText('有修改未保存')
})

test('切换搜索通道保留参数；测试当前草稿不会保存或丢失修改', async ({ page }) => {
  const state = await setup(page)
  await selectModel(page, 'unsaved-model')
  await page.getByRole('radio', { name: '独立搜索服务', exact: true }).locator('..').click()
  await expect(page.getByLabel('搜索 API Key', { exact: true })).toBeDisabled()
  await page.locator('.el-select').filter({ has: page.getByLabel('搜索服务商', { exact: true }) }).click()
  await page.getByRole('option', { name: 'Tavily', exact: true }).click()
  await page.getByLabel('搜索 API Key', { exact: true }).fill('synthetic-search-key')
  await page.getByRole('radio', { name: '模型内建搜索', exact: true }).locator('..').click()
  await page.getByRole('radio', { name: '独立搜索服务', exact: true }).locator('..').click()
  await expect(page.getByLabel('搜索 API Key', { exact: true })).toHaveValue('synthetic-search-key')
  await page.getByRole('button', { name: '测试搜索', exact: true }).click()
  const report = page.getByRole('dialog', { name: '测试搜索 · 独立搜索服务', exact: true })
  await expect(report.getByRole('link', { name: /合成检索结果/ })).toBeVisible()
  await report.getByRole('button', { name: '关闭', exact: true }).click()
  await expectModel(page, 'unsaved-model')
  expect(state.probes[0]).toMatchObject({ provider: 'tavily', apiKey: 'synthetic-search-key', maxResults: 5 })
  expect(state.writes).toHaveLength(0)
  await page.getByRole('button', { name: '保存配置', exact: true }).click()
  await expect(page.locator('.ai-save-status')).toHaveText('当前设置已保存')
  expect(state.writes[0].body.externalSearch).toMatchObject({ enabled: true, provider: 'tavily', apiKey: 'synthetic-search-key' })
})

test('内建搜索探测保留实测报告和选用保存功能', async ({ page }) => {
  const state = await setup(page)
  await page.getByRole('button', { name: '检测联网搜索', exact: true }).click()
  const report = page.getByRole('dialog', { name: '联网搜索探测报告', exact: true })
  await expect(report.getByText('合成验证结果', { exact: true })).toBeVisible()
  expect(state.probes[0].stopOnVerified).toBe(true)
  await report.getByRole('button', { name: '完整检测', exact: true }).click()
  await expect(report.getByRole('row').filter({ hasText: 'web_search_options' })).toContainText('证据不足')
  expect(state.probes[1].stopOnVerified).toBe(false)
  expect(state.writes).toHaveLength(0)
  await report.getByRole('row').filter({ hasText: 'enable_search' }).getByRole('button', { name: '选用', exact: true }).click()
  await expect(report.getByRole('button', { name: '已选用', exact: true })).toBeVisible()
  await expect.poll(() => state.writes.length).toBe(1)
  expect(state.writes[0].body).toMatchObject({ webSearchEnabled: true, webSearchShape: 'enable_search', webSearchEndpoint: 'openai' })
})

test('DeepSeek 原生策略可选用，独立搜图提示附件发送范围', async ({ page }) => {
  const state = await setup(page)
  state.probeResults = [{
    shape: 'deepseek_web_search', endpoint: 'openai', description: 'DeepSeek 原生联网搜索',
    status: 'verified', imageStatus: 'verified', groundingField: 'server_tool_calls'
  }]
  await page.getByRole('button', { name: '检测联网搜索', exact: true }).click()
  const report = page.getByRole('dialog', { name: '联网搜索探测报告', exact: true })
  await expect(report).toContainText('server_tool_calls')
  await report.getByRole('button', { name: '选用', exact: true }).click()
  await expect(report.getByRole('button', { name: '已选用', exact: true })).toBeVisible()
  expect(state.writes[0].body).toMatchObject({ webSearchShape: 'deepseek_web_search', webSearchEndpoint: 'openai' })
  await report.getByRole('button', { name: '关闭', exact: true }).click()
  await page.getByRole('radio', { name: '模型内建搜索', exact: true }).locator('..').click()
  await expect(page.locator('.ai-builtin-search')).toContainText('DeepSeek 原生联网搜索')
  await page.getByRole('radio', { name: '独立搜索服务', exact: true }).locator('..').click()
  await page.locator('.el-select').filter({ has: page.getByLabel('搜索服务商', { exact: true }) }).click()
  await page.getByRole('option', { name: 'DeepSeek 搜索', exact: true }).click()
  await expect(page.getByText(/首张可用图片发送给搜索服务/)).toBeVisible()
})

test('Responses 搜索报告提示独立搜索入口并保存已验证的策略', async ({ page }) => {
  const state = await setup(page)
  const launch = page.getByRole('button', { name: '检测联网搜索', exact: true })
  const report = page.getByRole('dialog', { name: '联网搜索探测报告', exact: true })
  const row = { shape: 'responses_web_search', endpoint: 'openai_responses', description: 'OpenAI Responses /responses + web_search' }
  state.probeResults = [{ ...row, status: 'no_native_endpoint', note: '该地址或模型无法调用 OpenAI /responses（HTTP 404）' }]
  await launch.click()
  await expect(report.getByText(/可在「优先检索通道」选择「独立搜索服务」/)).toBeVisible()
  await expect(report.getByRole('button', { name: '选用', exact: true })).toBeDisabled()
  await report.getByRole('button', { name: '关闭', exact: true }).click()

  state.probeResults = [{ ...row, status: 'verified', imageStatus: 'image_unconfirmed', groundingField: 'web_search_call' }]
  await launch.click()
  await report.getByRole('button', { name: '选用', exact: true }).click()
  await expect.poll(() => state.writes.length).toBe(1)
  expect(state.writes[0].body).toMatchObject({ webSearchEnabled: true, webSearchShape: row.shape, webSearchEndpoint: row.endpoint })
  await expect(report.getByRole('button', { name: '已选用', exact: true })).toBeVisible()
})

// 桌面/手机、明/暗色各保留代表尺寸，避免完整尺寸笛卡尔积重复同一流程。
for (const [width, darkMode] of [[1440, false], [390, false], [1440, true], [320, true]]) {
  test(`AI 设置布局：${width}px · ${darkMode ? '深色' : '浅色'}`, async ({ page }) => {
    await page.setViewportSize({ width, height: 1080 })
    await page.addInitScript(darkMode => localStorage.setItem('mutter-panel-settings', JSON.stringify({ primaryColor: '#4f46e5', darkMode, compact: false })), darkMode)
    const errors = []
    page.on('pageerror', error => errors.push(error.message))
    await setup(page)
    await page.getByRole('button', { name: /容量与输入预算/ }).click()
    await page.getByRole('radio', { name: '独立搜索服务', exact: true }).locator('..').click()
    await page.getByRole('button', { name: /检索与容错/ }).click()
    await expect(page.getByLabel('检索超时', { exact: true })).toBeVisible()
    expect(await page.locator('.ai-settings select').count()).toBe(0)
    expect(await page.locator('.ai-settings .el-input-number__increase, .ai-settings .el-input-number__decrease').count()).toBe(0)
    const overflowing = await page.locator('.ai-settings .el-card, .ai-settings .ai-field, .ai-settings .el-input, .ai-settings .el-radio-group, .ai-settings .el-switch').evaluateAll(elements => elements.filter(el => el.getBoundingClientRect().left < 0 || el.getBoundingClientRect().right > innerWidth).map(el => el.className))
    expect(overflowing).toEqual([])
    expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBeLessThanOrEqual(width)
    for (const [button, title, cap] of [['预设库', 'AI 配置预设', 760], ['存为预设', '保存为预设', 520], ['查看内置默认提示词', '内置默认系统提示词', 760]]) {
      await page.getByRole('button', { name: button, exact: true }).click()
      const dialog = page.getByRole('dialog', { name: title, exact: true })
      await expect(dialog).toBeVisible()
      await expect.poll(async () => Math.abs((await dialog.locator('.el-dialog').boundingBox()).width - Math.min(cap, width - 32))).toBeLessThanOrEqual(1)
      expect(await dialog.locator('.el-dialog').evaluate(el => el.scrollWidth <= el.clientWidth + 1)).toBe(true)
      await dialog.locator('.el-dialog__headerbtn').click()
      await expect(dialog).toBeHidden()
    }
    expect(errors).toEqual([])
    if (process.env.MUTTER_UI_SCREENSHOTS) {
      await page.setViewportSize({ width, height: 3200 })
      await page.locator('.panel-main').evaluate(el => el.scrollTop = 0)
      await page.screenshot({ path: `../artifacts/ai-settings/${width}-${darkMode ? 'dark' : 'light'}.png`, fullPage: true })
    }
  })
}

test('启用备用连接和模型可保存，保留主配置', async ({ page }) => {
  const state = await setup(page)
  await page.getByText('启用备用模型', { exact: true }).click()
  await page.getByTestId('fallback-connection-select').click()
  await page.getByRole('option', { name: /示例服务商/ }).click()
  await expect(page.getByTestId('fallback-model-select')).toContainText('other-model')
  await page.getByRole('button', { name: '保存配置', exact: true }).click()
  await expect.poll(() => state.writes.at(-1)?.body).toMatchObject({
    providerConnectionId: 'primary', modelName: 'daily-model',
    fallbackConnectionId: 'alternate', fallbackModelName: 'other-model'
  })
})
