<template>
  <el-card shadow="never">
    <template #header>
      <div class="card-head">
        <b>私聊白名单</b>
        <div class="chat-actions">
          <QqReplySettings />
          <el-popconfirm title="向所有私聊用户的菜单添加新对话、搜索和帮助？现有菜单项会保留。" width="280" @confirm="publishMenu">
            <template #reference><el-button size="small" :loading="publishing">发布 QQ 菜单</el-button></template>
          </el-popconfirm>
          <el-button size="small" @click="load">刷新</el-button>
          <el-button size="small" type="primary" @click="dialog = true">添加用户</el-button>
        </div>
      </div>
    </template>

    <el-alert type="info" :closable="false" show-icon style="margin-bottom: 12px"
      title="未配置的用户默认允许私聊。关闭响应可停用指定用户的私聊，管理员可以使用管理指令。" />

    <QqFeedback />
    <el-table :data="list" v-loading="loading" stripe>
      <el-table-column prop="nickname" label="昵称" width="160">
        <template #default="{ row }">
          <img v-if="row.avatar" :src="row.avatar" width="24" height="24" alt="" referrerpolicy="no-referrer"
            loading="lazy" style="border-radius:50%;vertical-align:middle;margin-right:6px" />
          {{ row.nickname || '（未知）' }}
        </template>
      </el-table-column>
      <el-table-column prop="userId" label="用户 OpenId" show-overflow-tooltip>
        <template #default="{ row }"><code>{{ row.userId }}</code></template>
      </el-table-column>
      <el-table-column label="启用" width="90">
        <template #default="{ row }">
          <el-switch :model-value="row.isEnabled" :loading="isToggling(row.userId)" :disabled="isToggling(row.userId)"
            :aria-label="`启用 ${row.nickname || row.userId}`" @change="toggle(row, 'isEnabled')" />
        </template>
      </el-table-column>
      <el-table-column label="管理员" width="90">
        <template #default="{ row }">
          <el-switch :model-value="row.isAdmin" :loading="isToggling(row.userId)" :disabled="isToggling(row.userId)"
            :aria-label="`管理员 ${row.nickname || row.userId}`" @change="toggle(row, 'isAdmin')" />
        </template>
      </el-table-column>
      <el-table-column label="操作" width="170">
        <template #default="{ row }">
          <el-button size="small" :loading="isToggling(row.userId)" @click="syncUser(row)">同步资料</el-button>
          <el-popconfirm :title="`确定移除 ${row.nickname || row.userId}？`" @confirm="remove(row)">
            <template #reference>
              <el-button size="small" type="danger" plain>移除</el-button>
            </template>
          </el-popconfirm>
        </template>
      </el-table-column>
    </el-table>

    <el-dialog v-model="dialog" title="添加白名单用户" width="460px">
      <el-form label-width="90px">
        <el-form-item label="用户 OpenId">
          <el-input v-model="newId" placeholder="从聊天记录中复制用户的 OpenId" />
        </el-form-item>
        <el-form-item label="设为管理员">
          <el-switch v-model="newAdmin" />
        </el-form-item>
      </el-form>
      <template #footer>
        <el-button @click="dialog = false">取消</el-button>
        <el-button type="primary" :loading="saving" @click="add">添加</el-button>
      </template>
    </el-dialog>
  </el-card>
</template>

<script setup>
import { ref, onMounted } from 'vue'
import { ElMessage } from 'element-plus'
import api from '../api'
import QqReplySettings from '../components/QqReplySettings.vue'
import QqFeedback from '../components/QqFeedback.vue'

const publishing = ref(false)
async function publishMenu() {
  publishing.value = true
  try { await api.post('/qq/menu'); ElMessage.success('QQ 私聊菜单已更新') }
  finally { publishing.value = false }
}
async function syncUser(row) {
  togglingIds.value.add(row.userId)
  try { await api.post('/qq/users/' + encodeURIComponent(row.userId) + '/sync'); await load() }
  finally { togglingIds.value.delete(row.userId) }
}

const list = ref([])
const loading = ref(false)
const dialog = ref(false)
const saving = ref(false)
const newId = ref('')
const newAdmin = ref(false)
// 开关不立即落库：按 userId 记录在途请求，同一行禁止并发，失败保持原值（提示由 API 层弹出）。
const togglingIds = ref(new Set())
const isToggling = (userId) => togglingIds.value.has(userId)

const load = async () => {
  loading.value = true
  try {
    const { data } = await api.get('/groups/private-chats')
    list.value = data
  } finally { loading.value = false }
}

const toggle = async (row, field) => {
  if (isToggling(row.userId)) return
  const next = !row[field]
  togglingIds.value.add(row.userId)
  try {
    await api.put(`/groups/private-chats/${row.userId}`, {
      isEnabled: field === 'isEnabled' ? next : row.isEnabled,
      isAdmin: field === 'isAdmin' ? next : row.isAdmin
    })
    // 请求期间用户可能点「刷新」替换了列表对象：写回当前行，避免落在已脱离列表的旧引用上。
    const current = list.value.find(item => item.userId === row.userId)
    if (current) current[field] = next
    ElMessage.success('已保存')
  } catch { /* API 层已提示失败，本地保持原值等待重试 */ } finally {
    togglingIds.value.delete(row.userId)
  }
}

const add = async () => {
  if (!newId.value.trim()) return ElMessage.warning('请填写用户 OpenId')
  saving.value = true
  try {
    await api.put(`/groups/private-chats/${newId.value.trim()}`, { isEnabled: true, isAdmin: newAdmin.value })
    ElMessage.success('已添加')
    dialog.value = false
    newId.value = ''
    newAdmin.value = false
    load()
  } finally { saving.value = false }
}

const remove = async (row) => {
  await api.delete(`/groups/private-chats/${row.userId}`)
  ElMessage.success('已移除')
  load()
}

onMounted(load)
</script>

<style scoped>
.card-head { display: flex; justify-content: space-between; align-items: center; gap: 8px; flex-wrap: wrap; }
.chat-actions { display: flex; flex-wrap: wrap; row-gap: 8px; }
</style>
