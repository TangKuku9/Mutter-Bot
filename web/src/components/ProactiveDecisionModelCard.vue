<template>
  <el-card shadow="never" class="proactive-decision-card">
    <div class="decision-heading">
      <div>
        <h2>决策模型</h2>
        <p>决策模型先判断是否适合接话，达到阈值后交给 LLM 写话。影子对照只记录判断结果。</p>
      </div>
      <div class="decision-tags">
        <el-tag size="small" :type="loaded?.configured ? 'success' : 'info'" effect="plain">
          {{ loaded?.configured ? '连接已就绪' : '连接未配置' }}
        </el-tag>
        <el-tag size="small" :type="loaded?.verifiedAt ? 'success' : 'warning'" effect="plain">
          {{ loaded?.verifiedAt ? '已验证' : '尚未测试' }}
        </el-tag>
      </div>
    </div>
    <p v-if="loaded" class="decision-meta">已保存全局设置：<b>{{ decisionPathLabel(loaded.path) }}</b><template v-if="loaded.threshold != null"> · 通过阈值 {{ Number(loaded.threshold).toFixed(2) }}</template><span class="decision-meta-note">在「参数与预设」中按全局或分群调整</span></p>

    <el-alert v-if="loadError" type="warning" :closable="false" show-icon class="decision-alert">
      <template #title>决策模型连接暂时无法读取。<el-button link type="primary" @click="refresh()">重试</el-button></template>
    </el-alert>
    <el-alert v-else-if="saveConflict" type="warning" :closable="false" show-icon class="decision-alert">
      <template #title>决策模型连接已更新。重新读取会丢弃当前草稿。
        <el-button link type="primary" :disabled="busy" @click="refresh(true)">重新读取连接</el-button>
      </template>
    </el-alert>
    <el-alert v-else-if="staleVerification" type="warning" :closable="false" show-icon class="decision-alert"
      title="连接目标已修改但尚未保存；保存后需要重新测试连接。" />
    <el-alert v-else-if="incompletePath" type="warning" :closable="false" show-icon class="decision-alert"
      title="当前全局通路已选用决策模型，但连接配置不完整；运行时不会发起决策模型请求。" />

    <div v-loading="loading" class="decision-body">
      <el-form label-position="top" :disabled="busy || !loaded" @submit.prevent>
        <div class="decision-fields">
          <el-form-item label="协议">
            <el-input :model-value="providerLabel" disabled aria-label="决策模型协议" />
          </el-form-item>
          <el-form-item label="模型 ID" for="decision-model-name">
            <el-input id="decision-model-name" v-model="form.model" maxlength="120" placeholder="typesafe/jev-latest"
              aria-describedby="decision-model-name-help" />
          </el-form-item>
          <el-form-item label="接口地址" for="decision-endpoint" class="field-wide">
            <el-input id="decision-endpoint" v-model="form.endpoint" maxlength="500" clearable
              placeholder="https://router.example.com/api/v1/decisions" aria-describedby="decision-endpoint-help" />
          </el-form-item>
          <el-form-item label="API Key" for="decision-api-key" class="field-wide">
            <SecretValueInput ref="keyInput" id="decision-api-key" v-model="form.apiKey" aria-label="决策模型 API Key"
              described-by="decision-key-help" :disabled="busy || !loaded" :target="form.endpoint"
              :target-change-value="sameOrigin ? SECRET_MASK : ''" :reveal="revealKey"
              placeholder="输入决策模型服务商提供的 API Key" />
          </el-form-item>
          <el-form-item label="单次超时（秒）" for="decision-timeout">
            <!-- Element Plus 在挂载时设置 aria-disabled，重建输入框可同步禁用状态。 -->
            <el-input-number :key="busy || !loaded ? 'locked' : 'editable'"
              id="decision-timeout" v-model="form.timeoutSeconds" :min="1" :max="15" :precision="0"
              :controls="false" :disabled="busy || !loaded" aria-label="决策模型单次超时"
              aria-describedby="decision-timeout-help" />
          </el-form-item>
          <el-form-item label="失败策略" for="decision-on-failure">
            <el-select id="decision-on-failure" v-model="form.onFailure" :disabled="busy || !loaded" aria-label="决策模型失败策略">
              <el-option value="fallback_llm" label="退回 LLM 判定" />
              <el-option value="skip" label="跳过本次发言" />
            </el-select>
          </el-form-item>
          <el-form-item label="图片输入" for="decision-include-images" class="field-wide">
            <div class="decision-switch-row">
              <el-switch id="decision-include-images" v-model="form.includeImages" :disabled="busy || !loaded"
                aria-label="决策模型图片输入" aria-describedby="decision-images-help" />
              <span class="decision-switch-label">{{ form.includeImages ? '随请求附带窗口图片' : '仅告诉模型消息是否带图' }}</span>
            </div>
          </el-form-item>
        </div>
        <p id="decision-model-name-help" class="decision-hint">JEV / System One 决策协议：向接口地址 POST model、state 与 questions；支持 /decisions 与 /systemone 端点。</p>
        <p id="decision-endpoint-help" class="decision-hint">填写完整的 /decisions 或 /systemone 端点；仅支持 http/https，请求不跟随重定向。</p>
        <p id="decision-key-help" class="decision-hint">密钥只保存在服务端并以掩码回显；点击小眼睛可查看已保存值。保持掩码或留空会沿用同源已保存密钥，更换服务地址后需重新填写。</p>
        <p id="decision-timeout-help" class="decision-hint">1–15 秒；超时、网络或服务错误按失败策略处理。</p>
        <p id="decision-images-help" class="decision-hint">开启后，把最近窗口里可读取的 PNG/JPEG 静态图以 Base64 随请求发送给决策模型（受「附图张数」限制，最多 4 张）；关闭时只传消息是否带图。需使用支持图片输入的模型（如阿里云 decision-model 或 openjev-latest），图片会发送到外部服务商。</p>
      </el-form>

      <el-alert v-if="testResult" :type="testResult.ok ? 'success' : 'error'" :closable="false" show-icon
        class="decision-test-result" :title="testTitle">
        <span v-if="testResult.ok">{{ testDetail }}</span>
      </el-alert>
      <p v-if="dirty && saveError" class="decision-validation" role="alert">{{ saveError }}</p>

      <footer class="decision-footer">
        <div class="decision-status" aria-live="polite"><span :class="{ dirty }"></span>{{ statusText }}<small v-if="loaded?.verifiedAt">上次验证：{{ formatTime(loaded.verifiedAt) }}</small></div>
        <div class="decision-actions">
          <el-button v-if="dirty" link :disabled="busy" @click="discard">撤销修改</el-button>
          <el-button :loading="testing" :disabled="busy || !loaded || saveConflict || !!connectionError" @click="testConnection">测试决策模型</el-button>
          <el-button type="primary" :loading="saving" :disabled="busy || !loaded || !dirty || saveConflict || !!saveError" @click="save">保存连接</el-button>
        </div>
      </footer>
    </div>
  </el-card>
