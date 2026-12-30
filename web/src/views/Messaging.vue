<template>
  <div class="messaging" v-loading="loading">
    <el-card shadow="never">
      <div class="heading"><b>主动发送规则</b>
        <el-select :model-value="groupId" :disabled="busy || loading" filterable aria-label="发送规则范围" @change="switchGroup">
          <el-option value="" label="全局默认" />
          <el-option v-for="g in groups" :key="g.groupOpenId" :value="g.groupOpenId" :label="g.name || g.qqName || g.groupOpenId" />
        </el-select>
      </div>
      <p>定时任务与择机发言共用静默时段和主动通道限制。择机发言的参与开关、接话冷却和每日接话次数只影响择机聊天。</p>
      <el-alert v-if="failed" title="发送配置读取失败，请重新加载。" type="warning" :closable="false" />
      <template v-if="ready">
        <p v-if="groupId">QQ 主动推送 · {{ qqStatus }}　群响应 · {{ current?.config?.isEnabled ? '开启' : '未开启' }}</p>
        <div class="limits">
          <ProactiveParameterField v-for="field in fields" :key="field.key" :field="field"
            :model-value="parameterValue(effective, field.key)" :global="!groupId" :disabled="busy || loading"
            :inherited="!hasOverride(draft, field.key)" @update:model-value="set(field.key, $event)"
            @source="set(field.key, parameterValue(effective, field.key), $event === 'inherit')" />
        </div>
        <p v-if="groupId">账号每分钟上限 {{ global.activePerAccountPerMinute }} 条，所有群共用。</p>
      </template>
      <div class="actions"><el-button :disabled="busy" @click="switchGroup(groupId)">重新加载</el-button>
        <el-button type="primary" :disabled="!ready || !dirty || busy || loading" @click="save">保存发送规则</el-button></div>
    </el-card>
    <el-card shadow="never"><div class="heading"><b>消息格式与交互</b>
      <div><QqReplySettings /><el-button size="small" @click="markdown = true">QQ Markdown</el-button></div></div>
      <p>管理群消息排版、引用与私聊回复。定时任务使用纯文本。</p>
    </el-card>
    <GroupMarkdownSettings v-model="markdown" :groups="groups" />
  </div>
</template>
<script setup>
import { computed, ref, onMounted } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import { ElMessage } from 'element-plus'
import api from '../api'
import ProactiveParameterField from '../components/ProactiveParameterField.vue'
import GroupMarkdownSettings from '../components/GroupMarkdownSettings.vue'
import QqReplySettings from '../components/QqReplySettings.vue'
import { proactiveFields, changeParameter, hasOverride, parameterValue, onlyParameters, effectiveParameters, copy } from '../proactiveParameters'
import { useUnsavedChanges } from '../useUnsavedChanges'
const route = useRoute(), router = useRouter(), groupId = ref(String(route.query.group || ''))
const groups = ref([]), loading = ref(false), ready = ref(false), failed = ref(false), markdown = ref(false), busy = ref(false)
const global = ref({}), revision = ref(0), draft = ref({}), baseline = ref('')
const current = computed(() => groups.value.find(g => g.groupOpenId === groupId.value))
const qqStatus = computed(() => current.value?.qqProactive == null ? '未知' : current.value.qqProactive ? '允许' : '关闭')
const fields = computed(() => {
  const list = proactiveFields.filter(f => f.shared)
  if (!groupId.value) list.push({ key: 'activePerAccountPerMinute', type: 'number', label: '账号每分钟上限', min: 1,
    max: global.value.ceilingAccountPerMinute || 60, unit: '条', hint: '所有目标的主动发送请求共用此上限。' })
  return list
})
const effective = computed(() => groupId.value ? effectiveParameters(global.value, draft.value) : draft.value)
const dirty = computed(() => ready.value && JSON.stringify(draft.value) !== baseline.value)
const discard = useUnsavedChanges(dirty)
const set = (key, value, inherit) => { draft.value = changeParameter(draft.value, key, value, inherit) }
const endpoint = () => groupId.value ? '/proactive/groups/' + encodeURIComponent(groupId.value) + '/config' : '/proactive/config'
function accept(data) {
  if (!groupId.value) global.value = data
  revision.value = data.revision
  draft.value = groupId.value ? onlyParameters(data.overrides || {}) : copy(data)
  baseline.value = JSON.stringify(draft.value)
  ready.value = true
}
async function load() {
  loading.value = true; ready.value = false; failed.value = false
  try {
    const [g,c] = await Promise.all([api.get('/groups'), api.get('/proactive/config')])
    groups.value = g.data; global.value = c.data
    accept(groupId.value ? (await api.get(endpoint())).data : c.data)
  } catch { failed.value = true }
  finally { loading.value = false }
}
async function switchGroup(id) {
  if (loading.value || !await discard()) return
  groupId.value = id; router.replace({ query: { group: id || undefined } }); await load()
}
async function save() {
  if (fields.value.some(f => f.type === 'number' && !Number.isInteger(effective.value[f.key]))) return ElMessage.warning('请填写有效上限')
  busy.value = true
  try {
    const body = groupId.value ? { overrides: draft.value, revision: revision.value } : draft.value
    const { data } = await api.put(endpoint(), body)
    accept(groupId.value ? data : data.config)
    ElMessage.success('发送规则已保存')
  } catch { /* API 提示冲突，保留草稿 */ } finally { busy.value = false }
}
onMounted(load)
</script>
<style scoped>
.messaging { display:grid; gap:16px; min-width:0; grid-template-columns:minmax(0,1fr) }
.heading,.actions { display:flex; align-items:center; justify-content:space-between; flex-wrap:wrap; gap:10px }
.heading .el-select { max-width:280px }
.limits { display:grid; grid-template-columns:repeat(auto-fit,minmax(min(100%,310px),1fr)); gap:0 28px }
.actions { justify-content:flex-end }
.messaging p { color:var(--panel-text-muted); font-size:13px; line-height:1.7 }
</style>
