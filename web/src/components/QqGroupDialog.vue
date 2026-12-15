<template>
  <el-dialog :model-value="true" width="min(620px, 95vw)" :title="group.name || state.name || 'QQ 群能力'"
    :close-on-click-modal="false" @closed="$emit('close')">
    <el-alert v-if="!loading && !loaded" type="warning" :closable="false" title="公告设置读取失败，已禁止保存">
      <el-button link type="primary" @click="initialize">重试</el-button>
    </el-alert>
    <div v-loading="loading" class="qq">
      <div class="line"><b>QQ 授权状态</b>
        <el-button size="small" :loading="busy" @click="sync">从 QQ 同步</el-button>
      </div>
      <div class="details">
        <div v-for="[label, value] in info" :key="label"><span>{{ label }}</span><strong>{{ value }}</strong></div>
      </div>
      <small>{{ updated }} · @ 识别优先使用 QQ 事件</small>
      <el-alert v-if="warnings" :title="warnings" :closable="false" type="warning" />
      <el-alert v-if="state.scope && state.scope !== 'all'" title="本群普通消息接收受限，择机发言和群摘要可能缺少上下文。" :closable="false" type="info" />
      <el-divider />
      <div class="line"><b>群公告问答</b><el-switch :disabled="!loaded || busy" v-model="enabled" active-text="按需读取" /></div>
      <small>开启后，群内询问公告或群规时会将文字资料发送至已配置的模型。QQ 查询需白名单。手填群规始终可用 /notice 查看。</small>
      <el-input :disabled="!loaded || busy" v-model="manual" type="textarea" :rows="3" placeholder="管理员补充的群规或活动信息" maxlength="1200" show-word-limit />
      <div class="line">
        <el-button size="small" :disabled="busy" @click="preview">预览已保存的公告</el-button>
        <el-button size="small" type="primary" :loading="busy" :disabled="!loaded" @click="save">保存公告设置</el-button>
      </div>
      <pre v-if="sample">{{ sample }}</pre>
      <el-divider />
      <div class="line"><b>QQ 指令面板</b>
        <el-popconfirm title="将这六条指令发布到本群的 Mutter 面板？" width="245" @confirm="publish">
          <template #reference><el-button size="small" :loading="busy">发布到本群</el-button></template>
        </el-popconfirm>
      </div>
      <small>群状态、联网搜索、当前人设、公告、记忆状态、群聊总结（仅管理）</small>
      <el-divider />
      <QqFeedback :group="group.groupOpenId" />
    </div>
  </el-dialog>
</template>
<script setup>
import { computed, ref, onMounted, onUnmounted } from 'vue'
import { ElMessage } from 'element-plus'
import api from '../api'
import QqFeedback from './QqFeedback.vue'
const props = defineProps({ group: { type: Object, required: true } })
defineEmits(['close'])
const path = '/qq/groups/' + encodeURIComponent(props.group.groupOpenId)
const state = ref({}), manual = ref(''), enabled = ref(false), sample = ref(''), warnings = ref('')
const loading = ref(true), busy = ref(false)
const yes = value => value == null ? '未知' : value ? '允许' : '关闭'
const info = computed(() => {
  const s = state.value
  return [['消息范围', s.scopeText || '未知'], ['主动推送', yes(s.proactive)],
    ['机器人身份', ({ admin: '管理员', owner: '群主', member: '成员' })[s.role] || '未知'],
    ['@ 全体成员', yes(s.atAll)], ['撤回他人消息', yes(s.recall)], ['移除成员', yes(s.remove)],
    ['QQ 群名', s.name || '未同步'], ['成员人数', s.memberCount ?? '未同步']]
})
const updated = computed(() => {
  const s = state.value
  const t = Math.max(s.scopeAt || 0, s.roleAt || 0, s.proactiveAt || 0, s.permissionsAt || 0)
  return t ? s.source + ' · ' + new Date(t * 1000).toLocaleString() : '尚未收到权限信息'
})
let timer
async function refresh(initial) {
  const { data } = await api.get(path)
  state.value = data.state || {}
  if (initial) {
    manual.value = state.value.manualNotice || ''
    enabled.value = !!state.value.useNotices
  }
}
const loaded = ref(false)
async function initialize() {
  loading.value = true
  try { await refresh(true); loaded.value = true }
  catch { loaded.value = false }
  finally { loading.value = false }
}
onMounted(initialize)
timer = setInterval(() => { if (loaded.value && !busy.value && !document.hidden) refresh(false).catch(() => {}) }, 15000)
onUnmounted(() => clearInterval(timer))
async function run(fn) {
  if (busy.value) return
  busy.value = true
  try { await fn() } finally { busy.value = false }
}
const sync = () => run(async () => {
  const { data } = await api.post(path + '/sync')
  state.value = data.state || {}
  warnings.value = data.warnings.join('，')
  if (!warnings.value) ElMessage.success('QQ 状态已同步')
})
const save = () => run(async () => {
  if (!loaded.value) return
  await api.put(path + '/notices', { enabled: enabled.value, manual: manual.value })
  sample.value = ''
  ElMessage.success('本群公告设置已保存')
})
const preview = () => run(async () => { sample.value = (await api.get(path + '/notices')).data.text })
const publish = () => run(async () => { await api.post(path + '/panel'); ElMessage.success('已发布本群指令面板') })
</script>
<style scoped>
.qq { display:grid; gap:12px; min-width:0 }
.line,.details div { display:flex; justify-content:space-between; align-items:center; gap:10px }
.details { display:grid; grid-template-columns:repeat(auto-fit,minmax(202px,1fr)); gap:12px 22px; background:var(--el-fill-color-light); border-radius:10px; padding:16px }
.details span,small { color:var(--el-text-color-secondary); line-height:1.6 }
strong { overflow-wrap:anywhere; text-align:right; font-weight:500 }
.el-divider { margin:4px 0 }
pre { white-space:pre-wrap; overflow-wrap:anywhere; max-height:180px; overflow:auto }
</style>
