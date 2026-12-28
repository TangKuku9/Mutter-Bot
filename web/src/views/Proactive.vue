<template>
  <div>
    <ProactiveOverview v-model:enabled="form.enabled" :config="savedConfig" :status="status"
      :dirty="dirty" :saving="saving" :refreshing="refreshing" :stale="statusStale" :save-conflict="globalConflict"
      @change="markDirty" @save="save" @refresh="loadAll" @help="openHelp('enabled')" />

    <el-alert v-if="globalConflict" type="warning" :closable="false" show-icon class="global-conflict">
      <template #title>全局择机参数已更新。重新读取会丢弃全局草稿，保留群设置和连接草稿。
        <el-button link type="primary" :disabled="saving || refreshing" @click="loadAll(true)">重新读取全局参数</el-button>
      </template>
    </el-alert>

    <el-alert v-if="form.webSearchEnabled && status.aiWebSearchEnabled === false" type="warning"
      :closable="false" show-icon style="margin-top: 16px">
      <template #title>
        择机联网核实已打开，但「AI 设置」里没有开启联网搜索，改写阶段不会真的检索。
      </template>
    </el-alert>
    <el-alert v-else-if="form.webSearchEnabled && status.aiWebSearchConfigured === false" type="warning"
      :closable="false" show-icon style="margin-top: 16px">
      <template #title>
        联网搜索已开启，但还没有可用的搜索通道：请回「AI 设置」完成探测并选用，否则改写会退化成普通请求。
      </template>
    </el-alert>

    <ProactiveParameters ref="parametersPanel" v-model:global-config="form" :saved-global="savedConfig"
      :saving-global="saving" :refreshing="refreshing" :dirty-global="dirty" :global-conflict="globalConflict"
      @change-global="markDirty" @save-global="save" @reset-global="resetConfig"
      @dirty-groups="groupDirty = $event" @groups-changed="loadStatus().catch(() => {})" />

    <ProactiveDecisionModelCard ref="decisionModelPanel" @dirty="decisionDirty = $event" @saved="onDecisionModelSaved" />

    <el-card shadow="never" style="margin-top: 16px">
      <template #header>
        <div class="card-head">
          <b>决策留痕</b>
          <div>
            <el-select v-model="filterOutcome" size="small" clearable placeholder="全部结论" style="width: 150px"
              @change="reloadLogs">
              <el-option v-for="o in outcomeOptions" :key="o.value" :label="o.label" :value="o.value" />
            </el-select>
            <el-button size="small" style="margin-left: 8px" @click="reloadLogs">刷新</el-button>
          </div>
        </div>
      </template>
      <el-alert v-if="logsError" type="warning" show-icon :closable="false" class="logs-error">
        <template #title>决策留痕读取失败</template>
        <span>下方表格仍是上次成功读取的数据，可能与当前筛选或页码不一致。</span>
        <el-button link type="primary" size="small" @click="loadLogs">重试</el-button>
      </el-alert>
      <el-table :data="logs" size="small" v-loading="logsLoading">
        <el-table-column label="时间" width="160">
          <template #default="{ row }">{{ fmt(row.evaluatedAt) }}</template>
        </el-table-column>
        <el-table-column label="群" width="120" show-overflow-tooltip>
          <template #default="{ row }">{{ row.groupName || row.groupId }}</template>
        </el-table-column>
        <el-table-column prop="messageCount" label="条数" width="60" />
        <el-table-column label="附图" width="60">
          <template #default="{ row }">{{ row.imageCount ? row.imageCount + ' 张' : '-' }}</template>
        </el-table-column>
        <el-table-column label="记忆" width="90">
          <template #default="{ row }">
            <el-tooltip v-if="row.memoryCount" :content="`本次判定注入了 ${row.memoryCount} 条群记忆`" placement="top">
              <span>{{ row.memoryPromptChars }} 字</span>
            </el-tooltip>
            <span v-else>-</span>
          </template>
        </el-table-column>
        <el-table-column label="联网" width="100">
          <template #default="{ row }">
            <el-tooltip v-if="row.searchQuery" :content="`检索词：${row.searchQuery}`" placement="top">
              <el-tag size="small" :type="row.searchUsed ? 'primary' : 'info'">
                {{ row.searchUsed ? '已改写' : '未启用' }}
              </el-tag>
            </el-tooltip>
            <span v-else>-</span>
          </template>
        </el-table-column>
        <el-table-column label="结论" width="120">
          <template #default="{ row }">
            <el-tag size="small" :type="outcomeType(row.outcome)">{{ outcomeLabel(row.outcome) }}</el-tag>
          </template>
        </el-table-column>
        <el-table-column label="决策" width="160">
          <template #default="{ row }">
            <el-tooltip v-if="showDecision(row)" :content="decisionTooltip(row)" :disabled="!decisionTooltip(row)" placement="top">
              <span class="decision-cell">
                <el-tag size="small" :type="decisionSourceType(row.decisionSource)" effect="plain">{{ decisionSourceLabel(row.decisionSource) }}</el-tag>
                <small v-if="row.decisionProbability != null">p={{ fmtProb(row.decisionProbability, row.decisionThreshold) }} / 阈值 {{ fmtProb(row.decisionThreshold) }}</small>
                <small v-else-if="row.decisionThreshold != null">阈值 {{ fmtProb(row.decisionThreshold) }}</small>
              </span>
            </el-tooltip>
            <span v-else>-</span>
          </template>
        </el-table-column>
        <el-table-column label="说了什么 / 为什么没说" min-width="240" show-overflow-tooltip>
          <template #default="{ row }">{{ row.line || row.reason || row.detail || row.topic || '-' }}</template>
        </el-table-column>
        <el-table-column prop="model" label="模型" width="130" show-overflow-tooltip />
        <el-table-column label="tokens" width="90">
          <template #default="{ row }">
            <el-tooltip :content="tokenBreakdown(row)" placement="top">
              <span>{{ totalTokens(row) }}</span>
            </el-tooltip>
          </template>
        </el-table-column>
      </el-table>
      <el-pagination layout="prev, pager, next, total" :total="logTotal" :page-size="pageSize"
        :current-page="page" style="margin-top: 10px" @current-change="onPage" />
    </el-card>

    <ParamHelpDrawer v-model="helpVisible" :title="helpTitle" :lines="helpLines" :current="helpCurrent"
      :index="helpIndex" :total="helpTotal" @step="stepHelp" />
  </div>
