import test from 'node:test'
import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
import { parse, compileScript } from 'vue/compiler-sfc'
import { ref, computed, watch } from 'vue'
import { aiSettingsError, normalizeAiSettings, sanitizeAiSettingsForUi, safeHttpUrl } from '../src/aiSettings.js'
import { tokenBudget } from '../src/tokenBudget.js'

test('older AI configurations receive defaults without replacing zero, false or masked keys', () => {
  const form = normalizeAiSettings({ temperature: 0, maxAttachedImages: 0, groupMemoryInjectionEnabled: false, apiKey: 'sk-****', externalSearch: { apiKey: 'search-****', enabled: true } })
  assert.equal(form.temperature, 0)
  assert.equal(form.maxAttachedImages, 0)
  assert.equal(form.groupMemoryInjectionEnabled, false)
  assert.equal(form.apiKey, 'sk-****')
  assert.equal(form.externalSearch.apiKey, 'search-****')
  assert.equal(form.externalSearch.maxResults, 5)
  assert.equal(form.externalSearch.enabled, true)
  assert.equal(form.maxInputTokens, 24576)
  assert.equal(aiSettingsError(form), '')
})

test('fresh defaults are independent, including nested search settings', () => {
  const first = normalizeAiSettings({ externalSearch: null })
  first.externalSearch.maxResults = 10
  assert.equal(normalizeAiSettings().externalSearch.maxResults, 5)
  assert.deepEqual(first.externalSearchStatus, { verifiedAt: null })
})

test('empty numeric controls must not silently save fallback values', () => {
  for (const key of ['temperature', 'maxTokens', 'maxContextMessages', 'maxAttachedImages', 'contextWindowTokens', 'maxInputTokens']) {
    for (const value of [undefined, null, NaN]) {
      const form = normalizeAiSettings({ [key]: value })
      assert.notEqual(aiSettingsError(form), '', `${key}: ${value}`)
    }
  }
})

test('integer limits and the server attachment ceiling are validated', () => {
  assert.match(aiSettingsError(normalizeAiSettings({ maxContextMessages: 2.5 })), /历史消息/)
  assert.match(aiSettingsError(normalizeAiSettings({ ceilingAttachedImages: 4, maxAttachedImages: 5 })), /附图/)
  assert.match(aiSettingsError(normalizeAiSettings({ maxTokens: 63 })), /回复输出/)
  assert.equal(aiSettingsError(normalizeAiSettings({ temperature: 2, maxAttachedImages: 10 })), '')
})

test('context allocations include output and safety reserve', () => {
  assert.match(aiSettingsError(normalizeAiSettings({ contextWindowTokens: 4096 })), /超出容量/)
  assert.equal(aiSettingsError(normalizeAiSettings({ contextWindowTokens: 4096, maxTokens: 2048, maxInputTokens: 1024 })), '')
})

test('external search limits are only validated while the channel is enabled (P1-2)', () => {
  // 关闭通道时字段不渲染：旧数据里的非法值不能阻塞整个 AI 配置的保存
  assert.equal(aiSettingsError(normalizeAiSettings({ externalSearch: { enabled: false, maxResults: null, timeoutSeconds: 31 } })), '')
  assert.equal(aiSettingsError(normalizeAiSettings({ externalSearch: { enabled: false, maxResults: 0, timeoutSeconds: 99 } })), '')
  // 开启时照常校验
  assert.match(aiSettingsError(normalizeAiSettings({ externalSearch: { enabled: true, maxResults: null } })), /检索结果/)
  assert.match(aiSettingsError(normalizeAiSettings({ externalSearch: { enabled: true, timeoutSeconds: 31 } })), /检索超时/)
})

test('missing external search object falls back to defaults instead of throwing', () => {
  const form = normalizeAiSettings()
  delete form.externalSearch
  assert.equal(aiSettingsError(form), '')
})

