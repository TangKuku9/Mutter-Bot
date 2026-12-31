<template>
  <el-drawer v-model="open" :title="title" size="min(680px, 100vw)"
    :before-close="close" :close-on-click-modal="false" @closed="emit('close')">
    <el-form class="task-edit" label-position="top" :disabled="!!busy" @submit.prevent>
      <template v-if="task.isTemplate">
        <el-form-item label="模板名称"><el-input v-model="form.name" maxlength="80" placeholder="例如 工作日早报" /></el-form-item>
        <p class="notice">模板不会自动执行。使用时再选择目标群和单次任务的日期。</p>
      </template>
      <template v-else>
        <el-form-item v-if="!task.id && templates.length" label="从模板填写">
          <el-select :model-value="sourceId" placeholder="选择任务模板（可选）" filterable @change="applyTemplate">
            <el-option v-for="t in templates" :key="t.id" :value="t.id" :label="t.options.name" />
          </el-select>
        </el-form-item>
        <div class="pair">
          <el-form-item label="任务名称"><el-input v-model="form.name" maxlength="80" placeholder="例如 每周例会提醒" /></el-form-item>
          <el-form-item label="目标群"><el-select v-model="form.groupId" filterable placeholder="选择群">
            <el-option v-for="g in groups" :key="g.groupOpenId" :value="g.groupOpenId" :label="g.name || g.qqName || g.groupOpenId" />
          </el-select></el-form-item>
        </div>
        <p v-if="!groups.length" class="notice">暂未接入群。可以先保存为模板，接入后再使用。</p>
        <p v-else-if="form.groupId" class="notice" :class="{ warn: blocked }">{{ policy }}</p>
        <router-link v-if="form.groupId" class="policy-link" :to="{ path: '/messaging', query: { group: form.groupId } }">查看本群发送规则</router-link>
      </template>
      <h3>执行计划 <small>北京时间</small></h3>
      <div class="pair">
        <el-form-item label="重复方式"><el-select v-model="form.frequency" @change="changeFrequency">
          <el-option v-for="(label, key) in frequencies" :key="key" :value="key" :label="label" />
        </el-select></el-form-item>
        <el-form-item v-if="!task.isTemplate && form.frequency === 'once'" label="执行日期"><input type="date" v-model="form.date" :disabled="!!busy" aria-label="执行日期" /></el-form-item>
        <el-form-item label="错过后允许延迟（分钟）"><el-input-number v-model="form.graceMinutes" :min="0" :max="60" :precision="0" /></el-form-item>
      </div>
      <el-form-item v-if="form.frequency === 'weekly'" label="重复日">
        <el-checkbox-group v-model="form.weekdays"><el-checkbox-button v-for="day in [1,2,3,4,5,6,0]" :key="day" :value="day">{{ weekdays[day] }}</el-checkbox-button></el-checkbox-group>
      </el-form-item>
      <el-form-item label="开始时刻">
        <div class="times">
          <div v-for="(_, i) in form.times" :key="i">
            <input type="time" v-model="form.times[i]" :disabled="!!busy" :aria-label="'开始时刻 ' + (i + 1)" />
            <el-button v-if="form.times.length > 1" text :icon="Close" :aria-label="'移除时刻 ' + (i + 1)" @click="form.times.splice(i,1)" />
          </div>
          <el-button v-if="form.frequency !== 'once' && form.times.length < 12" link type="primary" @click="form.times.push('')">添加时刻</el-button>
        </div>
      </el-form-item>
      <h3>任务内容</h3>
      <el-form-item label="任务类型">
        <el-radio-group v-model="form.kind"><el-radio-button v-for="(label,key) in kinds" :key="key" :value="key">{{ label }}</el-radio-button></el-radio-group>
      </el-form-item>
      <el-form-item :label="form.kind === 'text' ? '发送正文' : '任务提示词'">
        <el-input v-model="form.prompt" type="textarea" :rows="4" show-word-limit :maxlength="form.kind === 'text' ? 2000 : 4000"
          :placeholder="form.kind === 'text' ? '直接发送这里的文字' : '描述任务、受众和期望的输出格式'" />
      </el-form-item>
      <p class="hint">可用变量　{date} 日期　{time} 计划时间　{weekday} 星期　{yesterday} 昨天日期</p>
      <template v-if="form.kind !== 'text'">
        <p class="notice">独立生成，不读取聊天记录、角色人设、群记忆或表情。默认沿用全局模型。</p>
        <el-checkbox v-model="customModel">为此任务指定模型</el-checkbox>
        <ProviderModelPicker v-if="customModel" v-model:connection-id="form.providerConnectionId" v-model:model-name="form.modelName"
          :connections="connections" id-prefix="task" :remember-recent="false" />
        <template v-if="form.kind === 'search'">
          <el-form-item label="资料时间范围"><el-select v-model="form.range">
            <el-option value="any" label="不限时间" /><el-option value="24h" label="过去 24 小时" /><el-option value="yesterday" label="昨天零点至计划时刻" />
          </el-select></el-form-item>
          <p class="hint">默认按任务提示词检索。最多 3 组，每组单独调用模型。仅保留能匹配检索来源的内容，时间由模型提取。</p>
          <div v-for="(_,i) in form.queries" :key="i" class="query">
            <el-input v-model="form.queries[i]" maxlength="300" :aria-label="'检索词 ' + (i+1)" placeholder="检索词或栏目" />
            <el-input-number v-model="form.counts[i]" :min="1" :max="10" :precision="0" controls-position="right" :aria-label="'条数 ' + (i+1)" />
            <span>条</span><el-button text :icon="Close" :aria-label="'移除检索 ' + (i+1)" @click="removeQuery(i)" />
          </div>
          <el-button v-if="form.queries.length < 3" link type="primary" @click="addQuery">添加检索组</el-button>
          <div><el-checkbox v-model="form.strict">资料不足时跳过整次发送</el-checkbox></div>
        </template>
        <el-form-item label="独立系统提示词（选填）"><el-input v-model="form.systemPrompt" type="textarea" maxlength="2000" :rows="2" placeholder="补充写作要求，例如简短、中性、不要寒暄" /></el-form-item>
        <el-form-item label="输出模板"><el-input v-model="form.template" type="textarea" maxlength="1000" :rows="2" /></el-form-item>
        <p class="hint">用 {content} 放置模型正文，可在前后加标题、日期和落款。最终消息限 2000 字。</p>
      </template>
      <template v-if="!task.isTemplate">
        <el-switch v-model="form.enabled" active-text="保存后启用" />
        <p class="hint">预览使用当前北京时间，不向群发送。AI 预览会产生实际模型调用。</p>
      </template>
      <div v-if="preview" class="preview" aria-live="polite">
        <b>预览结果</b><pre>{{ preview.content }}</pre>
        <p v-if="preview.model">{{ preview.model }} · 输入 {{ preview.promptTokens }} / 输出 {{ preview.completionTokens }} Token</p>
        <pre v-if="preview.sources">来源{{ '\n' + preview.sources }}</pre>
      </div>
    </el-form>
    <template #footer>
      <p v-if="error" role="alert" class="warn">{{ error }}</p>
      <div class="actions">
        <SaveTaskTemplate v-if="!task.isTemplate" class="save-copy" :options="form" :custom-model="customModel"
          :disabled="!!busy" @saved="emit('templateSaved')" />
        <el-button :disabled="!!busy" @click="close()">取消</el-button>
        <el-button v-if="!task.isTemplate" :loading="busy === 'preview'" :disabled="!!busy || !groups.length" @click="submit(true)">仅预览</el-button>
        <el-button type="primary" :loading="busy === 'save'" :disabled="!!busy || (!task.isTemplate && !task.id && !groups.length)" @click="submit(false)">{{ task.isTemplate ? '保存模板' : '保存任务' }}</el-button>
      </div>
    </template>
  </el-drawer>
