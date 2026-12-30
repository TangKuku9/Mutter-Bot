<template>
  <div>
    <el-card shadow="never">
      <template #header>
        <div class="card-head">
          <b>群列表与配置</b>
          <div class="group-actions">
            <QqReplySettings />
            <el-button size="small" @click="markdownDialog = true">QQ Markdown</el-button>
            <el-button size="small" @click="load">刷新</el-button>
          </div>
        </div>
      </template>
      <el-table :data="groups" v-loading="loading" stripe>
        <el-table-column prop="name" label="群名" min-width="140">
          <template #default="{ row }">{{ row.name || row.qqName || '（未命名）' }}</template>
        </el-table-column>
        <el-table-column label="群 OpenId" min-width="150" show-overflow-tooltip>
          <template #default="{ row }"><code>{{ row.groupOpenId }}</code></template>
        </el-table-column>
        <el-table-column label="响应开关" width="90">
          <template #default="{ row }">
            <el-tag size="small" :type="row.config?.isEnabled ? 'success' : 'danger'">
              {{ row.config?.isEnabled ? '启用' : '停用' }}
            </el-tag>
          </template>
        </el-table-column>
        <el-table-column label="围观范围" width="110">
          <template #default="{ row }">{{ triggerText(row.config?.triggerMode) }}</template>
        </el-table-column>
        <el-table-column label="AI 择机" width="90">
          <template #default="{ row }">
            <el-tooltip v-if="row.pausedUntilUtc && Date.parse(row.pausedUntilUtc) > Date.now()" :content="'暂停至 ' + fmt(row.pausedUntilUtc)">
              <el-tag size="small" type="warning">暂停中</el-tag>
            </el-tooltip>
            <el-tag v-else size="small" :type="row.config?.aiProactiveEnabled ? 'success' : 'info'">
              {{ row.config?.aiProactiveEnabled ? '参与' : '不参与' }}
            </el-tag>
          </template>
        </el-table-column>
        <el-table-column prop="config.activeCharacter" label="人设" width="100">
          <template #default="{ row }">{{ characterLabel(row.config?.activeCharacter) }}</template>
        </el-table-column>
        <el-table-column v-if="!narrow" label="加入时间" width="160">
          <template #default="{ row }">{{ fmt(row.addedAt) }}</template>
        </el-table-column>
        <el-table-column label="QQ 接收" width="118">
          <template #default="{ row }"><el-tag size="small" :type="row.qqScope === '全部消息' ? 'success' : 'info'">{{ row.qqScope || '未知' }}</el-tag></template>
        </el-table-column>
        <el-table-column label="操作" width="162" fixed="right">
          <template #default="{ row }">
            <el-button size="small" @click="qqGroup = row">QQ 能力</el-button>
            <el-button size="small" type="primary" plain @click="edit(row)">编辑</el-button>
          </template>
        </el-table-column>
      </el-table>
    </el-card>

    <QqGroupDialog v-if="qqGroup" :group="qqGroup" @close="qqGroup = null; load()" />

    <el-dialog v-model="dialog" :before-close="closeEditor" width="min(680px, 95vw)">
      <template #header>
        <div class="dialog-head">
          <b>群配置 · {{ form?.name || activeGroup?.qqName || editingId }}</b>
          <el-button size="small" @click="openHelp('isEnabled')">参数说明</el-button>
        </div>
      </template>
      <nav class="group-links" aria-label="本群功能">
        <router-link v-for="link in groupLinks" :key="link.path" :to="{ path:link.path, query:{group:editingId} }">{{ link.name }}</router-link>
      </nav>
      <div class="group-status">QQ 主动推送 · {{ activeGroup?.qqProactive == null ? '未知' : activeGroup.qqProactive ? '允许' : '关闭' }}　接收范围 · {{ activeGroup?.qqScope || '未知' }}</div>
      <el-form :model="form" label-width="110px" v-if="form">
        <h3 class="group-section">响应与消息接收</h3>
        <el-form-item label="群名">
          <el-input v-model="form.name" maxlength="50" clearable
            placeholder="手工备注优先，留空可显示同步的 QQ 群名" />
        </el-form-item>
        <el-form-item label="启用响应">
          <el-switch v-model="form.isEnabled" />
          <ParamHelpButton :label="helpLabel('isEnabled')" @click="openHelp('isEnabled')" />
        </el-form-item>
        <el-form-item label="围观范围">
          <el-select v-model="form.triggerMode" style="width: 280px">
            <el-option :value="0" label="只记录被 @ 的消息" />
            <el-option :value="2" label="围观并记录全部消息" />
          </el-select>
          <ParamHelpButton :label="helpLabel('triggerMode')" @click="openHelp('triggerMode')" />
        </el-form-item>
        <el-form-item label="AI 择机发言">
          <el-switch v-model="form.aiProactiveEnabled" />
          <ParamHelpButton :label="helpLabel('aiProactiveEnabled')" @click="openHelp('aiProactiveEnabled')" />
        </el-form-item>
        <el-form-item label="表情包">
          <router-link :to="{ path: '/stickers', query: { group: editingId } }">管理本群图库与发送策略</router-link>
        </el-form-item>
        <el-form-item label="@ 识别码">
          <el-input v-model="form.botMentionOpenId" clearable placeholder="默认自动识别，旧版事件可填识别码" />
          <ParamHelpButton :label="helpLabel('botMentionOpenId')" @click="openHelp('botMentionOpenId')" />
        </el-form-item>
        <h3 class="group-section">聊天人设与生成参数</h3>
        <el-form-item label="人设">
          <el-select v-model="form.activeCharacter" clearable placeholder="留空用全局默认" style="width: 260px">
            <el-option v-for="c in characters" :key="c.name" :label="c.displayName" :value="c.name">
              <span>{{ c.displayName }}<el-tag v-if="c.isCustom" size="small" type="warning" style="margin-left: 6px">自定义</el-tag></span>
              <span style="float: right; color: var(--el-text-color-secondary); font-size: 12px">{{ c.name }}</span>
            </el-option>
          </el-select>
          <ParamHelpButton :label="helpLabel('activeCharacter')" @click="openHelp('activeCharacter')" />
        </el-form-item>
        <el-form-item label="群专属提示词">
          <el-input v-model="form.customSystemPrompt" type="textarea" :rows="3"
            placeholder="留空则用全局系统提示词" />
          <ParamHelpButton :label="helpLabel('customSystemPrompt')" @click="openHelp('customSystemPrompt')" />
        </el-form-item>
        <el-form-item label="Temperature">
          <el-input-number v-model="form.customTemperature" :min="0" :max="2" :step="0.1" :precision="1"
            placeholder="留空用全局" />
          <el-button link type="primary" style="margin-left: 8px" @click="form.customTemperature = null">用全局</el-button>
          <ParamHelpButton :label="helpLabel('customTemperature')" @click="openHelp('customTemperature')" />
        </el-form-item>
        <h3 class="group-section">群记忆</h3>
        <div class="memory-use">
          <div v-for="[name,status] in memoryStatus" :key="name"><b>{{ name }}</b>{{ status }}</div>
          <router-link :to="{ path:'/group-memory', query:{group:editingId} }">管理自动学习和记忆条目</router-link>
          <div class="sub-hint">暂停使用会保留摘要和条目，自动学习可单独关闭。定时任务始终不读取群记忆。</div>
        </div>
        <el-form-item label="群记忆摘要">
          <el-input v-model="form.groupMemory" type="textarea" :rows="5" maxlength="4000" show-word-limit
            :disabled="memoryLoading || memoryUnavailable" v-loading="memoryLoading"
            placeholder="人工维护的群背景摘要，供普通 @ 回复和择机发言参考" />
          <ParamHelpButton :label="helpLabel('groupMemory')" @click="openHelp('groupMemory')" />
          <!-- 下面几行是当前状态，不是参数说明，留在原地 -->
          <div class="sub-hint" v-if="memoryLoading">正在读取已有摘要，请稍候……</div>
          <div class="sub-hint" v-else-if="memoryUnavailable">摘要读取失败，本次保存不会改动群记忆；关闭后重新打开可重试。</div>
          <div class="sub-hint" v-else-if="memoryUpdatedAt">
            上次更新 {{ fmt(memoryUpdatedAt) }}
            <el-popconfirm title="确定清空本群的人工摘要？删除后不可恢复。" width="220" @confirm="clearMemory">
              <template #reference>
                <el-button size="small" type="danger" link :loading="clearingMemory">清空人工摘要</el-button>
              </template>
            </el-popconfirm>
          </div>
        </el-form-item>
        <el-form-item label="本群记忆注入">
          <el-select v-model="form.memoryInjectionEnabled" clearable placeholder="跟随全局" style="width: 260px">
            <el-option :value="true" label="开启：允许使用" />
            <el-option :value="false" label="关闭：暂停使用" />
          </el-select>
          <ParamHelpButton :label="helpLabel('memoryInjectionEnabled')" @click="openHelp('memoryInjectionEnabled')" />
        </el-form-item>
      </el-form>
      <template #footer>
        <el-button @click="closeEditor()">取消</el-button>
        <el-button type="primary" :loading="saving || memoryLoading" :disabled="memoryLoading" @click="save">保存</el-button>
      </template>
    </el-dialog>

    <el-card shadow="never" style="margin-top: 16px">
      <template #header><b>主动消息用量（自然月累计）</b></template>
      <el-table :data="quotas" size="small">
        <el-table-column prop="month" label="月份" width="100" />
        <el-table-column prop="scope" label="范围" width="90" />
        <el-table-column label="目标" show-overflow-tooltip>
          <template #default="{ row }">{{ quotaTarget(row) }}</template>
        </el-table-column>
        <el-table-column prop="count" label="已用条数" width="90" />
        <el-table-column label="状态" width="90">
          <template #default="{ row }">
            <el-tag size="small" :type="row.rejected ? 'danger' : 'success'">{{ row.rejected ? '曾被拒' : '正常' }}</el-tag>
          </template>
        </el-table-column>
        <el-table-column label="最后发送" width="170">
          <template #default="{ row }">{{ fmt(row.lastSentAt) }}</template>
        </el-table-column>
      </el-table>
    </el-card>

    <GroupMarkdownSettings v-model="markdownDialog" :groups="groups" />
    <ParamHelpDrawer v-model="helpVisible" :title="helpTitle" :lines="helpLines" :current="helpCurrent"
      :index="helpIndex" :total="helpTotal" @step="stepHelp" />
  </div>