</template>

<script setup>
import { ref, computed, onMounted, onUnmounted } from 'vue'
import { ElMessage } from 'element-plus'
import { subscribeRealtime } from '../realtime'
import { LatestRequest } from '../latestRequest'
import { useUnsavedChanges } from '../useUnsavedChanges'
import api from '../api'
import { useParamHelp } from '../paramHelp'
import ParamHelpDrawer from '../components/ParamHelpDrawer.vue'
import ProactiveOverview from '../components/ProactiveOverview.vue'
import ProactiveParameters from '../components/ProactiveParameters.vue'
import ProactiveDecisionModelCard from '../components/ProactiveDecisionModelCard.vue'
import { decisionSourceLabel, formatDecisionProbability as fmtProb } from '../proactiveDecisionModel'
import { defaultProactiveConfig, invalidParameterField } from '../proactiveParameters'

const outcomeMap = {
  sent_passive: ['已插话（被动）', 'success'],
  sent_active: ['已插话（主动）', 'success'],
  skipped_quiet: ['静默时段', 'info'],
  skipped_cooldown: ['间隔未到', 'info'],
  skipped_group_cap: ['单群到量', 'warning'],
  skipped_global_cap: ['全局到量', 'warning'],
  skipped_ai_declined: ['AI 没话可说', 'info'],
  skipped_after_search: ['联网后放弃', 'info'],
  skipped_ai_unavailable: ['AI 不可用', 'warning'],
  skipped_decision_declined: ['决策模型未通过', 'info'],
  skipped_decision_unavailable: ['决策模型不可用', 'warning'],
  failed_decision_call: ['决策模型失败', 'danger'],
  skipped_writer_declined: ['写话阶段留白', 'info'],
  failed_ai_call: ['AI 调用失败', 'danger'],
  skipped_ai_truncated: ['AI 输出被截断', 'warning'],
  skipped_ai_unparsable: ['AI 输出无法解析', 'warning'],
  skipped_ai_busy: ['评估忙', 'info'],
  skipped_stale: ['话题已过期', 'info'],
  skipped_disabled: ['已关闭', 'info'],
  failed_rejected: ['被接收方拒收', 'danger'],
  failed_rate_limited: ['触顶频控', 'danger'],
  failed_no_channel: ['无可用的发送通道', 'danger'],
  delivery_unknown: ['平台结果未确认', 'warning'],
  failed_api_error: ['发送失败', 'danger']
}

