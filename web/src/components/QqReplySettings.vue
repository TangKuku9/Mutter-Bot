<template>
  <el-button size="small" :loading="loading" @click="open">QQ 回复设置</el-button>
  <el-dialog v-model="visible" append-to-body title="QQ 回复设置" width="min(550px, 95vw)" top="5vh"
    :close-on-click-modal="false" :close-on-press-escape="!saving" :show-close="!saving">
    <div v-if="form" class="settings">
      <div class="scope">
        <span>全局设置 · {{ state.hasOverride ? '使用面板设置' : '沿用配置文件' }}</span>
        <el-popconfirm v-if="state.hasOverride" title="删除面板设置并恢复启动时的配置？" width="240"
          confirm-button-text="确认恢复" @confirm="save(true)">
          <template #reference>
            <el-button type="primary" link :disabled="saving" size="small">恢复配置文件</el-button>
          </template>
        </el-popconfirm>
      </div>
      <el-alert v-if="state.restartRequired" type="warning" :closable="false" title="互动事件订阅已更改，重启 Mutter 后生效。" />
      <el-alert v-else-if="state.settings.interactionIntent && !state.interactionEventsReady" type="warning"
        :closable="false" title="当前互动事件不可用，请检查 QQ 授权。" />
      <small v-if="state.allowListGroupCount">配置文件限定了 {{ state.allowListGroupCount }} 个群。群引用仅限这些群，私聊富消息已停用。</small>
      <div v-for="section in sections" :key="section.title">
        <h4>{{ section.title }}</h4>
        <div v-for="[key, label, hint] in section.items" :key="key" class="row">
          <div>{{ label }}<small>{{ hint }}</small></div>
          <el-select v-if="key === 'keyboardMode'" v-model="form[key]" :aria-label="label" :disabled="saving" style="width: 116px">
            <el-option label="关闭" value="None" />
            <el-option label="指令按钮" value="Command" />
            <el-option label="回调按钮" value="Callback" />
          </el-select>
          <el-switch v-else v-model="form[key]" :aria-label="label" :disabled="saving" />
        </div>
      </div>
    </div>
    <template #footer>
      <el-button :disabled="saving" @click="visible = false">取消</el-button>
      <el-button type="primary" :loading="saving" @click="save(false)">保存设置</el-button>
    </template>
  </el-dialog>
</template>

<script setup>
import { ref } from 'vue'
import { ElMessage } from 'element-plus'
import api from '../api'

const path = '/qq/reply-settings'
const loading = ref(false), saving = ref(false), visible = ref(false)
const state = ref(null), form = ref(null)
const sections = [
  { title: '回复方式', items: [
    ['messageReference', '群聊 @ 引用提问', '仅引用本次提问，择机发言不引用。'],
    ['privateTyping', '私聊输入提示', '等待 AI 回复或搜索时显示正在输入。'],
    ['privateStreaming', '私聊流式回复', '兼容的模型可逐步显示纯文字回答。'],
    ['searchCards', '搜索图文卡片', '仅在允许 Markdown 且结果符合条件时使用。']
  ] },
  { title: '富消息与互动', items: [
    ['enabled', '启用富消息', '用于 Markdown 和按钮，不影响引用或私聊输入与流式回复。'],
    ['markdown', '默认 Markdown', '需开启富消息。群管理中的 QQ Markdown 独立设置优先。'],
    ['keyboardMode', '帮助菜单按钮', '需富消息和 Markdown。回调不可用时改用指令按钮。'],
    ['interactionIntent', '订阅互动事件', '用于按钮回调、赞踩和清空会话。需 QQ 授权，修改后重启 Mutter。']
  ] }
]

async function open() {
  loading.value = true
  try {
    const { data } = await api.get(path)
    state.value = data
    form.value = { ...data.settings }
    visible.value = true
  } catch { /* api 已提示错误 */ }
  finally { loading.value = false }
}

async function save(reset) {
  if (saving.value) return
  saving.value = true
  try {
    const { data } = reset ? await api.delete(path) : await api.put(path, form.value)
    visible.value = false
    const message = reset ? '已恢复配置文件' : 'QQ 回复设置已保存'
    ElMessage.success(data.restartRequired ? message + '。互动事件订阅将在重启 Mutter 后生效。' : message)
  } catch { /* 保留本次编辑，供重试 */ }
  finally { saving.value = false }
}
</script>

<style scoped>
.settings { max-height: calc(90dvh - 135px); overflow-y: auto; padding-right: 6px; }
.scope, .row { display: flex; align-items: center; justify-content: space-between; gap: 12px; }
.scope, small { color: var(--el-text-color-secondary); font-size: 12px; }
.scope { flex-wrap: wrap; margin-bottom: 8px; }
h4 { margin: 12px 0 2px; color: var(--el-text-color-primary); }
.row { padding: 8px 0; border-bottom: 1px solid var(--el-border-color-lighter); }
.row > :last-child { flex-shrink: 0; }
small { display: block; line-height: 1.5; margin-top: 2px; }
</style>