</template>

<script setup>
import { ref, computed, onMounted, watch } from 'vue'
import { useRoute } from 'vue-router'
import { ElMessage } from 'element-plus'
import api from '../api'
import QqReplySettings from '../components/QqReplySettings.vue'
import { useUnsavedChanges } from '../useUnsavedChanges'
import { useParamHelp } from '../paramHelp'
import { useMediaQuery } from '../useMediaQuery'
import ParamHelpButton from '../components/ParamHelpButton.vue'
import ParamHelpDrawer from '../components/ParamHelpDrawer.vue'
import QqGroupDialog from '../components/QqGroupDialog.vue'
const qqGroup = ref(null)
import GroupMarkdownSettings from '../components/GroupMarkdownSettings.vue'

// 窄屏收起加入时间等次要列，保留群名/OpenId 身份列与操作列（操作列固定在右侧）
const narrow = useMediaQuery('(max-width: 600px)')

const groups = ref([])
const route = useRoute()
const markdownDialog = ref(route.query.markdown === '1')
watch(() => route.query.markdown, value => { if (value === '1') markdownDialog.value = true })
const quotas = ref([])
const characters = ref([])
const loading = ref(false)
const dialog = ref(false)
const saving = ref(false)
const form = ref(null)
const editingId = ref('')
const activeGroup = computed(() => groups.value.find(g => g.groupOpenId === editingId.value))
const groupLinks = [
  { path:'/scheduled-tasks', name:'定时任务' }, { path:'/proactive', name:'择机发言' },
  { path:'/messaging', name:'发送规则' }
]
const usage = ref(null)
const memoryStatus = computed(() => {
  const group = form.value, settings = usage.value
  if (!group || !settings) return []
  const reason = !group.isEnabled ? '群响应已关闭' : group.memoryInjectionEnabled === false ? '本群已关闭记忆使用' : ''
  const proactiveReason = reason || (!settings.proactiveEnabled ? '择机总开关已关' :
    !group.aiProactiveEnabled ? '本群择机已关' : activeGroup.value?.pausedUntilUtc ? '本群择机暂停中' : '')
  const source = settings.proactiveOverridden ? '本群择机参数' : '全局择机参数'
  return [
    ['自动学习', !settings.learning ? '未开启' : group.isEnabled ? '已开启' : '群响应已关闭'],
    ['普通回复', reason || (settings.chat ? '可使用 · 全局 AI 设置开启' : '全局 AI 设置已关闭')],
    ['择机判定', proactiveReason || (settings.proactive ? '可使用 · ' : '已关闭 · ') + source]
  ]
})
const memoryUnavailable = ref(false)
const memoryLoading = ref(false)
const memoryUpdatedAt = ref(null), memoryVersion = ref(null)
const clearingMemory = ref(false)
const originalForm = ref(null)
const groupDirty = computed(() => dialog.value && originalForm.value != null && JSON.stringify(form.value) !== JSON.stringify(originalForm.value))
const confirmDiscard = useUnsavedChanges(groupDirty)
const closeEditor = async (done) => {
  if (await confirmDiscard()) { if (typeof done === 'function') done(); else dialog.value = false }
}