const outcomeOptions = Object.entries(outcomeMap).map(([value, v]) => ({ value, label: v[0] }))

const form = ref(emptyForm())
const savedConfig = ref(null)
const globalConflict = ref(false)
const status = ref({})
const statusStale = ref(false)
const refreshing = ref(false)
const logs = ref([])
const logTotal = ref(0)
const page = ref(1)
const pageSize = 30
const filterOutcome = ref('')
const saving = ref(false)
const logsLoading = ref(false)
const logsError = ref(false)
const dirty = ref(false), groupDirty = ref(false), decisionDirty = ref(false)
const parametersPanel = ref(null), decisionModelPanel = ref(null)
const anyDirty = computed(() => dirty.value || groupDirty.value || decisionDirty.value)

const HELP_ORDER = ['enabled']
const HELP = {
  enabled: {
    title: '启用择机发言', value: f => f.enabled ? '已启用' : '已关闭',
    lines: ['全局总开关。关闭后不再采集消息、调用模型或择机发言。', '各群还需开启参与；群级参数可在下方选择群聊后设置。']
  }
}

const {
  visible: helpVisible, index: helpIndex, total: helpTotal, title: helpTitle,
  lines: helpLines, current: helpCurrent, label: helpLabel, open: openHelp, step: stepHelp
} = useParamHelp(HELP, HELP_ORDER, () => form.value)

function emptyForm() { return defaultProactiveConfig() }

const fmt = (s) => (s ? new Date(s + (s.endsWith('Z') ? '' : 'Z')).toLocaleString('zh-CN', { hour12: false }) : '-')
const outcomeLabel = (o) => outcomeMap[o]?.[0] || o
const outcomeType = (o) => outcomeMap[o]?.[1] || 'info'
const decisionSourceType = source => ({ decision_model: 'primary', llm_fallback: 'warning', shadow: 'info' }[source] || 'info')
const showDecision = row => !!row.decisionSource && row.decisionSource !== 'llm_judge'
  || row.decisionProbability != null || row.decisionThreshold != null
const parseDecision = json => {
  if (!json) return null
  try { return JSON.parse(json) } catch { return null }
}
const decisionTooltip = row => {
  const decision = parseDecision(row.decisionJson)
  if (!decision) return ''
  const parts = []
  if (decision.model) parts.push(`模型 ${decision.model}`)
  if (Number(decision.images) > 0) parts.push(`决策附图 ${Number(decision.images)} 张`)
  if (decision.passed != null) parts.push(decision.passed ? '已达到阈值' : '低于阈值')
  if (decision.valueExpected != null) parts.push(`价值分 ${Number(decision.valueExpected).toFixed(2)}`)
  if (decision.blocker && decision.blocker !== 'none') parts.push(`阻断项 ${decision.blocker}`)
  if (decision.failureKind) parts.push(`失败 ${decision.failureKind}${decision.failureDetail ? `：${decision.failureDetail}` : ''}`)
  if (decision.fallbackReason) parts.push(`退回原因 ${decision.fallbackReason}`)
  if (decision.latencyMs != null) parts.push(`${decision.latencyMs} ms`)
  parts.push(`决策模型 tokens ${decisionTokens(row)}`)
  return parts.join(' · ')
}
const decisionTokens = row => (row.decisionPromptTokens || 0) + (row.decisionCompletionTokens || 0)
const modelTokens = row => (row.promptTokens || 0) + (row.completionTokens || 0)
const speechTokens = row => (row.speechPromptTokens || 0) + (row.speechCompletionTokens || 0)
const totalTokens = row => decisionTokens(row) + modelTokens(row) + speechTokens(row)
const tokenBreakdown = row => `决策模型 ${decisionTokens(row)} / 判定·写话 ${modelTokens(row)} / 联网改写 ${speechTokens(row)}`
const markDirty = () => { dirty.value = true }
useUnsavedChanges(anyDirty)
const logRequest = new LatestRequest()
const statusRequest = new LatestRequest()

const loadConfig = async (discard = false) => {
  if (dirty.value && !discard) return
  const { data } = await api.get('/proactive/config')
  if (disposed) return
  // 刷新期间也可能开始编辑，返回的配置不能覆盖本地草稿。
  savedConfig.value = { ...emptyForm(), ...data }
  if (dirty.value && !discard) return
  form.value = { ...emptyForm(), ...data }
  dirty.value = false
  globalConflict.value = false
}