test('sanitize converges out-of-range legacy values into the UI range', () => {
  const form = normalizeAiSettings({
    temperature: 0.75, contextWindowTokens: 4096, maxTokens: 32768, maxInputTokens: 32768,
    maxContextMessages: 2.5, ceilingAttachedImages: 10, maxAttachedImages: 20,
    externalSearch: { enabled: false, maxResults: 99, timeoutSeconds: null, baseUrl: null, apiKey: null }
  })
  assert.equal(sanitizeAiSettingsForUi(form), true)
  assert.equal(form.temperature, 0.8)
  // 与服务端 NormalizeAndValidateAiConfigInput 同序：容量 → 输出(≤容量-1536) → 输入(512..容量-输出-1024)
  assert.equal(form.maxTokens, 2560)
  assert.equal(form.maxInputTokens, 512)
  assert.equal(form.maxContextMessages, 3)
  assert.equal(form.maxAttachedImages, 10)
  assert.equal(form.externalSearch.maxResults, 10)
  assert.equal(form.externalSearch.timeoutSeconds, 8)
  assert.equal(form.externalSearch.baseUrl, '')
  assert.equal(form.externalSearch.apiKey, '')
  // 收敛后的表单应能直接通过校验，不再出现「显示值与保存值不一致」
  assert.equal(aiSettingsError(form), '')
})

test('sanitize keeps already-valid forms untouched', () => {
  const form = normalizeAiSettings({ temperature: 0.7 })
  assert.equal(sanitizeAiSettingsForUi(form), false)
})

test('normalize tolerates null payloads and null string fields', () => {
  const form = normalizeAiSettings(null)
  assert.equal(form.apiBaseUrl, '')
  assert.equal(form.temperature, 0.7)
  assert.equal(form.externalSearch.maxResults, 5)
  const withNulls = normalizeAiSettings({ externalSearch: { baseUrl: null, apiKey: null, provider: null } })
  assert.equal(withNulls.externalSearch.baseUrl, '')
  assert.equal(withNulls.externalSearch.apiKey, '')
  assert.equal(withNulls.externalSearch.provider, 'searxng')
  assert.equal(withNulls.externalSearchStatus, withNulls.externalSearchStatus)
})

test('small model capacity yields an actionable error instead of an impossible input hint', () => {
  const budget = tokenBudget(normalizeAiSettings({ contextWindowTokens: 4096, maxTokens: 3000, maxInputTokens: 512 }))
  assert.equal(budget.availableInput, 72)
  assert.match(budget.error, /模型上下文容量不足/)
  assert.match(budget.error, /只剩 72 Token/)
  assert.match(budget.error, /请提高上下文容量或降低回复输出上限/)
})

test('safeHttpUrl only lets http/https through', () => {
  assert.equal(safeHttpUrl('https://result.example.test/a?q=1'), 'https://result.example.test/a?q=1')
  assert.equal(safeHttpUrl('http://result.example.test/'), 'http://result.example.test/')
  assert.equal(safeHttpUrl('javascript:alert(1)'), '')
  assert.equal(safeHttpUrl('data:text/html;base64,AAAA'), '')
  assert.equal(safeHttpUrl('vbscript:msgbox'), '')
  assert.equal(safeHttpUrl('not a url'), '')
  assert.equal(safeHttpUrl(''), '')
  assert.equal(safeHttpUrl(null), '')
  assert.equal(safeHttpUrl(undefined), '')
})

// 编译实际持有配置状态的页面，只替换网络与 element-plus。
function compilePage(name) {
  const { descriptor } = parse(readFileSync(new URL(`../src/views/${name}.vue`, import.meta.url), 'utf8'))
  return compileScript(descriptor, { id: name, genDefaultAs: 'TestComponent' })
}
const aiPage = compilePage('AiSettings')
const networkPage = compilePage('NetworkSettings')
const flush = () => new Promise(resolve => setImmediate(resolve))