const fmt = (s) => s ? new Date(s).toLocaleString('zh-CN', { hour12: false }) : '-'
const triggerText = (m) => m === 2 ? '围观全部' : '仅被 @'
const characterLabel = (name) => {
  if (!name) return '-'
  const c = characters.value.find((x) => x.name === name)
  return c ? c.displayName : name
}
const quotaTarget = (row) => {
  if (row.scope !== 'group') return row.key
  const group = groups.value.find(g => g.groupOpenId === row.key)
  return group?.name || group?.qqName || row.key
}

const HELP_ORDER = [
  'isEnabled', 'triggerMode', 'aiProactiveEnabled', 'botMentionOpenId', 'activeCharacter',
  'groupMemory', 'memoryInjectionEnabled', 'customSystemPrompt', 'customTemperature'
]

const HELP = {
  isEnabled: {
    title: '启用响应',
    value: (f) => (f.isEnabled ? '启用' : '停用'),
    lines: [
      '关掉后本群完全不响应：@ 它也不回，也不再围观采集。',
      '想临时静音一个群用这个，不用把机器人退群。'
    ]
  },
  triggerMode: {
    title: '围观范围',
    value: (f) => (f.triggerMode === 2 ? '围观并记录全部消息' : '只记录被 @ 的消息'),
    lines: [
      '只记录被 @ 的消息：群友的普通发言不落库，但择机窗口照旧采集，只是留在内存里。',
      '围观并记录全部消息：普通发言会落库，之后能在「聊天历史」里翻到。',
      '这项只管落不落库，要不要接话由「择机发言」决定。'
    ]
  },
  aiProactiveEnabled: {
    title: 'AI 择机发言',
    value: (f) => (f.aiProactiveEnabled ? '参与' : '不参与'),
    lines: [
      '本群是否参与择机发言。参与才会把群友的普通发言送进评估窗口。',
      '还要在「择机发言」页打开总开关，两处都开才生效。'
    ]
  },
  botMentionOpenId: {
    title: '@ 识别码',
    value: (f) => (f.botMentionOpenId ? '已填写' : '未填写'),
    lines: [
      '优先使用 QQ 的直接 @ 事件和结构化提及信息，缺少这些信息时才检查正文。',
      '填机器人在本群的 member openid，一串十六进制。跨群通常是同一个值，可以直接复制。',
      '正常收到 @ 时可留空。'
    ]
  },
  activeCharacter: {
    title: '人设',
    value: (f) => characters.value.find((c) => c.name === f.activeCharacter)?.displayName || '跟随全局',
    lines: [
      '留空用「AI 设置」里的全局人设。',
      '这里选了就优先用本群的，盖住全局那一项。'
    ]
  },
  groupMemory: {
    title: '群记忆摘要',
    value: (f) => (f.groupMemory ? `${f.groupMemory.length} 字` : '空'),
    lines: [
      '人工维护的群背景，可供普通 @ 回复和择机发言参考。',
      '不会自动摘要或更新；两种场景分别受各自全局开关与本群设置控制。',
      '最多 4000 字。删除用下方「清空人工摘要」按钮，有确认且立即生效。'
    ]
  },
  memoryInjectionEnabled: {
    title: '本群记忆注入',
    value: (f) => (f.memoryInjectionEnabled === true ? '开启' : f.memoryInjectionEnabled === false ? '关闭' : '跟随全局'),
    lines: [
      '留空或开启时，分别跟随「AI 设置」与「择机发言」各自的全局记忆开关。',
      '关闭只停本群的注入，上面的摘要仍原样保留。'
    ]
  },
  customSystemPrompt: {
    title: '群专属提示词',
    value: (f) => (f.customSystemPrompt ? `${f.customSystemPrompt.length} 字` : '跟随全局'),
    lines: [
      '留空用「AI 设置」里的全局系统提示词。',
      '填了就整段替换掉全局的，不会拼接在后面。'
    ]
  },
  customTemperature: {
    title: 'Temperature',
    value: (f) => (f.customTemperature == null ? '跟随全局' : `${f.customTemperature}`),
    lines: [
      '留空用「AI 设置」里的全局 Temperature。',
      '填了就只作用于本群的 @ 回复。'
    ]
  }
}