</template>

<script setup>
import { computed, onMounted, onUnmounted, reactive, ref, watch } from 'vue'
import { ElMessage } from 'element-plus'
import api from '../api'
import { LatestRequest } from '../latestRequest'
import { SECRET_MASK } from '../aiConnections'
import { decisionPathLabel } from '../proactiveParameters'
import {
  DECISION_PROVIDER_LABEL, decisionModelConnectionError, decisionModelDirty, decisionModelFormFrom,
  decisionModelPayload, decisionModelSaveError, decisionModelTargetChanged, decisionModelTestDetail,
  decisionModelTestTitle, decisionModelView, originOf, sameDecisionOrigin
} from '../proactiveDecisionModel'
import SecretValueInput from './SecretValueInput.vue'

const providerLabel = DECISION_PROVIDER_LABEL
const emit = defineEmits(['dirty', 'saved'])

const loaded = ref(null)
const loading = ref(false)
const loadError = ref(false)
const saveConflict = ref(false)
const saving = ref(false)
const testing = ref(false)
const testResult = ref(null)
const keyInput = ref(null)
const form = reactive(decisionModelFormFrom(decisionModelView(null)))
const request = new LatestRequest()
const writes = new AbortController()
let disposed = false
let originCleared = false
let applyingView = false

const dirty = computed(() => decisionModelDirty(form, loaded.value))
const targetChanged = computed(() => decisionModelTargetChanged(form, loaded.value))
const sameOrigin = computed(() => sameDecisionOrigin(form, loaded.value))
const connectionError = computed(() => decisionModelConnectionError(form, loaded.value))
const saveError = computed(() => decisionModelSaveError(form, loaded.value))
const staleVerification = computed(() => dirty.value && !!loaded.value?.verifiedAt && targetChanged.value)
const incompletePath = computed(() => !!loaded.value && loaded.value.path !== 'llm' && !loaded.value.configured)
const busy = computed(() => loading.value || saving.value || testing.value)
const statusText = computed(() => (!loaded.value ? '等待读取连接配置' : dirty.value ? '当前连接有修改未保存' : '连接设置已保存'))
const testTitle = computed(() => decisionModelTestTitle(testResult.value))
const testDetail = computed(() => decisionModelTestDetail(testResult.value))