async function createPage(t, { initialModel = 'base-model', script = aiPage } = {}) {
  const setupBody = script.content.slice(script.content.indexOf('const TestComponent ='))
  const state = {
    config: normalizeAiSettings({ modelName: initialModel, providerConnectionId: 'connection-a',
      connections: [{ id: 'connection-a', name: 'Test connection', models: [initialModel, 'changed-model', 'dirty-model'].map(id => ({ id, name: id })) }],
      availableProviders: [], availableCharacters: [] }),
    presets: []
  }
  const messages = []
  const messageApi = {}
  for (const kind of ['success', 'info', 'warning', 'error']) {
    messageApi[kind] = (text) => messages.push({ kind, text: String(text?.message ?? text) })
  }
  let failConfigGet = false
  let failSave = false
  let failNetworkGet = false
  let networkProxy = false
  const writes = []
  const api = {
    async get(url) {
      if (url === '/config/ai') {
        if (failConfigGet) { failConfigGet = false; throw Object.assign(new Error('503'), { response: { status: 503 } }) }
        return { data: state.config }
      }
      if (url === '/config/ai/presets') return { data: state.presets }
      if (url === '/config/characters') return { data: [] }
      if (url === '/config/network') {
        if (failNetworkGet) { failNetworkGet = false; throw Object.assign(new Error('503'), { response: { status: 503 } }) }
        return { data: { allowSystemProxy: networkProxy } }
      }
      throw new Error(`unexpected GET ${url}`)
    },
    async put(url, body) {
      if (url === '/config/ai') {
        if (failSave) { failSave = false; throw Object.assign(new Error('503'), { response: { status: 503 } }) }
        writes.push({ url, body })
        state.config = { ...state.config, ...body }
        return { data: {} }
      }
      if (url === '/config/network') {
        writes.push({ url, body })
        networkProxy = body.allowSystemProxy
        return { data: {} }
      }
      throw new Error(`unexpected PUT ${url}`)
    },
    async post(url) { throw new Error(`unexpected POST ${url}`) },
    async delete(url) { throw new Error(`unexpected DELETE ${url}`) }
  }
  const mounts = [], unmounts = []
  const modules = {
    vue: { ref, computed, watch, onMounted: fn => mounts.push(fn), onBeforeUnmount: fn => unmounts.push(fn) },
    'element-plus': {
      ElMessage: messageApi,
      ElMessageBox: { confirm: async () => { throw new Error('cancel') } }
    },
    '@element-plus/icons-vue': new Proxy({}, { get: (_target, name) => ({ name: String(name) }) }),
    '../api': { default: api },
    '../tokenBudget': await import('../src/tokenBudget.js'),
    '../useUnsavedChanges': { useUnsavedChanges: () => async () => true },
    '../paramHelp': await import('../src/paramHelp.js'),
    '../components/ParamHelpButton.vue': { name: 'ParamHelpButton', render: () => null },
    '../components/ParamHelpDrawer.vue': { name: 'ParamHelpDrawer', render: () => null },
    '../components/AiSettingField.vue': { name: 'AiSettingField', render: () => null },
    '../aiSettings': await import('../src/aiSettings.js')
  }
  const imports = Object.values(script.imports)
  const component = new Function(...imports.map(binding => binding.local),
    `${setupBody}\nreturn TestComponent.setup({}, { expose() {} })`)(
    ...imports.map(binding => modules[binding.source]?.[binding.imported]))
  t.after(() => unmounts.forEach(fn => fn()))
  mounts.forEach(fn => fn())
  await flush()
  return { component, state, messages, writes, setConfigGetFailure: () => { failConfigGet = true }, setSaveFailure: () => { failSave = true }, failNetwork: () => { failNetworkGet = true } }
}

test('page harness mounts the real setup', async t => {
  const { component } = await createPage(t)
  assert.equal(component.ready.value, true)
  assert.equal(component.loadError.value, false)
  assert.equal(component.isDirty.value, false)
})

test('PUT 成功但回读失败后，表单不再永久假脏（P1-3）', async t => {
  const { component, state, messages, writes, setConfigGetFailure } = await createPage(t)
  component.form.value.modelName = 'changed-model'
  assert.equal(component.isDirty.value, true)
  setConfigGetFailure()
  const ok = await component.save()
  assert.equal(ok, true)
  // PUT 已被服务端接受（state.config 已合并），回读失败不能让 UI/路由守卫继续认为未保存
  assert.equal(component.isDirty.value, false)
  assert.equal(component.loadError.value, false, '回读失败只提示，不置顶「读取配置失败」横幅')
  assert.equal(state.config.modelName, 'changed-model')
  assert.equal(writes.length, 1)
  assert.ok(messages.some(m => m.kind === 'warning' && m.text.includes('配置已保存，但读取最新配置失败')))
})

test('读取后的精度调整保留服务器基线，失败可重试，保存后才清除草稿', async t => {
  const { component, state, writes, setSaveFailure } = await createPage(t)
  state.config = { ...state.config, temperature: 0.75 }
  await component.reloadConfig()
  assert.equal(component.form.value.temperature, 0.8)
  assert.equal(JSON.parse(component.baseline.value).temperature, 0.75)
  assert.equal(component.isDirty.value, true)
  assert.equal(component.formError.value, '')
  setSaveFailure()
  assert.equal(await component.save(), false)
  assert.equal(component.isDirty.value, true)
  assert.equal(state.config.temperature, 0.75)
  assert.equal(await component.save(), true)
  assert.equal(writes[0].body.temperature, 0.8)
  assert.equal(state.config.temperature, 0.8)
  assert.equal(component.isDirty.value, false)
})