const {
  visible: helpVisible, index: helpIndex, total: helpTotal, title: helpTitle,
  lines: helpLines, current: helpCurrent, label: helpLabel, open: openHelp, step: stepHelp
} = useParamHelp(HELP, HELP_ORDER, () => form.value)

const load = async () => {
  loading.value = true
  try {
    const [g, q, c] = await Promise.all([
      api.get('/groups'),
      api.get('/groups/quotas'),
      api.get('/config/characters')
    ])
    groups.value = g.data
    quotas.value = q.data
    characters.value = c.data
  } finally { loading.value = false }
}

const edit = async (row) => {
  editingId.value = row.groupOpenId
  const id = editingId.value
  usage.value = null
  memoryUnavailable.value = false
  memoryUpdatedAt.value = null
  form.value = {
    revision: row.revision,
    name: row.name ?? '',
    isEnabled: row.config?.isEnabled ?? true,
    groupMemory: '',
    memoryInjectionEnabled: row.config?.memoryInjectionEnabled ?? null,
    triggerMode: row.config?.triggerMode ?? 0,
    aiProactiveEnabled: row.config?.aiProactiveEnabled ?? false,
    botMentionOpenId: row.config?.botMentionOpenId ?? '',
    activeCharacter: row.config?.activeCharacter ?? '',
    customSystemPrompt: row.config?.customSystemPrompt ?? '',
    customTemperature: row.config?.customTemperature ?? null
  }
  originalForm.value = JSON.parse(JSON.stringify(form.value))
  dialog.value = true
  // 摘要回来前禁止保存：此刻 groupMemory 还是空串，点了保存等于把已有摘要清空
  memoryLoading.value = true
  try {
    const { data } = await api.get(`/proactive/groups/${encodeURIComponent(id)}/memory`)
    if (editingId.value !== id) return
    usage.value = data.usage
    memoryVersion.value = data.version
    form.value.groupMemory = data.summary ?? ''
    originalForm.value.groupMemory = form.value.groupMemory
    // 空摘要回的是 DateTime.MinValue，显示成"上次更新 0001 年"没有意义
    memoryUpdatedAt.value = data.summary ? (data.updatedAt ?? null) : null
  } catch {
    // 摘要拉取失败不该连群配置都改不了：弹窗照常可用，只是本次不碰群记忆
    if (editingId.value === id) memoryUnavailable.value = true
  } finally {
    if (editingId.value === id) memoryLoading.value = false
  }
}

