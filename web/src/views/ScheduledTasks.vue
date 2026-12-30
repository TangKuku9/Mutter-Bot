<template>
  <div class="task-page">
    <el-card shadow="never">
      <div class="task-toolbar">
        <el-select v-model="group" placeholder="全部群" clearable filterable aria-label="按群筛选" style="max-width: 240px" @change="filter">
          <el-option v-for="g in groups" :key="g.groupOpenId" :value="g.groupOpenId" :label="groupName(g.groupOpenId)" />
        </el-select>
        <div><el-button :loading="loading" @click="refresh">刷新</el-button>
          <el-button type="primary" :icon="Plus" :disabled="!ready || !groups.length || busy" @click="edit()">新建任务</el-button></div>
      </div>
      <el-alert v-if="error" type="warning" :closable="false" title="任务或群列表读取失败，请刷新后重试。" />
      <el-tabs v-model="tab">
        <el-tab-pane label="任务列表" name="tasks">
          <el-empty v-if="ready && !filtered.length" :image-size="82"
            :description="groups.length ? '还没有任务。可以从固定提醒、AI 生成或联网检索开始。' : '尚未加入群，请先完成群接入。'" />
          <article v-for="task in filtered" :key="task.id" class="task-row">
            <div>
              <h3>{{ task.options.name }} <el-tag size="small" effect="plain">{{ kinds[task.options.kind] }}</el-tag></h3>
              <p>{{ groupName(task.options.groupId) }} · {{ scheduleText(task.options) }}</p>
              <p v-if="groupsById[task.options.groupId]?.qqProactive === false" class="warning">群已关闭主动消息</p>
            </div>
            <div>
              <b>{{ task.nextUtc ? '下次 ' + localTime(task.nextUtc) : task.options.enabled ? '计划已结束' : '未启用' }}</b>
              <p v-if="latest[task.id]">最近一次 · {{ states[latest[task.id].state] }} {{ latest[task.id].detail }}</p>
              <p v-else>暂无运行记录</p>
            </div>
            <div class="task-actions">
              <el-switch :model-value="!!task.nextUtc" :aria-label="'启用' + task.options.name" :disabled="busy || !ready || (task.options.enabled && !task.nextUtc)" @change="toggle(task, $event)" />
              <el-button link type="primary" :disabled="busy || !ready" @click="edit(task)">编辑</el-button>
              <el-button link type="primary" @click="history(task)">记录</el-button>
              <el-popconfirm title="删除任务？已有运行记录将保留。" width="240" @confirm="remove(task)">
                <template #reference><el-button link type="danger" :disabled="busy || !ready">删除</el-button></template>
              </el-popconfirm>
            </div>
          </article>
        </el-tab-pane>
        <el-tab-pane label="运行记录" name="runs">
          <div class="task-toolbar"><span>最近 50 次 · 北京时间</span>
            <el-button v-if="selected || runId" link type="primary" @click="history()">查看全部任务</el-button></div>
          <el-alert v-if="runsFailed" title="运行记录读取失败，请刷新。" type="warning" :closable="false" />
          <el-empty v-else-if="!runs.length && !runLoading" description="暂无运行记录" :image-size="72" />
          <el-collapse v-loading="runLoading" v-model="expanded">
            <el-collapse-item v-for="r in runs" :key="r.id" :name="r.id">
              <template #title><div class="run-heading"><el-tag :type="stateType(r.state)" size="small">{{ states[r.state] }}</el-tag>
                <span>{{ localTime(r.slotUtc) }}</span><b>{{ r.name }}</b><span>{{ groupName(r.groupId) }}</span></div></template>
              <p v-if="r.detail">{{ r.detail }}</p>
              <p>开始 {{ localTime(r.startedUtc) }} · 结束 {{ localTime(r.finishedUtc) }} · {{ elapsed(r) }}</p>
              <p v-if="r.model">{{ r.model }} · 输入 {{ r.promptTokens }} / 输出 {{ r.completionTokens }} Token</p>
              <pre v-if="r.content">{{ r.content }}</pre>
              <pre v-if="r.sources">来源{{ '\n' + r.sources }}</pre>
              <p>运行编号 {{ r.id }} · QQ 回执 {{ r.receipt || '—' }}</p>
              <p v-if="r.operationId">模型调用 {{ r.operationId }}</p>
            </el-collapse-item>
          </el-collapse>
        </el-tab-pane>
      </el-tabs>
      <footer>计划按北京时间启动，内容准备完成后发送。遵守群开关、静默时段和主动通道限制，可独立于择机发言启用。</footer>
    </el-card>
    <TaskEditor v-if="editor" :task="editor" :groups="groups" :connections="connections" @close="editor = null" @saved="saved" />
  </div>
</template>
<script setup>
import { computed, ref, onUnmounted, watch } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import { Plus } from '@element-plus/icons-vue'
import { ElMessage } from 'element-plus'
import { kinds, scheduleText, states, stateType, localTime, newTask } from '../scheduledTasks'
import { useVisiblePolling } from '../useVisiblePolling'
import { LatestRequest } from '../latestRequest'
import TaskEditor from '../components/TaskEditor.vue'
import api from '../api'