test('畸形响应（缺少可选字段列表）不建立基线，也不清掉已有草稿', async t => {
  const { component, state } = await createPage(t, { initialModel: 'base-model' })
  state.config = {}
  await component.reloadConfig()
  assert.equal(component.loadError.value, true, '空对象必须按读取失败处理')
  assert.equal(component.ready.value, true, '不能清掉已有基线')
  assert.equal(component.form.value.modelName, 'base-model', '不能被空表单覆盖')
})

test('切换搜索服务商清空 Key 与地址并提示重填（P1-4）', async t => {
  const { component, messages } = await createPage(t)
  component.form.value.externalSearch.enabled = true
  component.form.value.externalSearch.provider = 'tavily'
  component.form.value.externalSearch.apiKey = 'search-****'
  component.form.value.externalSearch.baseUrl = 'https://old-search.example.test'
  await component.onSearchProviderChange()
  assert.equal(component.form.value.externalSearch.apiKey, '')
  assert.equal(component.form.value.externalSearch.baseUrl, '')
  assert.match(component.formError.value, /API Key/, '保存前就提示必须重填当前服务商的 Key')
  assert.ok(messages.some(m => m.kind === 'info' && m.text.includes('已切换搜索服务商')))
})

test('选用保存失败时回滚联网策略选择，按钮回到「选用」（P2-7）', async t => {
  const { component, messages, setSaveFailure } = await createPage(t)
  assert.equal(component.form.value.webSearchShape, '')
  setSaveFailure()
  await component.applyProbe({ status: 'verified', shape: 'enable_search', imageStatus: 'not_tested' })
  assert.equal(component.form.value.webSearchShape, '')
  assert.equal(component.form.value.webSearchEndpoint, '')
  assert.equal(component.form.value.webSearchEnabled, false)
  assert.ok(messages.some(m => m.kind === 'error' && m.text.includes('已回退')))
})

test('内建搜索报告立即更新当前目标的验证状态，不改脏标记或伪造带图结论', async t => {
  const { component } = await createPage(t)
  component.form.value.webSearchShape = 'enable_search'
  const done = (imageStatus, status = 'verified') => component.handleProbeEvent({
    type: 'done', report: { reachable: true, results: [{ shape: 'enable_search', status, imageStatus }] }
  })
  assert.equal(component.builtinImageCapable.value, null)
  assert.equal(component.builtinTextLabel.value, '文字联网待验证')
  done('verified')
  assert.equal(component.builtinTargetStale.value, false)
  assert.equal(component.builtinTextLabel.value, '文字已验证')
  assert.equal(component.builtinImageCapable.value, true)
  done('image_rejected')
  assert.equal(component.builtinImageCapable.value, false)
  done('not_tested')
  assert.equal(component.builtinImageCapable.value, null)
  component.form.value.webSearchImageCapable = true
  done('image_unconfirmed')
  assert.equal(component.builtinImageCapable.value, true, '图片识别不确定时沿用明确的已保存证据')
  component.form.value.webSearchImageCapable = null
  done('verified', 'rejected')
  assert.equal(component.builtinProbeResult.value.status, 'rejected')
  assert.equal(component.builtinTextLabel.value, '文字联网被上游拒绝')
  assert.equal(component.builtinImageCapable.value, null)
  component.handleProbeEvent({ type: 'done', report: { reachable: true, results: [] } })
  assert.equal(component.builtinTextLabel.value, '本次报告未含该策略')
  component.form.value.modelName = 'dirty-model'
  assert.equal(component.builtinTargetStale.value, true)
  assert.equal(component.isDirty.value, true)
  component.form.value.modelName = 'base-model'
  assert.equal(component.builtinTargetStale.value, false)
})