const clearMemory = async () => {
  clearingMemory.value = true
  try {
    await api.delete(`/proactive/groups/${encodeURIComponent(editingId.value)}/memory`)
    form.value.groupMemory = ''
    originalForm.value.groupMemory = ''
    memoryUpdatedAt.value = null
    memoryVersion.value = 0
    ElMessage.success('群记忆已清空')
  } finally { clearingMemory.value = false }
}

const save = async () => {
  saving.value = true
  try {
    const { groupMemory, ...config } = form.value
    // el-select 清空给的是空串，而服务端这一列是可空 bool：空串会直接 400
    config.memoryInjectionEnabled =
      config.memoryInjectionEnabled === '' || config.memoryInjectionEnabled == null
        ? null
        : config.memoryInjectionEnabled
    const { data } = await api.put(`/groups/${editingId.value}/config`, {
      ...config, updateMemory: !memoryUnavailable.value && groupMemory !== originalForm.value.groupMemory, memoryVersion: memoryVersion.value, groupMemory
    })
    ElMessage.success(data.message)
    dialog.value = false
    load()
  } finally { saving.value = false }
}

onMounted(async () => {
  await load()
  const target = groups.value.find(g => g.groupOpenId === route.query.group)
  if (target) edit(target)
})
</script>

<style scoped>
.group-section { font-size:15px; margin:18px 0; padding-top:16px; border-top:1px solid var(--panel-border-soft) }
.memory-use { padding:12px 16px; margin-bottom:18px; background:var(--el-fill-color-light); border-radius:8px; font-size:13px; line-height:1.9 }
.memory-use b { display:inline-block; min-width:76px }
.memory-use a { color:var(--panel-accent-text) }
.group-links { display:flex; gap:12px 18px; flex-wrap:wrap; padding:14px; background:var(--el-fill-color-light); border-radius:8px }
.group-links a { color:var(--panel-accent-text); font-size:14px }
.group-status { color:var(--panel-text-muted); font-size:13px; margin:12px 0 20px }
.dialog-head b { overflow-wrap:anywhere; min-width:0 }
.card-head { display: flex; justify-content: space-between; align-items: center; gap: 8px; flex-wrap: wrap; }
.group-actions { display: flex; flex-wrap: wrap; row-gap: 8px; }
.dialog-head { display: flex; justify-content: space-between; align-items: center; }
/* 摘要读取失败与上次更新是当前状态，不是参数说明 */
.sub-hint { color: var(--el-text-color-secondary); font-size: 12px; line-height: 1.5; }
/* 整行控件给右边的「?」留出位置，否则宽度占满会把按钮挤到下一行 */
.el-form-item__content > .el-input,
.el-form-item__content > .el-textarea { width: calc(100% - 32px); }
</style>