const applyView = (data, preserveForm = false) => {
  const view = decisionModelView(data)
  // 保留草稿时也保留它对应的版本，避免探测后的回读让旧草稿通过保存检查。
  if (preserveForm && view.revision !== loaded.value?.revision) {
    loaded.value = { ...loaded.value, path: view.path, threshold: view.threshold }
    saveConflict.value = true
    return
  }
  applyingView = true
  loaded.value = view
  saveConflict.value = false
  if (!preserveForm) {
    originCleared = false
    Object.assign(form, decisionModelFormFrom(view))
    keyInput.value?.hide?.()
  }
  applyingView = false
}
const formatTime = value => {
  if (!value) return '-'
  const text = String(value), date = new Date(/[zZ]|[+-]\d\d:?\d\d$/.test(text) ? text : `${text}Z`)
  return Number.isNaN(date.getTime()) ? text : date.toLocaleString('zh-CN', { hour12: false })
}
const payload = () => decisionModelPayload(form)
const revealKey = async () => {
  const { data } = await api.post('/proactive/decision-model/reveal-key', {}, { skipErrorMessage: true, signal: writes.signal })
  return data.value
}

async function refresh(force = false) {
  const preserveForm = !force && dirty.value
  loading.value = true
  try {
    await request.run(signal => api.get('/proactive/decision-model', { signal }), ({ data }) => {
      loadError.value = false
      testResult.value = null
      applyView(data, preserveForm)
    })
  } catch {
    if (!disposed) loadError.value = true
  } finally {
    if (!request.pending) loading.value = false
  }
}

watch(() => originOf(form.endpoint), origin => {
  if (!loaded.value) return
  const savedOrigin = originOf(loaded.value.endpoint)
  const savedHasKey = (loaded.value.apiKey || '').length > 0
  if (savedOrigin && origin !== savedOrigin && form.apiKey === SECRET_MASK) {
    form.apiKey = ''
    originCleared = true
  } else if (origin && origin === savedOrigin && originCleared && savedHasKey && !form.apiKey) {
    form.apiKey = SECRET_MASK
    originCleared = false
  }
})
watch(() => [form.endpoint, form.apiKey, form.model, form.provider, form.timeoutSeconds, form.onFailure, form.includeImages], () => {
  if (!applyingView && testResult.value) testResult.value = null
}, { flush: 'sync' })
watch(dirty, value => emit('dirty', value), { immediate: true, flush: 'sync' })