test('检测绑定发起时的连接版本，过期报告不能选用', async t => {
  const { component, writes } = await createPage(t)
  component.form.value.apiBaseUrl = 'https://model.example.test/v1'
  component.form.value.providerConnectionVersion = 'version-a'
  let finish
  const pending = new Promise(resolve => { finish = resolve })
  const fetchProbe = t.mock.method(globalThis, 'fetch', async (_url, options) => {
    assert.equal(JSON.parse(options.body).providerConnectionVersion, 'version-a')
    assert.equal(JSON.parse(options.body).stopOnVerified, true)
    return pending
  })
  const probing = component.probeWebSearch()
  component.form.value.providerConnectionVersion = 'version-b'
  const row = { status: 'verified', shape: 'enable_search', imageStatus: 'verified' }
  finish(new Response(JSON.stringify({ type: 'done', report: { reachable: true, results: [row] } }) + '\n'))
  await probing
  assert.equal(fetchProbe.mock.calls.length, 1)
  assert.equal(component.probeTargetChanged.value, true)
  assert.equal(component.currentBuiltinProbe.value, null)
  await component.applyProbe(row)
  assert.equal(writes.length, 0)
  assert.equal(component.form.value.webSearchShape, '')
})

test('网络设置读取失败不提交默认 false，恢复后显示真实状态', async t => {
  const { component, failNetwork, writes } = await createPage(t, { script: networkPage })
  assert.equal(component.network.value.loadFailed, false)
  failNetwork()
  await component.loadNetwork()
  assert.equal(component.network.value.loadFailed, true)
  assert.equal(component.network.value.loading, false)
  await component.saveNetwork()
  assert.equal(writes.some(write => write.url === '/config/network'), false)
  failNetwork()
  await component.loadNetwork()
  assert.equal(component.network.value.loadFailed, true)
  await component.loadNetwork()
  assert.equal(component.network.value.loadFailed, false)
  assert.equal(component.network.value.allowSystemProxy, false)
  component.network.value.allowSystemProxy = true
  await component.saveNetwork()
  assert.deepEqual(writes.find(write => write.url === '/config/network').body, { allowSystemProxy: true })
})

test('表单产生未保存修改后清掉预设选中标记（P2-2）', async t => {
  const { component } = await createPage(t)
  component.selectedPresetId.value = 'p1'
  component.form.value.modelName = 'dirty-model'
  await flush()
  assert.equal(component.selectedPresetId.value, null)
})

test('切换连接按连接记忆预算：切回时恢复上次值，不被另一连接上限永久压小', async t => {
  const { component } = await createPage(t)
  const connectionA = { id: 'connection-a', apiBaseUrl: 'https://a.example.test', apiKey: '********', revision: 'rev-a' }
  const connectionB = { id: 'connection-b', apiBaseUrl: 'https://b.example.test', apiKey: '********', revision: 'rev-b' }
  const modelA = { id: 'base-model', contextWindowTokens: 200000, maxOutputTokens: 32000 }
  const modelB = { id: 'cheap-model', contextWindowTokens: 32768, maxOutputTokens: 4096 }
  // A 上用户手动调整过的预算
  component.form.value.contextWindowTokens = 128000
  component.form.value.maxTokens = 16000
  component.form.value.maxInputTokens = 80000

  // A→B：B 没有快照，按 B 的模型上限收敛
  component.connectionChanged({ connection: connectionB, model: modelB })
  assert.equal(component.form.value.contextWindowTokens, 32768)
  assert.equal(component.form.value.maxTokens, 4096)
  assert.equal(component.form.value.maxInputTokens, 32768 - 4096 - 1024)

  // B→A：恢复 A 离开时的预算，而不是被 B 的上限压小
  component.connectionChanged({ connection: connectionA, model: modelA })
  assert.equal(component.form.value.contextWindowTokens, 128000)
  assert.equal(component.form.value.maxTokens, 16000)
  assert.equal(component.form.value.maxInputTokens, 80000)

  // 在 A 上继续手动编辑后离开：快照保存的是最新编辑值，而不是首次进入时的值
  component.form.value.contextWindowTokens = 160000
  component.form.value.maxTokens = 20000
  component.form.value.maxInputTokens = 100000
  component.connectionChanged({ connection: connectionB, model: modelB })
  // B 也有快照：恢复 B 离开时的预算
  assert.equal(component.form.value.contextWindowTokens, 32768)
  assert.equal(component.form.value.maxTokens, 4096)
  component.connectionChanged({ connection: connectionA, model: modelA })
  assert.equal(component.form.value.contextWindowTokens, 160000)
  assert.equal(component.form.value.maxTokens, 20000)
  assert.equal(component.form.value.maxInputTokens, 100000)
})