const loadStatus = async () => {
  try {
    await statusRequest.run((signal) => api.get('/proactive/status', { signal }), ({ data }) => {
      status.value = data
      statusStale.value = false
    })
  } catch (error) {
    if (!disposed) statusStale.value = true
    throw error
  }
}

const loadLogs = async () => {
  logsLoading.value = true
  try {
    const params = { page: page.value, pageSize }
    if (filterOutcome.value) params.outcome = filterOutcome.value
    await logRequest.run((signal) => api.get('/proactive/logs', { params, signal, skipErrorMessage: true }), ({ data }) => {
      logs.value = data.items
      logTotal.value = data.totalCount
      logsError.value = false
    })
  } catch {
    // 读取失败时保留旧数据但明确提示可能与当前筛选不一致，避免旧表被当成正确数据（错误只留在页内）。
    if (!disposed) logsError.value = true
  } finally {
    if (!logRequest.pending) logsLoading.value = false
  }
}

const reloadLogs = () => { page.value = 1; loadLogs() }
const onPage = (p) => { page.value = p; loadLogs() }

const resetConfig = () => { if (savedConfig.value) { form.value = { ...savedConfig.value }; dirty.value = false } }

let saveController = null
const save = async () => {
  if (saving.value || refreshing.value || !savedConfig.value || globalConflict.value) return
  const invalid = invalidParameterField(form.value, true)
  if (invalid) { ElMessage.warning(`请填写有效的${invalid}后再保存`); return }
  saving.value = true
  saveController = new AbortController()
  try {
    const { data } = await api.put('/proactive/config', form.value, { signal: saveController.signal })
    if (disposed) return // 已离开页面：不写状态、不弹提示
    ElMessage.success(data.message)
    form.value = { ...emptyForm(), ...data.config }
    savedConfig.value = { ...form.value }
    dirty.value = false
    await Promise.allSettled([loadStatus(), decisionModelPanel.value?.refresh()])
  } catch (error) {
    if (!disposed && error.response?.status === 409) globalConflict.value = true
  }
  finally {
    saving.value = false
    saveController = null
  }
}

const onDecisionModelSaved = () => { loadStatus().catch(() => {}) }

const loadAll = async (discardGlobal = false) => {
  if (saving.value || refreshing.value) return
  refreshing.value = true
  try {
    // 等所有刷新请求结束再开放保存；某个请求失败也不提前解除保护。
    await Promise.allSettled([loadConfig(discardGlobal), loadStatus(), loadLogs(),
      parametersPanel.value?.refresh(), decisionModelPanel.value?.refresh()])
  }
  finally { refreshing.value = false }
}

// 后端每写一行决策留痕（说与不说都算）就推一次 ProactiveEvaluated，
// 这里节流刷新：不翻页时留痕与今日统计自动跟上，翻页查看不被打断
let unsubscribe = null
let disposed = false
let refreshTimer = null
const refreshSoon = () => {
  if (disposed || refreshTimer) return
  refreshTimer = setTimeout(async () => {
    refreshTimer = null
    try {
      await loadStatus()
      if (!disposed && page.value === 1) await loadLogs()
    } catch { /* 统一错误提示 */ }
  }, 1500)
}

const connectHub = () => {
  if (disposed) return
  unsubscribe = subscribeRealtime({ ProactiveEvaluated: refreshSoon, Resync: refreshSoon })
}
const disconnectHub = () => {
  disposed = true
  if (refreshTimer) { clearTimeout(refreshTimer); refreshTimer = null }
  saveController?.abort() // 卸载时取消在途的全局保存，返回后也不再写状态
  unsubscribe?.()
  logRequest.cancel()
  statusRequest.cancel()
}

onMounted(async () => {
  connectHub()
  await loadAll().catch(() => {})
})

onUnmounted(disconnectHub)
</script>

<style scoped>
.card-head { display: flex; justify-content: space-between; align-items: center; }
.logs-error { margin-bottom: 12px; }
.global-conflict { margin-top: 16px; }
.decision-cell { display: inline-flex; flex-direction: column; align-items: flex-start; gap: 3px; }
.decision-cell small { color: var(--panel-text-muted); font-size: 11px; line-height: 1.4; font-variant-numeric: tabular-nums; }
.hint { color: var(--el-text-color-secondary); font-size: 12px; margin-left: 10px; }
</style>