function discard() {
  if (!loaded.value) return
  Object.assign(form, decisionModelFormFrom(loaded.value))
  originCleared = false
  testResult.value = null
  keyInput.value?.hide?.()
}
async function save() {
  if (!loaded.value || busy.value || !dirty.value || saveConflict.value || saveError.value) return false
  saving.value = true
  try {
    const { data } = await api.put('/proactive/decision-model',
      { ...payload(), revision: loaded.value.revision }, { signal: writes.signal })
    if (disposed) return false
    applyView(data?.config ?? loaded.value)
    testResult.value = null
    emit('saved')
    ElMessage.success(data?.message || '决策模型连接已保存')
    return true
  } catch (error) {
    if (!disposed && error.response?.status === 409) saveConflict.value = true
    return false
  }
  finally { saving.value = false }
}
async function testConnection() {
  if (!loaded.value || busy.value || saveConflict.value || connectionError.value) return
  testing.value = true
  testResult.value = null
  const preserveForm = dirty.value
  try {
    const { data } = await api.post('/proactive/decision-model/test', payload(),
      { skipErrorMessage: true, signal: writes.signal })
    if (disposed) return
    testResult.value = data
    if (data?.ok) {
      // 测试只更新已保存配置的验证时间；保留用户尚未保存的连接草稿。
      await request.run(signal => api.get('/proactive/decision-model', { signal }), ({ data: latest }) => {
        applyView(latest, preserveForm)
      })
    }
  } catch (error) {
    if (!disposed) testResult.value = { ok: false, error: error.response?.data?.error || error.message || '测试失败' }
  } finally {
    testing.value = false
  }
}

defineExpose({ refresh, save })
onMounted(() => refresh(true))
onUnmounted(() => {
  disposed = true
  request.cancel()
  writes.abort()
})
</script>

<style scoped>
.proactive-decision-card { margin-top: 16px; }
.decision-heading { display: flex; justify-content: space-between; align-items: flex-start; flex-wrap: wrap; gap: 12px; }
.decision-heading h2 { margin: 0; font-size: 18px; font-weight: 600; color: var(--panel-text); }
.decision-heading p { margin: 6px 0 0; font-size: 13px; color: var(--panel-text-muted); line-height: 1.6; }
.decision-tags { display: flex; gap: 8px; flex-wrap: wrap; }
.decision-meta { margin: 12px 0 0; color: var(--panel-text-muted); font-size: 12px; line-height: 1.6; }
.decision-meta b { color: var(--panel-text-regular); font-weight: 500; }
.decision-meta-note { margin-left: 8px; color: var(--panel-text-muted); }
.decision-alert { margin-top: 12px; }
.decision-body { margin-top: 16px; }
.decision-fields { display: grid; grid-template-columns: repeat(2, minmax(0, 1fr)); column-gap: 24px; }
.decision-fields .field-wide { grid-column: 1 / -1; }
.decision-fields :deep(.el-form-item) { margin-bottom: 14px; }
.decision-fields :deep(.el-input-number) { width: 180px; max-width: 100%; }
.decision-fields :deep(.el-select) { width: 100%; }
.decision-fields :deep(.el-input__inner) { text-align: left; }
.decision-switch-row { display: flex; align-items: center; gap: 10px; flex-wrap: wrap; min-height: 32px; }
.decision-switch-label { color: var(--panel-text-muted); font-size: 13px; }
.decision-hint { margin: 6px 0 0; color: var(--panel-text-muted); font-size: 12px; line-height: 1.6; }
.decision-test-result { margin-top: 14px; }
.decision-validation { margin: 12px 0 0; color: var(--el-color-danger); font-size: 13px; }
.decision-footer { display: flex; justify-content: space-between; align-items: center; flex-wrap: wrap; gap: 12px; border-top: 1px solid var(--panel-border); padding-top: 16px; margin-top: 16px; }
.decision-status { display: flex; align-items: center; gap: 8px; flex-wrap: wrap; color: var(--panel-text-muted); font-size: 13px; }
.decision-status > span { width: 6px; height: 6px; border-radius: 50%; background: var(--el-color-success); }
.decision-status > span.dirty { background: var(--el-color-warning); }
.decision-status small { font-size: 12px; }
.decision-actions { display: flex; align-items: center; gap: 8px; flex-wrap: wrap; }
.decision-actions :deep(.el-button + .el-button) { margin-left: 0; }
@media (max-width: 760px) {
  .decision-fields { grid-template-columns: 1fr; }
  .decision-actions { width: 100%; justify-content: flex-end; }
}
</style>