const route = useRoute(), router = useRouter()
const tasks = ref([]), groups = ref([]), connections = ref([]), latest = ref({}), editor = ref(null)
const error = ref(false), loading = ref(false), busy = ref(false), ready = ref(false)
const group = ref(String(route.query.group || '')), tab = ref(route.query.run ? 'runs' : 'tasks')
const runId = ref(String(route.query.run || ''))
const expanded = ref(route.query.run ? [route.query.run] : [])
const selected = ref(''), runs = ref([]), runsFailed = ref(false), runLoading = ref(false)
const groupsById = computed(() => Object.fromEntries(groups.value.map(g => [g.groupOpenId, g])))
const groupName = id => groupsById.value[id]?.name || groupsById.value[id]?.qqName || id
const filtered = computed(() => tasks.value.filter(t => !group.value || t.options.groupId === group.value))
const elapsed = r => r.startedUtc && r.finishedUtc ? ((Date.parse(r.finishedUtc) - Date.parse(r.startedUtc)) / 1000).toFixed(1) + ' 秒' : '—'
const url = '/scheduled-tasks'
const runRequest = new LatestRequest(), listRequest = new LatestRequest()
onUnmounted(() => { runRequest.cancel(); listRequest.cancel() })
async function loadRuns() {
  runLoading.value = true
  try {
    await runRequest.run(signal => api.get(url + '/runs', { params: { taskId: selected.value, groupId: group.value, runId: runId.value }, signal, skipErrorMessage: true }),
      ({ data }) => { runs.value = data; runsFailed.value = false })
  } catch { runsFailed.value = true }
  finally { runLoading.value = runRequest.pending }
}
async function refresh() {
  loading.value = true
  try {
    await listRequest.run(signal => Promise.all([url, '/groups'].map(path => api.get(path, { signal, skipErrorMessage: true }))),
      ([list, known]) => {
        tasks.value = list.data.tasks
        latest.value = Object.fromEntries(list.data.latest.map(r => [r.taskId, r]))
        groups.value = known.data
        ready.value = true; error.value = false
      })
  } catch { ready.value = false; error.value = true }
  finally { loading.value = listRequest.pending }
  if (tab.value === 'runs') await loadRuns()
}
useVisiblePolling(async () => { if (!editor.value && !busy.value) await refresh() }, 30000)
function filter() {
  runId.value = ''
  selected.value = ''
  router.replace({ query: { group: group.value || undefined } })
  if (tab.value === 'runs') loadRuns()
}
watch(tab, key => {
  if (key === 'runs') loadRuns()
  else { selected.value = ''; runId.value = '' }
})
function history(task) {
  runId.value = ''
  runs.value = []
  selected.value = task?.id || ''
  if (tab.value === 'runs') loadRuns()
  else tab.value = 'runs'
}
async function edit(task) {
  editor.value = task || { options: newTask(group.value) }
  try { connections.value = (await api.get('/config/ai/connections')).data } catch { connections.value = [] }
}
async function saved() { editor.value = null; await refresh() }
async function toggle(task, enabled) {
  busy.value = true
  try {
    await api.put(url + '/' + task.id, { revision: task.revision, options: { ...task.options, enabled } })
    ElMessage.success(enabled ? '已启用定时任务' : '已停用定时任务')
  } catch { /* API 提示 */ } finally { await refresh(); busy.value = false }
}
async function remove(task) {
  busy.value = true
  try { await api.delete(url + '/' + task.id, { params: { revision: task.revision } }); ElMessage.success('任务已删除') }
  catch { /* API 提示 */ } finally { await refresh(); busy.value = false }
}
</script>
<style scoped>
.task-toolbar,.task-actions,.run-heading { display:flex; align-items:center; gap:12px; flex-wrap:wrap }
.task-toolbar { justify-content:space-between; margin-bottom:14px }
.task-actions .el-button { margin:0 }
.task-row { display:grid; grid-template-columns:minmax(0,1fr) minmax(0,1fr) auto; gap:16px; align-items:center; padding:18px 0; border-bottom:1px solid var(--panel-border-soft) }
.task-row h3 { margin:0; font-size:15px }
.task-row h3 .el-tag { vertical-align:middle }
.task-page { overflow-wrap:anywhere; font-size:14px }
.task-page p,footer { color:var(--panel-text-muted); font-size:13px; line-height:1.65; margin:5px 0 0 }
.task-page .warning { color:var(--el-color-danger) }
.task-page pre { white-space:pre-wrap; font:inherit; padding:14px; background:var(--el-fill-color-light); border-radius:8px }
footer { margin-top:20px }
.task-page :deep(.el-collapse-item__header) { height:auto; min-height:48px; line-height:1.5; padding:8px 0 }
@media(max-width:900px){ .task-row { grid-template-columns:1fr; gap:10px } .run-heading { gap:6px } }
</style>