</template>
<script setup>
import { ref, computed, watch, onUnmounted } from 'vue'
import { ElMessage } from 'element-plus'
import { Close } from '@element-plus/icons-vue'
import { frequencies, kinds, weekdays, taskError, taskOptions } from '../scheduledTasks'
import SaveTaskTemplate from './SaveTaskTemplate.vue'
import ProviderModelPicker from './ProviderModelPicker.vue'
import { useUnsavedChanges } from '../useUnsavedChanges'
import api from '../api'

const props = defineProps({ task: Object, groups: Array, connections: Array, templates: Array })
const emit = defineEmits(['close', 'saved', 'templateSaved'])
const title = (props.task.id ? '编辑' : '新建') + (props.task.isTemplate ? '任务模板' : '定时任务')
const sourceId = ref(props.task.sourceId || '')
const open = ref(true), busy = ref(''), preview = ref(null), error = ref('')
const form = ref(JSON.parse(JSON.stringify(props.task.options)))
if (props.task.id && !props.task.nextUtc) form.value.enabled = false
const customModel = ref(!!form.value.providerConnectionId)
const initial = JSON.stringify(form.value)
const dirty = computed(() => open.value && (initial !== JSON.stringify(form.value) || customModel.value !== !!props.task.options.providerConnectionId))
const discard = useUnsavedChanges(dirty)
const current = computed(() => props.groups.find(g => g.groupOpenId === form.value.groupId))
const limits = ref(null)
const blocked = computed(() => !current.value?.config?.isEnabled || current.value.qqProactive === false || limits.value?.allowActiveChannel === false)
const policy = computed(() => {
  if (!current.value?.config?.isEnabled) return '请先在群管理中保存并启用本群响应，否则到点跳过。'
  if (current.value.qqProactive === false) return '群已拒收主动消息，到点跳过。'
  if (!limits.value) return '暂未获取本群主动发送限制。'
  if (!limits.value.allowActiveChannel) return '主动通道已关闭，请先在 QQ 消息与频控中开启。'
  const { quietStartHour: start, quietEndHour: end, activePerGroupPerDay: cap } = limits.value
  return [current.value.qqProactive ? 'QQ 允许主动推送' : 'QQ 主动权限未知', start === end ? '无静默时段' : '静默 ' + start + ':00 至 ' + end + ':00', '主动上限 ' + cap + ' 条/日'].join(' · ')
})
watch(() => form.value.groupId, async (id, _, cleanup) => {
  limits.value = null
  if (!id) return
  const abort = new AbortController()
  cleanup(() => abort.abort())
  try {
    const { data } = await api.get('/proactive/groups/' + encodeURIComponent(id) + '/config', { signal: abort.signal, skipErrorMessage: true })
    if (!abort.signal.aborted) limits.value = data.effectiveConfig
  } catch { /* 发送前仍由服务端检查 */ }
}, { immediate: true })
watch([form, customModel], () => { preview.value = null; error.value = '' }, { deep: true })
const request = new AbortController()
onUnmounted(() => request.abort())
function addQuery() { form.value.queries.push(''); form.value.counts.push(1) }
function removeQuery(i) { form.value.queries.splice(i,1); form.value.counts.splice(i,1) }
function changeFrequency(value) { if (value === 'once') form.value.times.splice(1) }
async function applyTemplate(id) {
  const template = props.templates.find(t => t.id === id)
  if (!template || !await discard()) return
  const options = JSON.parse(JSON.stringify(template.options))
  sourceId.value = id
  form.value = { ...options, groupId: form.value.groupId, enabled: false, date: '' }
  customModel.value = !!options.providerConnectionId
}
async function close(done) {
  if (busy.value || !await discard()) return
  if (typeof done === 'function') done()
  else open.value = false
}
async function submit(onlyPreview) {
  error.value = taskError(form.value, customModel.value, props.task.isTemplate)
  if (error.value || busy.value) return
  const options = taskOptions(form.value, customModel.value, props.task.isTemplate)
  busy.value = onlyPreview ? 'preview' : 'save'
  const url = props.task.isTemplate ? '/scheduled-tasks/templates' : '/scheduled-tasks'
  const config = { signal: request.signal, skipErrorMessage: true }
  try {
    if (onlyPreview) {
      preview.value = null
      preview.value = (await api.post(url + '/preview', options, { ...config, timeout: 150000 })).data
    } else {
      const body = { options, revision: props.task.revision || 0 }
      if (props.task.id) await api.put(url + '/' + props.task.id, body, config)
      else await api.post(url, body, config)
      ElMessage.success(props.task.isTemplate ? '已保存模板' : '已保存任务')
      emit('saved')
    }
  } catch (e) { error.value = e.response?.data?.error || e.message || '操作失败' }
  finally { busy.value = '' }
}
</script>
<style scoped>
.policy-link { font-size:13px; color:var(--panel-accent-text) }
.pair { display:grid; grid-template-columns:repeat(2,minmax(0,1fr)); gap:0 16px }
.task-edit h3 { margin:18px 0 12px; font-size:15px; border-top:1px solid var(--panel-border-soft); padding-top:16px }
.hint,.notice,small,.preview p { font-weight:400; color:var(--panel-text-muted); font-size:13px; line-height:1.6; margin:6px 0 12px }
.notice,.preview { padding:12px; border-radius:8px; background:var(--el-fill-color-light) }
.warn { color:var(--el-color-danger); font-size:13px }
.task-edit input[type=time],.task-edit input[type=date] { color:var(--panel-text); background:var(--el-bg-color); border:1px solid var(--el-border-color); border-radius:5px; padding:6px 10px; font:inherit; max-width:100% }
.times,.times>div,.actions,.query { display:flex; align-items:center; gap:8px; flex-wrap:wrap }
.actions { justify-content:flex-end }
.actions .el-button { margin:0 }
.actions .save-copy { margin-right:auto }
@media(max-width:440px){ .actions .el-button { padding-inline:8px } .actions { gap:6px } }
.query { flex-wrap:nowrap; margin:8px 0 }
.query .el-input-number { width:85px; flex:none }
.query .el-input { min-width:0 }
.preview pre { white-space:pre-wrap; overflow-wrap:anywhere; font:inherit }
.task-edit :deep(.el-radio-group) { gap:4px 0 }
@media(max-width:550px){ .pair { grid-template-columns:1fr } .task-edit :deep(.el-radio-button__inner) { padding:9px 8px } }
</style>
